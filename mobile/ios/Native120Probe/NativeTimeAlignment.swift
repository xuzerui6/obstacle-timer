import Foundation

struct NativeSyncSample: Codable {
    let id: String, proof: String
    let t1: Int64, t2: Int64, t3: Int64, t4: Int64
    var rtt: Double { (Double(t4) - Double(t1)) - (Double(t3) - Double(t2)) }
    var offset: Double { ((Double(t2) - Double(t1)) + (Double(t3) - Double(t4))) / 2 }
    var valid: Bool { t1 > 0 && t2 > 0 && t3 >= t2 && t4 >= t1 && rtt >= 0 && rtt <= 2_000_000 && !proof.isEmpty }
}
struct NativeClockMap: Codable {
    let id: String, sessionId: String
    let sampledClientUs: Int64
    let offsetUs: Double, rttUs: Double, jitterUs: Double
    let samples: [NativeSyncSample]
    static func make(session: String, samples: [NativeSyncSample], now: Int64) -> NativeClockMap? {
        let recent = samples.filter { $0.valid && $0.t4 <= now && Double(now) - Double($0.t4) <= 10_000_000 }
        guard !session.isEmpty, recent.count >= 5 else { return nil }
        let best = Array(recent.sorted { $0.rtt < $1.rtt }.prefix(5))
        let offsets = best.map(\.offset).sorted()
        return NativeClockMap(id: UUID().uuidString, sessionId: session, sampledClientUs: now,
            offsetUs: offsets[2], rttUs: best.map(\.rtt).min()!, jitterUs: offsets[4] - offsets[0], samples: best)
    }
}
struct NativeDeviceClock: Codable {
    let id: String, sessionId: String, deviceId: String, connectionId: String, source: String, raw: String
    let deviceTimeUs: Int64, hostUs: Int64
}
struct NativeRaceStart: Codable {
    let eventId: String, deviceId: String, connectionId: String, source: String, raw: String
    let deviceTimeUs: Int64, hostUs: Int64
}
struct NativeHeat: Codable {
    let id: String, sessionId: String, name: String, state: String
    let start: NativeRaceStart?
}
struct NativeAlignedTime: Codable {
    let frameClientUs: Int64
    let hostUs: Int64?, deviceTimeUs: Int64?, elapsedUs: Int64?
    let mapId: String?, deviceClockId: String?
    let reasons: [String]
    let timingAccuracyVerified = false
}

struct NativeAlignmentArchive: Codable {
    let version: Int
    let clockImplementation: String
    let sessionId: String
    let heatId: String?
    var clientDeviceId: String?
    var start: NativeRaceStart?
    var maps: [NativeClockMap]
    var anchors: [NativeDeviceClock]
    var invalidFromClientUs: Int64?
    var invalidReason: String?
    // No measured delay is available yet. Never infer one-way USB/network
    // latency from RTT or silently fit the video result to a photocell result.
    let delayCorrectionUs: Int64
    let timingAccuracyVerified = false

    init(session: String, heat: NativeHeat?, maps: [NativeClockMap], anchors: [NativeDeviceClock]) {
        version = 2; clockImplementation = "coremedia-host-us+file-pts-1e6+network-midpoint-usb-envelope-v2+vt-low-latency-v1"
        let heat = heat?.sessionId == session ? heat : nil
        sessionId = session; heatId = heat?.id; start = heat?.start
        self.maps = maps.filter { $0.sessionId == session }
        self.anchors = anchors.filter { $0.sessionId == session }
        delayCorrectionUs = 0
    }
    mutating func invalidate(at clientUs: Int64, reason: String) {
        if invalidFromClientUs == nil { invalidFromClientUs = clientUs; invalidReason = reason }
    }
    func align(clientUs: Int64, frameClockVerified: Bool) -> NativeAlignedTime {
        func missing(_ reason: String) -> NativeAlignedTime {
            NativeAlignedTime(frameClientUs: clientUs, hostUs: nil, deviceTimeUs: nil, elapsedUs: nil,
                mapId: nil, deviceClockId: nil, reasons: [reason])
        }
        guard frameClockVerified else { return missing("原片帧与CoreMedia采集时钟尚未核验；不按帧数或录像按钮时间补算") }
        guard clientUs > 0, invalidFromClientUs.map({ clientUs < $0 }) ?? true else {
            return missing(invalidReason ?? "录像时钟会话已中断")
        }
        let eligible = maps.filter { $0.sessionId == sessionId && $0.samples.count >= 5 &&
            abs(Double(clientUs) - Double($0.sampledClientUs)) <= 5_000_000 &&
            $0.rttUs.isFinite && $0.rttUs >= 0 && $0.rttUs <= 100_000 &&
            $0.jitterUs.isFinite && $0.jitterUs <= 20_000 && $0.offsetUs.isFinite }
        guard let map = eligible.min(by: { abs(Double(clientUs) - Double($0.sampledClientUs)) < abs(Double(clientUs) - Double($1.sampledClientUs)) }) else {
            return missing("缺少所选帧附近的有效网络同步，或RTT/抖动过大")
        }
        guard let host = Int64(exactly: (Double(clientUs) + map.offsetUs).rounded()) else { return missing("同步时间超出数值范围") }
        let nearby = anchors.filter { $0.sessionId == sessionId && $0.hostUs > 0 && $0.deviceTimeUs >= 0 && $0.deviceTimeUs < 86_400_000_000 &&
            abs(Double(host) - Double($0.hostUs)) <= (version >= 2 ? 10_000_000 : 3_000_000) &&
            (start == nil || $0.connectionId == start!.connectionId && $0.deviceId == start!.deviceId && $0.source == start!.source) }
        // USB callbacks can be queued for tens/hundreds of ms. A late arrival
        // raises host-device offset. Select the local lower envelope instead
        // of turning that spike into a clock correction. Unknown minimum USB
        // latency remains uncalibrated; this does not establish accuracy.
        guard let anchor = nearby.min(by: {
            version >= 2 ? Double($0.hostUs) - Double($0.deviceTimeUs) < Double($1.hostUs) - Double($1.deviceTimeUs) :
                abs(Double(host) - Double($0.hostUs)) < abs(Double(host) - Double($1.hostUs))
        }) else {
            return missing("缺少所选帧附近同一Timy3连接的USB时间锚点")
        }
        // Absolute device time may wrap at midnight; require explicit review.
        guard let device = Int64(exactly: (Double(anchor.deviceTimeUs) + Double(host) - Double(anchor.hostUs) - Double(delayCorrectionUs)).rounded()),
              device >= 0, device < 86_400_000_000 else { return missing("设备时间跨午夜或超出范围，需要人工核验") }
        var reasons = ["软件对齐估算；USB接收延迟和相机曝光时刻尚未校准", "网络RTT不等于单向延迟或端到端精度"]
        if version >= 2, nearby.count > 1 {
            let offsets = nearby.map { Double($0.hostUs) - Double($0.deviceTimeUs) }
            reasons.append(String(format: "本地USB到达波动 %.1fms；使用低延迟包络，未校准最小延迟", (offsets.max()! - offsets.min()!) / 1000))
        }
        var elapsed: Int64?
        if let start {
            if anchor.hostUs >= start.hostUs && anchor.deviceTimeUs < start.deviceTimeUs {
                return missing("Timy3时钟回拨或跨午夜，需要人工核验")
            }
            if device >= start.deviceTimeUs { elapsed = device - start.deviceTimeUs }
            else { reasons.append("所选画面在本组起跑前") }
        } else { reasons.append("未关联本组Timy3起跑事件，总用时留空") }
        return NativeAlignedTime(frameClientUs: clientUs, hostUs: host, deviceTimeUs: device,
            elapsedUs: elapsed, mapId: map.id, deviceClockId: anchor.id, reasons: reasons)
    }
}

struct NativePairTarget {
    let server: URL, secret: String
    static func parse(_ text: String) throws -> NativePairTarget {
        func bad() -> NSError { NSError(domain: "NativePair", code: 1, userInfo: [NSLocalizedDescriptionKey: "请扫描电脑当前二维码或粘贴完整配对链接"]) }
        var address = text.trimmingCharacters(in: .whitespacesAndNewlines), secret: String?
        if let bytes = address.data(using: .utf8), let json = try? JSONSerialization.jsonObject(with: bytes) as? [String: Any],
           let server = json["server"] as? String {
            address = server; secret = json["secret"] as? String
        }
        guard var parts = URLComponents(string: address), let scheme = parts.scheme,
              ["http", "https"].contains(scheme), parts.host?.isEmpty == false, parts.user == nil, parts.password == nil else { throw bad() }
        if secret == nil { secret = URLComponents(string: "?" + (parts.fragment ?? ""))?.queryItems?.first(where: { $0.name == "secret" })?.value }
        guard let secret, !secret.isEmpty, secret.count <= 256 else { throw bad() }
        if scheme == "http" { parts.scheme = "https"; parts.port = (parts.port ?? 80) + 1 }
        parts.path = ""; parts.fragment = nil; parts.query = nil
        guard let server = parts.url else { throw bad() }
        return NativePairTarget(server: server, secret: secret)
    }
}

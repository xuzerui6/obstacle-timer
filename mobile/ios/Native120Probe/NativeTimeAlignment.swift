import Foundation

// Delivered through Apple's previously trusted USB documents channel. This is
// not accepted from a LAN discovery response or an untrusted QR code.
struct NativeUsbBootstrap: Codable, Equatable {
    let version: Int
    let deviceId: String, server: URL, token: String, bootstrapId: String, computerId: String, sessionId: String
    let rootCertificate: String, serverCertificate: String
    static let identityFile = "obstacle-usb-identity.json"
    static let connectionFile = "obstacle-usb-connection.json"
    static func parse(_ data: Data, deviceID: String, allowLoopback: Bool = false, directPort: Int? = nil) throws -> Self {
        func bad() -> NSError { NSError(domain: "NativeUsb", code: 1, userInfo: [NSLocalizedDescriptionKey: "USB连接信息无效，请保持插线并等待电脑重新连接"]) }
        guard data.count <= 65_536 else { throw bad() }
        let value = try JSONDecoder().decode(Self.self, from: data)
        func identifier(_ s: String) -> Bool { !s.isEmpty && s.count <= 100 && s.range(of: "^[A-Za-z0-9_-]+$", options: .regularExpression) != nil }
        guard (value.version == 1 || value.version == 2), value.deviceId == deviceID, identifier(value.deviceId), identifier(value.computerId),
              identifier(value.sessionId), identifier(value.bootstrapId), value.token.count == 64,
              value.token.range(of: "^[a-f0-9]+$", options: .regularExpression) != nil,
              let parts = URLComponents(url: value.server, resolvingAgainstBaseURL: false), parts.scheme == "https",
              parts.user == nil, parts.password == nil, parts.query == nil, parts.fragment == nil,
              parts.path.isEmpty || parts.path == "/", let host = parts.host, let port = parts.port, (1...65535).contains(port),
              let root = Data(base64Encoded: value.rootCertificate), (100...16384).contains(root.count),
              let leaf = Data(base64Encoded: value.serverCertificate), (100...16384).contains(leaf.count) else { throw bad() }
        if value.version == 2 {
            guard host == "127.0.0.1", port == directPort, port >= 1024 else { throw bad() }
            return value
        }
        let pieces = host.split(separator: ".", omittingEmptySubsequences: false)
        let octets = pieces.compactMap { Int($0) }
        guard octets.count == 4, pieces.count == 4, octets.allSatisfy({ (0...255).contains($0) }),
              octets[0] == 10 || octets[0] == 172 && (16...31).contains(octets[1]) ||
              octets[0] == 192 && octets[1] == 168 || octets[0] == 169 && octets[1] == 254 ||
              allowLoopback && octets == [127,0,0,1] else { throw bad() }
        return value
    }
}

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
    var algorithm: String? = nil
    var driftPpm: Double? = nil
    var fitResidualUs: Double? = nil
    var sampleSpanUs: Int64? = nil
    var driftState: String? = nil
    var clockEpoch: String? = nil
    static let autoAlgorithm = "auto-clock-offset-drift-v1"
    func offset(at clientUs: Int64) -> Double {
        offsetUs + (algorithm == Self.autoAlgorithm ? (driftPpm ?? 0) / 1_000_000 * (Double(clientUs) - Double(sampledClientUs)) : 0)
    }
    // Keep the entire recent window for the five best RTTs and local support.
    // Older samples only contribute their bucket winner to make(). Rebuild the
    // sliding buckets from raw history every time, never from a previous fit.
    static func fitInput(_ history: [NativeSyncSample], now: Int64) -> [NativeSyncSample] {
        guard history.count > 120 else { return history }
        let recent = history.filter { now - $0.t4 <= NativeSyncLimits.mapAgeUs }
        let older = history.filter { now - $0.t4 > NativeSyncLimits.mapAgeUs }
        let buckets = Dictionary(grouping: older, by: { (now - $0.t4) / 2_000_000 })
        let winners = buckets.values.compactMap { bucket in
            bucket.min { a, b in
                if a.rtt != b.rtt { return a.rtt < b.rtt }
                if a.t4 != b.t4 { return a.t4 < b.t4 }
                return a.id < b.id
            }
        }
        let old = winners.sorted { $0.t4 < $1.t4 }
        if old.count + recent.count <= 120 { return old + recent }
        // A recovery burst must not evict the long baseline. Retain all
        // inputs used by make(): bucket winners, best five and local support.
        let ranked = recent.sorted { a, b in
            if a.rtt != b.rtt { return a.rtt < b.rtt }
            if a.t4 != b.t4 { return a.t4 < b.t4 }
            return a.id < b.id
        }
        var ids = Set(ranked.prefix(5).map { $0.id })
        var seen = Set<Int64>()
        for s in ranked where seen.insert((now - s.t4) / 2_000_000).inserted {
            ids.insert(s.id)
        }
        for s in recent.reversed().filter({ Double(now) - NativeClockPrecision.mid($0) <= NativeClockPrecision.supportAge && $0.rtt <= NativeClockPrecision.maxRtt }).prefix(3) {
            ids.insert(s.id)
        }
        return old + recent.filter { ids.contains($0.id) }
    }

    static func make(session: String, samples: [NativeSyncSample], now: Int64, epoch: String? = nil) -> NativeClockMap? {
        // Same procedure as NativeAutoSync.Estimate on Windows. Signed evidence
        // is retained so desktop adoption recomputes rather than trusts this fit.
        guard !session.isEmpty, now > 0, now <= 9_000_000_000_000_000, samples.count <= 120,
              samples.allSatisfy({ !$0.id.isEmpty && !$0.proof.isEmpty }), Set(samples.map(\.id)).count == samples.count else { return nil }
        let history = samples.filter { $0.valid && $0.t3 <= 9_000_000_000_000_000 && $0.t4 <= now && now - $0.t4 <= NativeSyncLimits.historyUs }
        func ranked(_ values: [NativeSyncSample]) -> [NativeSyncSample] {
            values.sorted { a, b in a.rtt != b.rtt ? a.rtt < b.rtt : a.t4 != b.t4 ? a.t4 < b.t4 : a.id < b.id }
        }
        func mid(_ s: NativeSyncSample) -> Double { Double(s.t1) + (Double(s.t4) - Double(s.t1)) / 2 }
        func median(_ values: [Double]) -> Double { values.sorted()[values.count / 2] }
        let recent = history.filter { now - $0.t4 <= NativeSyncLimits.mapAgeUs }
        guard recent.count >= 5 else { return nil }
        let best = Array(ranked(recent).prefix(5))
        let offsets = best.map(\.offset).sorted()
        let rtt = best.map(\.rtt).min()!
        let buckets = Dictionary(grouping: history, by: { (now - $0.t4) / 2_000_000 }).values.map { values in
            values.sorted { a, b in a.rtt != b.rtt ? a.rtt < b.rtt : a.t4 != b.t4 ? a.t4 < b.t4 : a.id < b.id }.first!
        }
        let support = history.filter { Double(now) - NativeClockPrecision.mid($0) <= NativeClockPrecision.supportAge && $0.rtt <= NativeClockPrecision.maxRtt }
            .sorted { $0.t4 != $1.t4 ? $0.t4 > $1.t4 : $0.id < $1.id }.prefix(3)
        var evidenceByID: [String: NativeSyncSample] = [:]
        for sample in buckets + best + Array(support) { evidenceByID[sample.id] = sample }
        let evidence = evidenceByID.values.sorted { $0.t4 != $1.t4 ? $0.t4 < $1.t4 : $0.id < $1.id }
        let points = buckets.filter { $0.rtt <= min(100_000, rtt + 1_000) }.sorted { mid($0) < mid($1) }
        let span = points.isEmpty ? Int64(0) : Int64(floor(mid(points.last!) - mid(points.first!)))
        var offset = offsets[2], drift = 0.0, residual = 0.0, state = "collecting"
        if points.count >= 10 && span >= 20_000_000 {
            state = "unstable"
            let continuous = zip(points, points.dropFirst()).allSatisfy { mid($0.1) - mid($0.0) <= 5_000_000 }
            var slopes: [Double] = []
            for i in points.indices {
                for j in points.indices where j > i && mid(points[j]) - mid(points[i]) >= 5_000_000 {
                    slopes.append((points[j].offset - points[i].offset) / (mid(points[j]) - mid(points[i])))
                }
            }
            let rate = slopes.isEmpty ? Double.nan : median(slopes)
            if continuous && rate.isFinite && abs(rate) <= 0.0002 {
                let intercept = median(points.map { $0.offset - rate * (mid($0) - Double(now)) })
                let errors = points.map { abs($0.offset - intercept - rate * (mid($0) - Double(now))) }.sorted()
                residual = errors[Int(ceil(Double(errors.count) * 0.95)) - 1]
                if residual <= 1_000 && abs(intercept - offset) <= 2_000 {
                    offset = intercept; drift = rate * 1_000_000; state = "tracking"
                }
            }
        }
        return NativeClockMap(id: UUID().uuidString, sessionId: session, sampledClientUs: now,
            offsetUs: offset, rttUs: rtt, jitterUs: offsets[4] - offsets[0], samples: evidence,
            algorithm: autoAlgorithm, driftPpm: drift, fitResidualUs: residual, sampleSpanUs: span, driftState: state, clockEpoch: epoch)
    }
}
struct NativeDeviceClock: Codable {
    let id: String, sessionId: String, deviceId: String, connectionId: String, source: String, raw: String
    let deviceTimeUs: Int64, hostUs: Int64
}
// Probe earlier during timed takes without relaxing any precision gates.
enum NativeProbeSchedule {
    // Only the dedicated, authenticated USB lane may retry. Each attempt
    // has a fresh nonce and four independent timestamps. No timer or loop
    // on a stalled connection: the next request requires a valid reply.
    struct CableBurst {
        let started: Int64
        var retries = 0
        func following(rtt: Double, now: Int64) -> Self? {
            guard rtt > NativeClockPrecision.preferredRtt, retries < 3,
                  now >= started, now - started < 15_000 else { return nil }
            return Self(started: started, retries: retries + 1)
        }
    }

    static func delayNs(timed: Bool, recovering: Bool, ageUs: Double?) -> UInt64 {
        guard timed else { return recovering ? 100_000_000 : 125_000_000 }
        if recovering || (ageUs ?? Double.infinity) >= NativeClockPrecision.supportAge / 5 {
            return 43_000_000
        }
        return 67_000_000
    }
}

enum NativeSyncLimits {
    // Provisional windows and quality limits. Revisit with bench and device data.
    static let mapAgeUs: Int64 = 5_000_000
    static let historyUs: Int64 = 60_000_000
    static let anchorAgeUs: Int64 = 10_000_000
    static let connectionAgeUs: Int64 = 8_000_000
    static let clockJumpUs: Double = 250_000
    static let maxRttUs: Double = 100_000
    static let maxJitterUs: Double = 20_000
    static let checkpointUs: Int64 = 2_000_000
}

// Initial values pending bench refill. Mirror NativeClockPrecision in Core.
enum NativeClockPrecision {
    static let version = "native-clock-gate-graded-v4"
    static let minimumPoints = 10, minimumSpan: Int64 = 20_000_000
    static let maxGap: Double = 5_000_000, supportAge: Double = 1_000_000
    static let preferredRtt: Double = 1_500, maxRtt: Double = 3_600, spread: Double = 900, fitBudget: Double = 550, rateBudget: Double = 250
    static let asymmetry = maxRtt / 2, margin: Double = 150, predictionLimit: Double = 2_500, maxHardwareDriftPpm: Double = 200
    static func mid(_ sample: NativeSyncSample) -> Double {
        Double(sample.t1) + (Double(sample.t4) - Double(sample.t1)) / 2
    }
    static func isStep(_ before: NativeSyncSample, _ after: NativeSyncSample) -> Bool {
        let gap = mid(after) - mid(before)
        return gap >= 0 && abs(after.offset - before.offset) > 1_850 + maxHardwareDriftPpm / 1_000_000 * gap
    }
}

enum NativeRecordingReadiness: Equatable {
    case unpaired, connecting, unsupportedComputer, waitingForTimy, waitingForMap, calibrating, slowLink, poorMap, waitingForAnchor, ready

    // Capture permission never grants permission to timestamp or score a frame.
    func captureBlock(orderOnly: Bool) -> String? {
        switch self {
        case .unpaired, .connecting, .unsupportedComputer: return reason
        case .waitingForTimy: return orderOnly ? nil : reason
        case .waitingForMap, .calibrating, .slowLink, .poorMap, .waitingForAnchor, .ready: return nil
        }
    }

    var reason: String? {
        switch self {
        case .unpaired: return "打开电脑0.7.13或更新版本，插入USB线后自动连接"
        case .connecting: return "等待电脑时间连接"
        case .unsupportedComputer: return "自动对时需要电脑0.7.10或更新版本"
        case .waitingForTimy: return "等待Timy3在线"
        case .waitingForMap: return "等待当前会话的时间映射"
        case .calibrating: return "正在校准时钟，需至少 20 秒有效采样，请保持亮屏"
        case .slowLink: return "对时延迟偏高，请保持 USB 连接，正在重试"
        case .poorMap: return "时钟同步暂不稳定，正在重新核对"
        case .waitingForAnchor: return "等待有效的Timy3 USB锚点"
        case .ready: return nil
        }
    }

    var quality: String {
        switch self {
        case .ready: return "ready"
        case .poorMap, .slowLink: return "degraded"
        default: return "waiting"
        }
    }

    static func evaluate(paired: Bool, authenticated: Bool, session: String, timyOnline: Bool,
                         map: NativeClockMap?, anchor: NativeDeviceClock?, now: Int64,
                         allowSimulation: Bool = false) -> Self {
        guard paired else { return .unpaired }
        guard authenticated, !session.isEmpty else { return .connecting }
        guard timyOnline else { return .waitingForTimy }
        guard let map, map.isFresh(session: session, now: now) else { return .waitingForMap }
        guard map.usable(at: now) else {
            if map.driftState == "collecting" && map.replayUsable &&
                (map.sampleSpanUs ?? 0) < NativeClockPrecision.minimumSpan { return .calibrating }
            if !map.hasRecentSupport(at: now) { return .slowLink }
            return .poorMap
        }
        guard let anchor, anchor.sessionId == session, anchor.hostUs > 0,
              !anchor.deviceId.isEmpty, !anchor.connectionId.isEmpty,
              anchor.source == "timy" || (allowSimulation && anchor.source == "simulation"),
              (0..<86_400_000_000).contains(anchor.deviceTimeUs),
              anchor.clientTime(using: map).map({
                  Double(now) - Double($0) >= -NativeSyncLimits.maxRttUs &&
                  Double(now) - Double($0) <= Double(NativeSyncLimits.anchorAgeUs)
              }) == true else { return .waitingForAnchor }
        return .ready
    }
}

extension NativeClockMap {
    func isFresh(session: String, now: Int64) -> Bool {
        sessionId == session && sampledClientUs > 0 && sampledClientUs <= now &&
            Double(now) - Double(sampledClientUs) <= Double(NativeSyncLimits.mapAgeUs)
    }
    var usable: Bool { usable(at: sampledClientUs) }
    var replayUsable: Bool {
        samples.count >= 5 && offsetUs.isFinite &&
            (algorithm == nil || algorithm == Self.autoAlgorithm && (driftPpm ?? .nan).isFinite && abs(driftPpm ?? .nan) <= 200) &&
            (0...NativeSyncLimits.maxRttUs).contains(rttUs) &&
            (0...NativeSyncLimits.maxJitterUs).contains(jitterUs)
    }

    // Both independently verifiable fits must support a shared instant.
    // Do not synthesize samples or advance either proof's timestamp.
    func overlaps(_ next: NativeClockMap) -> Bool {
        guard sessionId == next.sessionId, clockEpoch == next.clockEpoch,
              next.sampledClientUs >= sampledClientUs,
              Double(next.sampledClientUs - sampledClientUs) <= NativeClockPrecision.supportAge else { return false }
        let instant = sampledClientUs + (next.sampledClientUs - sampledClientUs) / 2
        guard usable, next.usable, next.usable(at: instant),
              abs(offset(at: instant) - next.offset(at: instant)) <= NativeClockPrecision.fitBudget else { return false }
        if usable(at: instant) { return true }
        // Old support expired before the midpoint. Require the new fit to
        // cover the previous proven instant too, without extending either fit.
        guard !hasRecentSupport(at: instant), next.usable(at: sampledClientUs) else { return false }
        return [sampledClientUs, next.sampledClientUs].allSatisfy {
            abs(offset(at: $0) - next.offset(at: $0)) <= NativeClockPrecision.fitBudget
        }
    }

    // A recovered sample may be good at its own timestamp but not yet
    // support the handoff midpoint. Waiting never appends a proof or moves
    // the deadline. A later candidate still has to pass overlaps in full.
    func canWaitForOverlap(_ next: NativeClockMap, now: Int64) -> Bool {
        guard sessionId == next.sessionId, clockEpoch == next.clockEpoch,
              sampledClientUs < next.sampledClientUs, next.sampledClientUs <= now,
              Double(now - sampledClientUs) < NativeClockPrecision.supportAge,
              usable, next.usable else { return false }
        return [sampledClientUs, next.sampledClientUs].allSatisfy {
            abs(offset(at: $0) - next.offset(at: $0)) <= NativeClockPrecision.fitBudget
        }
    }

    func canBridge(_ next: NativeClockMap, observation: NativeSyncSample) -> Bool {
        let now = observation.t4
        let gate = NativeClockPrecision.self
        guard next.sampledClientUs == now, clockEpoch == next.clockEpoch,
              isFresh(session: next.sessionId, now: now), usable(at: now),
              next.replayUsable, next.driftState == "tracking",
              next.jitterUs <= gate.spread, let residual = next.fitResidualUs,
              residual <= gate.fitBudget, let driftPpm else { return false }
        let rate = driftPpm / 1_000_000
        let expected = offsetUs + rate * Double(now - sampledClientUs)
        guard abs(expected - next.offsetUs) <= gate.fitBudget else { return false }
        if observation.rtt > gate.maxRtt { return true }
        let predicted = offsetUs + rate * (gate.mid(observation) - Double(sampledClientUs))
        return abs(predicted - observation.offset) <= gate.fitBudget
    }

    func hasRecentSupport(at clientUs: Int64) -> Bool {
        let good = samples.filter { (0...NativeClockPrecision.maxRtt).contains($0.rtt) }
        return good.filter { sampledClientUs - $0.t4 <= NativeSyncLimits.mapAgeUs }.count >= 5 &&
            good.contains { abs(NativeClockPrecision.mid($0) - Double(clientUs)) <= NativeClockPrecision.supportAge }
    }

    func usable(at clientUs: Int64) -> Bool { rejection(at: clientUs) == nil }

    func prediction(at clientUs: Int64) -> Double? {
        var estimate: Double?
        _ = rejection(at: clientUs) { estimate = $0 }
        return estimate
    }

    func rejection(at clientUs: Int64, accepted: ((Double) -> Void)? = nil) -> String? {
        let gate = NativeClockPrecision.self
        guard replayUsable, algorithm == Self.autoAlgorithm, clockEpoch?.isEmpty == false,
              driftState == "tracking", let driftPpm, let span = sampleSpanUs,
              (gate.minimumSpan...NativeSyncLimits.historyUs).contains(span),
              let fitResidualUs else { return "baseline" }
        guard fitResidualUs <= gate.fitBudget else { return "residual" }
        guard jitterUs <= gate.spread else { return "jitter" }
        // A bucket whose best observation exceeds the RTT budget simply does
        // not qualify as a fit point; it must not poison the whole map.
        let points = Dictionary(grouping: samples, by: { (sampledClientUs - $0.t4) / 2_000_000 }).values.compactMap {
            $0.min { a, b in a.rtt != b.rtt ? a.rtt < b.rtt : a.t4 != b.t4 ? a.t4 < b.t4 : a.id < b.id }
        }.filter { (0...gate.maxRtt).contains($0.rtt) }.sorted { gate.mid($0) < gate.mid($1) }
        let recent = samples.filter { sampledClientUs - $0.t4 <= NativeSyncLimits.mapAgeUs }
            .sorted { a, b in a.rtt != b.rtt ? a.rtt < b.rtt : a.t4 != b.t4 ? a.t4 < b.t4 : a.id < b.id }.prefix(5)
        guard recent.count == 5, recent.allSatisfy({ (0...gate.maxRtt).contains($0.rtt) }) else { return "recent-rtt" }
        let qualified = samples.filter { (0...gate.maxRtt).contains($0.rtt) }.sorted { gate.mid($0) < gate.mid($1) }
        guard points.count >= gate.minimumPoints, let firstPoint = points.first, let lastPoint = points.last,
              gate.mid(lastPoint) - gate.mid(firstPoint) >= Double(gate.minimumSpan),
              zip(points, points.dropFirst()).allSatisfy({ gate.mid($0.1) - gate.mid($0.0) <= gate.maxGap }) else { return "support-gap" }
        guard zip(qualified, qualified.dropFirst()).allSatisfy({ !gate.isStep($0.0, $0.1) }) else { return "clock-step" }
        let support = qualified.filter { abs(gate.mid($0) - Double(clientUs)) <= gate.supportAge }
        guard let closest = support.min(by: { abs(gate.mid($0) - Double(clientUs)) < abs(gate.mid($1) - Double(clientUs)) }) else { return "support-age" }
        guard support.map(\.offset).max()! - support.map(\.offset).min()! <= gate.spread else { return "support-spread" }
        func deviation(_ s: NativeSyncSample) -> Double {
            abs(s.offset - (offsetUs + driftPpm / 1_000_000 * (gate.mid(s) - Double(sampledClientUs))))
        }
        guard deviation(closest) <= gate.fitBudget else { return "offset-step" }
        // Each support sample bounds the local offset by its own half RTT plus
        // the measured distance to the fitted clock. Rate uses the full baseline budget.
        let rate = abs(driftPpm) + 2 * (gate.asymmetry + gate.fitBudget) / Double(span) * 1_000_000
        // Use the same nearest observation first on the desktop and the phone.
        for point in support.sorted(by: {
            let a = abs(gate.mid($0) - Double(clientUs)), b = abs(gate.mid($1) - Double(clientUs))
            return a == b ? $0.t4 < $1.t4 : a < b
        }) {
            let error = max(150.0, max(fitResidualUs, deviation(point)))
            let age = rate / 1_000_000 * abs(gate.mid(point) - Double(clientUs))
            let bound = max(gate.preferredRtt / 2, point.rtt / 2) + error + age + gate.margin
            if error <= gate.fitBudget && age <= gate.rateBudget && bound <= gate.predictionLimit { accepted?(bound); return nil }
        }
        return "prediction"
    }

}

extension NativeDeviceClock {
    func clientTime(using map: NativeClockMap) -> Int64? {
        let rate = map.algorithm == NativeClockMap.autoAlgorithm ? (map.driftPpm ?? 0) / 1_000_000 : 0
        return Int64(exactly: (Double(map.sampledClientUs) + (Double(hostUs) - Double(map.sampledClientUs) - map.offsetUs) / (1 + rate)).rounded())
    }
}

struct NativeRaceStart: Codable {
    let eventId: String, deviceId: String, connectionId: String, source: String, raw: String
    let deviceTimeUs: Int64, hostUs: Int64
}
struct NativeHeat: Codable {
    let id: String, sessionId: String, name: String, state: String
    let start: NativeRaceStart?
    var orderOnly: Bool? = nil
}
struct NativeAlignedTime: Codable {
    let frameClientUs: Int64
    let hostUs: Int64?, deviceTimeUs: Int64?, elapsedUs: Int64?
    let mapId: String?, deviceClockId: String?
    let reasons: [String]
    let timingAccuracyVerified = false
}

struct NativeSyncDiagnostic: Codable {
    let atClientUs: Int64
    let event: String
    let state: String
    let previousMapUs: Int64?
    let currentMapUs: Int64?
    let lastQualifiedUs: Int64?
    let rttUs: Double?
    let residualUs: Double?
    var recentCount: Int?
    var qualifiedCount: Int?
    var rejection: String?
    var fitState: String?
    var spanUs: Int64?
}

struct NativeAlignmentArchive: Codable {
    var syncDiagnostics: [NativeSyncDiagnostic]?
    let version: Int
    let clockImplementation: String
    let sessionId: String
    let heatId: String?
    var clientDeviceId: String?
    var computerId: String?
    var clockEpoch: String?
    var start: NativeRaceStart?
    var maps: [NativeClockMap]
    var anchors: [NativeDeviceClock]
    var invalidFromClientUs: Int64?
    var invalidReason: String?
    var recordingStartedClientUs: Int64?
    var evidenceThroughClientUs: Int64?
    // Optional local provenance. Desktop uses the existing exclusive cutoff.
    var evidenceCompleteness: String?
    // No measured delay is available yet. Never infer one-way USB/network
    // latency from RTT or silently fit the video result to a photocell result.
    let delayCorrectionUs: Int64
    let timingAccuracyVerified = false

    init(session: String, heat: NativeHeat?, maps: [NativeClockMap], anchors: [NativeDeviceClock]) {
        version = 3; clockImplementation = "coremedia-host-us+file-pts-1e6+auto-clock-offset-drift-v1+usb-envelope-v2+vt-low-latency-v1"
        let heat = heat?.sessionId == session ? heat : nil
        sessionId = session; heatId = heat?.id; start = heat?.start
        self.maps = maps.filter { $0.sessionId == session }
        self.anchors = anchors.filter { $0.sessionId == session }
        delayCorrectionUs = 0
    }
    mutating func invalidate(at clientUs: Int64, reason: String) {
        if invalidFromClientUs.map({ clientUs < $0 }) ?? true {
            invalidFromClientUs = clientUs; invalidReason = reason
        }
    }
    mutating func interrupt(reason: String) {
        // The first microsecond after the last corroborated observation is the
        // exclusive boundary. With no observation in the take, no frame qualifies.
        let through = evidenceThroughClientUs ?? 0
        invalidate(at: through < Int64.max ? through + 1 : through, reason: reason)
        if evidenceCompleteness == nil { evidenceCompleteness = "interrupted" }
    }
    func align(clientUs: Int64, frameClockVerified: Bool) -> NativeAlignedTime {
        func missing(_ reason: String) -> NativeAlignedTime {
            NativeAlignedTime(frameClientUs: clientUs, hostUs: nil, deviceTimeUs: nil, elapsedUs: nil,
                mapId: nil, deviceClockId: nil, reasons: [reason])
        }
        guard frameClockVerified else { return missing("原片帧与CoreMedia采集时钟尚未核验；不按帧数或录像按钮时间补算") }
        guard clientUs > 0, recordingStartedClientUs.map({ clientUs >= $0 }) ?? true, invalidFromClientUs.map({ clientUs < $0 }) ?? true else {
            return missing(invalidReason ?? "录像时钟会话已中断")
        }
        let eligible = maps.filter { map in map.sessionId == sessionId && map.replayUsable &&
            (clockEpoch == nil || map.clockEpoch == clockEpoch && (invalidFromClientUs.map { map.sampledClientUs < $0 } ?? true)) &&
            abs(Double(clientUs) - Double(map.sampledClientUs)) <= Double(NativeSyncLimits.mapAgeUs) }
        guard let map = eligible.min(by: { abs(Double(clientUs) - Double($0.sampledClientUs)) < abs(Double(clientUs) - Double($1.sampledClientUs)) }) else {
            return missing("缺少所选帧附近的有效网络同步，或RTT/抖动过大")
        }
        guard let host = Int64(exactly: (Double(clientUs) + map.offset(at: clientUs)).rounded()) else { return missing("同步时间超出数值范围") }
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

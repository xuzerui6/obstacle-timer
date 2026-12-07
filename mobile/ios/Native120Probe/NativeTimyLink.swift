import Foundation
import Combine
import Security

private struct NativeState: Decodable {
    struct HeatView: Decodable { let heat: NativeHeat }
    let sessionId: String, `protocol`: Int, timyOnline: Bool
    let currentHeat: HeatView?
    let deviceClock: NativeDeviceClock?
}
private struct NativeSyncReply: Decodable {
    let sessionId: String, id: String, proof: String
    let t1: Int64, t2: Int64, t3: Int64
}
private struct NativeClockPacket: Decodable { let sessionId: String; let reading: NativeDeviceClock }
private struct NativeEnvelope: Decodable { let type: String }
private struct NativeCredentials: Codable { let server: URL, token: String }
struct NativeHTTPError: LocalizedError {
    let status: Int, message: String
    var errorDescription: String? { message }
}

@MainActor final class NativeTimyLink: ObservableObject {
    @Published private(set) var status = "请扫描电脑当前二维码，连接Timy3时间"
    @Published private(set) var connected = false
    @Published private(set) var pairing = false
    @Published private(set) var timyOnline = false
    @Published private(set) var currentHeat: NativeHeat?
    @Published private(set) var latestClock: NativeDeviceClock?
    @Published private(set) var latestMap: NativeClockMap?
    @Published private(set) var transportLabel = "传输接口待电脑确认"
    @Published private(set) var nativeApiVersion = 0
    @Published private(set) var stopCaptureIds: [String] = []
    @Published private(set) var previewWanted = false
    private(set) var sessionID = ""
    let deviceID: String
    private let persistent: Bool
    private let transport: URLSession
    private var credentials: NativeCredentials?
    private var socket: URLSessionWebSocketTask?
    private var receiving: Task<Void, Never>?, maintenance: Task<Void, Never>?, burst: Task<Void, Never>?
    private var polling: Task<Void, Never>?
    private var samples: [NativeSyncSample] = [], maps: [NativeClockMap] = [], anchors: [NativeDeviceClock] = []
    private var pending: [String: Int64] = [:]
    private var connecting = false, needsPair = false
    private var lastReceivedUs: Int64 = 0
    private var archive: NativeAlignmentArchive?
    private var archiveFolder: URL?
    private let decoder = JSONDecoder()
    private var previewUploading = false
    private var streamSocket: URLSessionWebSocketTask?
    private var streamSending: Task<Void, Never>?
    private var streamQueue: [(bytes: Data, queuedUs: Int64)] = []
    private var streamBytes = 0, streamWaitingForKey = true
    private var streamRetryUs: Int64 = 0
    @Published private(set) var streamStatus = "电脑120fps监看：等待开启相机"

    init(persistent: Bool = true, transport: URLSession = .shared) {
        self.persistent = persistent
        self.transport = transport
        deviceID = (persistent ? UserDefaults.standard.string(forKey: "native-timy-device-id") : nil) ?? UUID().uuidString.replacingOccurrences(of: "-", with: "")
        if persistent {
            UserDefaults.standard.set(deviceID, forKey: "native-timy-device-id")
            credentials = Self.loadCredentials()
        }
        maintenance = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 500_000_000)
                guard let self, !Task.isCancelled else { return }
                if self.connected {
                    if monoUs() - self.lastReceivedUs > 8_000_000 { self.disconnected("连接超时，原片继续保存；正在重连") }
                    else { await self.sync() }
                } else if self.connecting && monoUs() - self.lastReceivedUs > 12_000_000 { self.disconnected("握手超时，正在重连") }
                else if !self.connecting && !self.needsPair { self.connect() }
            }
        }
        polling = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 2_000_000_000)
                guard let self, !Task.isCancelled else { return }
                if self.connected, let info = try? await self.request("/api/native/session"), let transport = info["transport"] as? [String: Any] {
                    let apiVersion = info["nativeApiVersion"] as? Int ?? 1
                    if self.nativeApiVersion != apiVersion { self.nativeApiVersion = apiVersion }
                    let stops = (info["stopRequests"] as? [[String: Any]] ?? []).compactMap { $0["captureId"] as? String }
                    if self.stopCaptureIds != stops { self.stopCaptureIds = stops }
                    self.transportLabel = transport["label"] as? String ?? "传输接口未确认"
                    self.previewWanted = info["previewWanted"] as? Bool ?? false
                }
            }
        }
    }
    func pair(_ text: String) async {
        guard !pairing else { return }
        guard archive == nil else { status = "请先停止当前录像，再重新配对"; return }
        pairing = true; defer { pairing = false }
        do {
            let target = try NativePairTarget.parse(text)
            var request = URLRequest(url: target.server.appendingPathComponent("api/pair"), timeoutInterval: 12)
            request.httpMethod = "POST"; request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = try JSONSerialization.data(withJSONObject: ["secret": target.secret, "deviceId": deviceID])
            let (bytes, response) = try await transport.data(for: request)
            guard let http = response as? HTTPURLResponse else { throw failure("电脑响应无效") }
            let data = (try? JSONSerialization.jsonObject(with: bytes)) as? [String: Any] ?? [:]
            guard (200..<300).contains(http.statusCode) else {
                throw failure((data["error"] as? String) ?? "配对失败（\(http.statusCode)），请扫描电脑当前二维码")
            }
            guard data["protocol"] as? Int == 4, let token = data["token"] as? String, !token.isEmpty else { throw failure("需要协议v4电脑程序") }
            let value = NativeCredentials(server: target.server, token: token)
            if persistent { try Self.saveCredentials(value) }
            disconnected("已配对，正在建立时间连接")
            credentials = value; needsPair = false; resetSession(""); connect()
        } catch {
            if (error as NSError).domain == NSURLErrorDomain && [-1200, -1202].contains((error as NSError).code) {
                status = "电脑HTTPS证书尚未被系统信任，请先按电脑“设备与配对”页面完成证书信任，再扫码；不跳过证书校验"
            } else { status = "配对失败：\(error.localizedDescription)" }
        }
    }
    private func connect() {
        guard let credentials, !connected, !connecting, !needsPair else { return }
        var parts = URLComponents(url: credentials.server.appendingPathComponent("api/ws"), resolvingAgainstBaseURL: false)!
        parts.scheme = "wss"
        guard let url = parts.url else { return }
        var request = URLRequest(url: url, timeoutInterval: 12)
        request.setValue("Bearer \(credentials.token)", forHTTPHeaderField: "Authorization")
        connecting = true; lastReceivedUs = monoUs()
        let ws = transport.webSocketTask(with: request); socket = ws; ws.resume()
        receiving = Task { [weak self] in
            do {
                while !Task.isCancelled {
                    let message = try await ws.receive(), received = monoUs()
                    guard let self, self.socket === ws else { return }
                    let bytes: Data
                    switch message { case .string(let text): bytes = Data(text.utf8); case .data(let data): bytes = data; @unknown default: continue }
                    self.lastReceivedUs = received
                    try self.receive(bytes, received: received)
                }
            } catch {
                guard let self, self.socket === ws, !Task.isCancelled else { return }
                // Authentication/session ownership failures need a new QR code,
                // not an endless reconnection loop with stale credentials.
                if let http = ws.response as? HTTPURLResponse, [401, 403, 409].contains(http.statusCode) {
                    self.needsPair = true
                    self.disconnected("配对失效或旧客户端仍占用；结束旧组并关闭旧网页后重新扫码")
                } else { self.disconnected("连接中断，原片继续保存；正在重连") }
            }
        }
    }
    private func receive(_ bytes: Data, received: Int64) throws {
        let envelope = try decoder.decode(NativeEnvelope.self, from: bytes)
        guard let object = try JSONSerialization.jsonObject(with: bytes) as? [String: Any], let body = object["data"] else { return }
        let data = try JSONSerialization.data(withJSONObject: body)
        switch envelope.type {
        case "state":
            let state = try decoder.decode(NativeState.self, from: data)
            guard state.protocol == 4 else { needsPair = true; disconnected("电脑协议不匹配，需要v4"); return }
            if state.sessionId != sessionID { resetSession(state.sessionId); startBurst() }
            connecting = false; connected = true; timyOnline = state.timyOnline
            currentHeat = state.currentHeat?.heat
            if let archive, archive.heatId == currentHeat?.id, archive.sessionId == currentHeat?.sessionId {
                self.archive?.start = currentHeat?.start
            }
            if !state.timyOnline { archive?.invalidate(at: 0, reason: "录像期间Timy3离线，需要重新核验") }
            if let clock = state.deviceClock { acceptClock(clock, received: received) }
            status = state.timyOnline ? "电脑已连接；持续采样对齐中" : "电脑已连接，等待Timy3在线"
        case "deviceClock":
            let packet = try decoder.decode(NativeClockPacket.self, from: data)
            guard packet.sessionId == sessionID else { return }
            acceptClock(packet.reading, received: received)
        case "sync":
            let reply = try decoder.decode(NativeSyncReply.self, from: data)
            guard reply.sessionId == sessionID, let sent = pending.removeValue(forKey: reply.id), sent == reply.t1 else { return }
            let sample = NativeSyncSample(id: reply.id, proof: reply.proof, t1: sent, t2: reply.t2, t3: reply.t3, t4: received)
            guard sample.valid else { return }
            samples.append(sample); samples = Array(samples.filter { received - $0.t4 <= 10_000_000 }.suffix(120))
            if let map = NativeClockMap.make(session: sessionID, samples: samples, now: received) {
                latestMap = map; maps.append(map); maps = Array(maps.suffix(120))
                if archive?.sessionId == sessionID { archive?.maps.append(map) }
            }
        case "error":
            status = (body as? [String: Any])?["message"] as? String ?? "电脑拒绝操作"
        default: break
        }
    }
    private func acceptClock(_ clock: NativeDeviceClock, received: Int64) {
        guard clock.sessionId == sessionID, clock.id != latestClock?.id, clock.hostUs > 0,
              clock.deviceTimeUs >= 0, clock.deviceTimeUs < 86_400_000_000 else { return }
        if let last = latestClock {
            if last.connectionId != clock.connectionId || last.deviceId != clock.deviceId || last.source != clock.source {
                archive?.invalidate(at: 0, reason: "Timy3连接已改变，需要新录像重新对齐")
            } else if clock.hostUs <= last.hostUs { return }
            else if clock.deviceTimeUs < last.deviceTimeUs || abs(Double(clock.deviceTimeUs - last.deviceTimeUs) - Double(clock.hostUs - last.hostUs)) > 250_000 {
                archive?.invalidate(at: 0, reason: "Timy3时钟回拨、跨午夜或USB延迟异常，需要人工核验")
            }
        }
        latestClock = clock; anchors.append(clock); anchors = Array(anchors.suffix(30))
        if archive?.sessionId == sessionID { archive?.anchors.append(clock) }
    }
    private func resetSession(_ session: String) {
        if !sessionID.isEmpty && session != sessionID { archive?.invalidate(at: 0, reason: "电脑已重启或同步会话改变，需要新录像重新对齐") }
        sessionID = session; samples = []; pending = [:]; maps = []; anchors = []; latestClock = nil; latestMap = nil; currentHeat = nil
    }
    private func disconnected(_ reason: String) {
        receiving?.cancel(); burst?.cancel(); socket?.cancel(with: .goingAway, reason: nil); socket = nil
        closeStream(); connecting = false; connected = false; previewWanted = false; status = reason
    }
    private func startBurst() {
        burst?.cancel()
        burst = Task { [weak self] in
            for _ in 0..<30 {
                guard !Task.isCancelled else { return }
                await self?.sync(); try? await Task.sleep(nanoseconds: 50_000_000)
            }
        }
    }
    private func sync() async {
        guard socket != nil, !sessionID.isEmpty else { return }
        let id = UUID().uuidString, sent = monoUs(); pending[id] = sent
        pending = pending.filter { sent - $0.value <= 5_000_000 }
        do {
            let data = try JSONSerialization.data(withJSONObject: ["type": "sync", "data": ["id": id, "t1": sent]])
            // The v4 server accepts JSON text WebSocket messages, not binary.
            try await socket?.send(.string(String(decoding: data, as: UTF8.self)))
        } catch { status = "同步发送失败，等待重连；原片继续保存" }
    }
    func reportLifecycleIssue(_ text: String) { status = text }
    func beginRecording(folder: URL) throws {
        guard !pairing else { throw failure("请等待电脑配对结束，再开始录像") }
        guard archive == nil else { throw failure("上次录像时间记录尚未保存，请先停止并检查原片") }
        let heat = currentHeat?.state != "closed" ? currentHeat : nil
        archive = NativeAlignmentArchive(session: sessionID, heat: heat, maps: maps, anchors: anchors)
        archive?.clientDeviceId = deviceID
        archiveFolder = folder
        do { try JSONEncoder().encode(archive!).write(to: folder.appendingPathComponent("alignment-initial.json"), options: .atomic) }
        catch { archive = nil; archiveFolder = nil; throw error }
    }
    func finishRecording() throws -> URL? {
        guard let archive, let folder = archiveFolder else { return nil }
        defer { self.archive = nil; archiveFolder = nil }
        let file = folder.appendingPathComponent("timy-alignment.json")
        try JSONEncoder().encode(archive).write(to: file, options: .atomic)
        return file
    }
    func liveTime() -> NativeAlignedTime? {
        guard connected, timyOnline else { return nil }
        return NativeAlignmentArchive(session: sessionID, heat: currentHeat, maps: maps, anchors: anchors).align(clientUs: monoUs(), frameClockVerified: true)
    }
    func request(_ path: String, method: String = "GET", body: Data? = nil, contentType: String = "application/json") async throws -> [String: Any] {
        guard let credentials else { throw NativeHTTPError(status: 401, message: "请先扫码配对电脑") }
        var request = URLRequest(url: credentials.server.appendingPathComponent(path.trimmingCharacters(in: CharacterSet(charactersIn: "/"))), timeoutInterval: 15)
        // appendingPathComponent escapes '?' as a path character; file upload
        // endpoints carry explicit checkpoint parameters in the query.
        guard let url = URL(string: credentials.server.absoluteString.trimmingCharacters(in: CharacterSet(charactersIn: "/")) + path) else { throw failure("请求地址无效") }
        request.url = url; request.httpMethod = method; request.httpBody = body
        request.setValue("Bearer \(credentials.token)", forHTTPHeaderField: "Authorization"); request.setValue(contentType, forHTTPHeaderField: "Content-Type")
        let (bytes, response) = try await transport.data(for: request)
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        let value = (try? JSONSerialization.jsonObject(with: bytes)) as? [String: Any] ?? [:]
        guard (200..<300).contains(code) else {
            if [401, 403].contains(code) { needsPair = true; disconnected("配对已失效，请重新扫码；本机文件保留") }
            throw NativeHTTPError(status: code, message: value["error"] as? String ?? "电脑请求失败（\(code)）")
        }
        return value
    }
    func publishPreview(_ bytes: Data, clientUs: Int64) async {
        guard connected, previewWanted, !previewUploading else { return }
        previewUploading = true; defer { previewUploading = false }
        _ = try? await request("/api/native/preview?sessionId=\(sessionID)&clientUs=\(clientUs)", method: "POST", body: bytes, contentType: "image/jpeg")
    }
    private func closeStream() {
        streamSending?.cancel(); streamSending = nil
        streamSocket?.cancel(with: .goingAway, reason: nil); streamSocket = nil
        streamQueue = []; streamBytes = 0; streamWaitingForKey = true
    }
    func publishStream(_ bytes: Data, key: Bool) {
        guard connected, previewWanted, let credentials else { closeStream(); return }
        guard monoUs() >= streamRetryUs else { return }
        if streamQueue.count >= 8 || streamBytes + bytes.count > 1536 * 1024 {
            // Never accumulate seconds of old video or send a broken delta chain.
            closeStream(); streamStatus = "监看传输过载，等待关键帧；原片继续保存"
        }
        if streamWaitingForKey && !key { return }
        if streamSocket == nil {
            var parts = URLComponents(url: credentials.server.appendingPathComponent("api/native/hfr/ws"), resolvingAgainstBaseURL: false)!
            parts.scheme = "wss"; parts.queryItems = [URLQueryItem(name: "sessionId", value: sessionID)]
            guard let url = parts.url else { return }
            var request = URLRequest(url: url, timeoutInterval: 10)
            request.setValue("Bearer \(credentials.token)", forHTTPHeaderField: "Authorization")
            let ws = transport.webSocketTask(with: request); streamSocket = ws; ws.resume()
        }
        streamWaitingForKey = false; streamQueue.append((bytes, monoUs())); streamBytes += bytes.count
        guard streamSending == nil, let ws = streamSocket else { return }
        streamSending = Task { [weak self] in
            guard let self else { return }
            do {
                while !Task.isCancelled, self.streamSocket === ws, !self.streamQueue.isEmpty {
                    let packet = self.streamQueue.removeFirst(); self.streamBytes -= packet.bytes.count
                    let stamped = try NativeStreamTiming.stamp(packet.bytes, queuedUs: packet.queuedUs, sentUs: monoUs(), map: self.latestMap, session: self.sessionID)
                    try await ws.send(.data(stamped))
                    let status = "120fps编码流通过有线/当前接口发送 · 实收帧率见电脑"
                    if self.streamStatus != status { self.streamStatus = status }
                }
                if self.streamSocket === ws { self.streamSending = nil }
            } catch {
                if self.streamSocket === ws {
                    self.closeStream(); self.streamRetryUs = monoUs() + 1_000_000
                    self.streamStatus = "高帧率监看中断，正在重连；原片保留"
                }
            }
        }
    }
    private static var keychainQuery: [String: Any] { [kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: "cn.obstacletimer.native120probe.timy-link", kSecAttrAccount as String: "paired-server"] }
    private static func loadCredentials() -> NativeCredentials? {
        var query = keychainQuery; query[kSecReturnData as String] = true; query[kSecMatchLimit as String] = kSecMatchLimitOne
        var result: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &result) == errSecSuccess, let data = result as? Data else { return nil }
        return try? JSONDecoder().decode(NativeCredentials.self, from: data)
    }
    private static func saveCredentials(_ value: NativeCredentials) throws {
        let attributes: [String: Any] = [kSecValueData as String: try JSONEncoder().encode(value),
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly]
        let updated = SecItemUpdate(keychainQuery as CFDictionary, attributes as CFDictionary)
        if updated == errSecItemNotFound {
            var query = keychainQuery; attributes.forEach { query[$0.key] = $0.value }
            guard SecItemAdd(query as CFDictionary, nil) == errSecSuccess else { throw failure("无法保存配对凭据，未覆盖原配对") }
        } else if updated != errSecSuccess { throw failure("无法更新配对凭据，原录像保留") }
    }
}


// Diagnostic timestamps only; never adopted as timing results or calibration.
enum NativeStreamTiming {
    static func stamp(_ packet: Data, queuedUs: Int64, sentUs: Int64, map: NativeClockMap?, session: String) throws -> Data {
        let bytes = [UInt8](packet.prefix(4)); guard bytes.count == 4 else { throw failure("视频帧头缺失") }
        let length = bytes.reduce(0) { ($0 << 8) | Int($1) }
        guard length > 0, length <= 16384, packet.count > 4 + length,
              var header = try JSONSerialization.jsonObject(with: packet.subdata(in: 4..<(4+length))) as? [String: Any] else { throw failure("视频帧头无效") }
        header["queuedClientUs"] = queuedUs; header["sentClientUs"] = sentUs
        if let map, map.sessionId == session, map.samples.count >= 5,
           sentUs >= map.sampledClientUs, sentUs - map.sampledClientUs <= 5_000_000,
           map.rttUs >= 0, map.rttUs <= 100_000, map.jitterUs >= 0, map.jitterUs <= 20_000 {
            header["clockSessionId"] = session; header["clockOffsetUs"] = map.offsetUs
            header["clockRttUs"] = map.rttUs; header["clockJitterUs"] = map.jitterUs; header["clockSampledClientUs"] = map.sampledClientUs
        }
        let json = try JSONSerialization.data(withJSONObject: header)
        var size = UInt32(json.count).bigEndian; var output = withUnsafeBytes(of: &size) { Data($0) }
        output.append(json); output.append(packet.suffix(from: 4+length)); return output
    }
}

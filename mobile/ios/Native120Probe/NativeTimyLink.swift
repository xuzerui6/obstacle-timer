import Foundation
import Darwin
import Combine
import Security

private struct NativeState: Decodable {
    struct HeatView: Decodable { let heat: NativeHeat }
    let sessionId: String, `protocol`: Int, timyOnline: Bool
    let computerId: String?
    let currentHeat: HeatView?
    let deviceClock: NativeDeviceClock?
}
private struct NativeSyncReply: Decodable {
    let sessionId: String, id: String, proof: String
    let clockEpoch: String?
    let t1: Int64, t2: Int64, t3: Int64
}
private struct NativeClockPacket: Decodable { let sessionId: String; let reading: NativeDeviceClock }
private struct NativeEnvelope: Decodable { let type: String }
private struct NativeCredentials: Codable, Equatable { let server: URL, token: String; var usb: NativeUsbBootstrap? = nil; var computerId: String? = nil }

private final class NativeUsbTrust: NSObject, URLSessionDelegate {
    let bootstrap: NativeUsbBootstrap
    init(_ value: NativeUsbBootstrap) { bootstrap = value }
    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              challenge.protectionSpace.host == bootstrap.server.host, challenge.protectionSpace.port == bootstrap.server.port,
              let trust = challenge.protectionSpace.serverTrust,
              let rootData = Data(base64Encoded: bootstrap.rootCertificate),
              let leafData = Data(base64Encoded: bootstrap.serverCertificate),
              let root = SecCertificateCreateWithData(nil, rootData as CFData),
              let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate], let leaf = chain.first,
              SecCertificateCopyData(leaf) as Data == leafData else {
            completionHandler(.cancelAuthenticationChallenge, nil); return
        }
        // The exact server certificate is pinned by authenticated USB delivery.
        // A newly attached USB IP need not have existed when the PC created its
        // SAN list. Still verify certificate chain, EKU and validity; never trust
        // arbitrary self-signed certificates or relax the normal QR transport.
        SecTrustSetPolicies(trust, SecPolicyCreateSSL(true, nil))
        SecTrustSetAnchorCertificates(trust, [root] as CFArray)
        SecTrustSetAnchorCertificatesOnly(trust, true)
        guard SecTrustEvaluateWithError(trust, nil) else { completionHandler(.cancelAuthenticationChallenge, nil); return }
        completionHandler(.useCredential, URLCredential(trust: trust))
    }
}
struct NativeHTTPError: LocalizedError {
    let status: Int, message: String
    var errorDescription: String? { message }
}

struct NativeQueueEntry: Codable, Equatable {
    let captureId: String, sessionId: String, state: String
}

@MainActor final class NativeTimyLink: ObservableObject {
    @Published private(set) var status = "打开电脑软件并插入USB线，正在等待自动连接"
    @Published private(set) var connected = false
    @Published private(set) var pairing = false
    @Published private(set) var timyOnline = false
    @Published private(set) var currentHeat: NativeHeat?
    @Published private(set) var latestClock: NativeDeviceClock?
    @Published private(set) var latestMap: NativeClockMap?
    @Published private(set) var transportLabel = "传输接口待电脑确认"
    @Published private(set) var nativeApiVersion = 0
    private(set) var pcAppVersion: String?
    private var clockEpoch = UUID().uuidString
    private var lastQualifiedSample: NativeSyncSample?
    @Published private(set) var stopCaptureIds: [String] = []
    @Published private(set) var previewWanted = false
    private(set) var sessionID = ""
    let deviceID: String
    private let persistent: Bool
    private var transport: URLSession
    private let manualTransport: URLSession
    private let direct = DirectUsb()
    private var wifiBackup: NativeCredentials?
    private var manualPreferred = false
    private var lostDirectUs: Int64?
    private var cableClock = false
    private var pendingCable: (id: String, burst: NativeProbeSchedule.CableBurst)?
    var directActive: Bool { credentials?.usb?.version == 2 }
    private var usbTransport: URLSession?
    private var lastUsbCheckUs: Int64 = 0
    private var credentials: NativeCredentials?
    var onCameraCommand: ((String, String, String) -> String?)?
    private var lastCameraStamp: Int64 = 0
    private func cameraCommand(_ command: [String: Any]) {
        guard connected, let ws = socket, let id = command["id"] as? String,
              let session = command["sessionId"] as? String, session == sessionID,
              let heat = command["heatId"] as? String,
              let action = command["action"] as? String,
              let stamp = command["stamp"] as? Int64, stamp > lastCameraStamp else { return }
        lastCameraStamp = stamp
        let now = monoUs()
        var error = "指令过期或组次已切换"
        if stamp > 0, stamp <= now, now - stamp <= 8_000_000,
           let handler = onCameraCommand, let current = currentHeat,
           current.id == heat, current.sessionId == session, current.state != "closed" {
            error = handler(action, heat, command["captureId"] as? String ?? "") ?? ""
        }
        let reply = ["id": id, "sessionId": session, "error": error]
        if let bytes = try? JSONSerialization.data(withJSONObject: ["type": "cameraReply", "data": reply]) {
            ws.send(.string(String(decoding: bytes, as: UTF8.self))) { _ in }
        }
        lastStatusUs = 0
        Task { await self.reportNativeStatus() }
    }
    var onPreviewSignal: (([String: Any]) -> Void)?
    func sendPreview(_ data: [String: Any]) {
        guard let ws = socket, let bytes = try? JSONSerialization.data(withJSONObject: ["type":"previewSignal", "data":data]) else { return }
        ws.send(.string(String(decoding: bytes, as: UTF8.self))) { _ in }
    }
    private var socket: URLSessionWebSocketTask?
    private var receiving: Task<Void, Never>?, maintenance: Task<Void, Never>?, burst: Task<Void, Never>?
    private var polling: Task<Void, Never>?, evidenceTimer: Task<Void, Never>?
    private var supportsNativeStatus = false
    private var supportsAutoSync = false
    private let checkpointQueue = DispatchQueue(label: "native.timy.alignment-checkpoint", qos: .utility)
    private var lastCheckpointUs: Int64 = 0
    private var checkpointInFlight = false, checkpointNeedsFlush = false, savedFrozenEvidence = false
    private var lastStatusUs: Int64 = 0
    // Run A expires sync at 8s and queue at 15s using server receipt time.
    // Provisional reporting interval. Revisit with bench and device data.
    private static let statusIntervalUs: Int64 = 2_000_000
    var uploadQueue: [NativeQueueEntry]? {
        didSet {
            if uploadQueue != oldValue { lastStatusUs = 0 }
        }
    }
    @Published private(set) var readiness: NativeRecordingReadiness = .unpaired
    @Published private(set) var pairingRevision = 0
    @Published private(set) var evidenceWarning: String?
    private var lastTimyHostUs: Int64 = 0
    private var samples: [NativeSyncSample] = [], maps: [NativeClockMap] = [], anchors: [NativeDeviceClock] = []
    private var pending: [String: Int64] = [:]
    private(set) var computerID: String?
    private var connecting = false, needsPair = false
    private var lastReceivedUs: Int64 = 0
    private var archive: NativeAlignmentArchive?
    @Published private(set) var recordingOrderOnly = false
    @Published private(set) var awaitingTiming = false
    var orderOnly: Bool {
        currentHeat?.sessionId == sessionID && currentHeat?.state != "closed" && currentHeat?.orderOnly == true
    }
    func captureBlock() -> String? {
        recordingReadiness().captureBlock(orderOnly: orderOnly)
    }
    private var archiveFolder: URL?
    private let decoder = JSONDecoder()
    private var previewUploading = false
    private var streamSocket: URLSessionWebSocketTask?
    private var streamSending: Task<Void, Never>?
    private var streamQueue: [(bytes: Data, queuedUs: Int64)] = []
    private var streamBytes = 0, streamWaitingForKey = true
    private var streamRetryUs: Int64 = 0
    @Published private(set) var streamStatus = "电脑监看：等待开启相机"

    init(persistent: Bool = true, transport: URLSession = .shared) {
        self.persistent = persistent
        self.transport = transport
        self.manualTransport = transport
        deviceID = (persistent ? UserDefaults.standard.string(forKey: "native-timy-device-id") : nil) ?? UUID().uuidString.replacingOccurrences(of: "-", with: "")
        if persistent {
            UserDefaults.standard.set(deviceID, forKey: "native-timy-device-id")
            direct.start()
            credentials = Self.loadCredentials()
            if credentials?.usb == nil { wifiBackup = credentials }
            if let usb = credentials?.usb {
                if let encoded = try? JSONEncoder().encode(usb),
                   let checked = try? NativeUsbBootstrap.parse(encoded, deviceID: deviceID) { configureUsbTransport(checked) }
                else { credentials = nil }
            }
            writeUsbIdentity()
        }
        updateReadiness(now: monoUs())
        evidenceTimer = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 500_000_000)
                guard let self, !Task.isCancelled else { return }
                let now = monoUs()
                if self.persistent && now - self.lastUsbCheckUs >= 1_000_000 {
                    self.lastUsbCheckUs = now; self.checkUsbBootstrap(); self.writeUsbIdentity()
                    if self.directActive && !self.connected {
                        if self.lostDirectUs == nil { self.lostDirectUs = now }
                        if now - (self.lostDirectUs ?? now) >= 5_000_000 { self.tryWifiBackup() }
                    } else { self.lostDirectUs = nil }
                }
                if self.connected {
                    if now - self.lastReceivedUs > NativeSyncLimits.connectionAgeUs {
                        self.disconnected("连接超时，原片继续保存；正在重连")
                    }
                } else if self.connecting {
                    if now - self.lastReceivedUs > 12_000_000 { self.disconnected("握手超时，正在重连") }
                } else if !self.needsPair { self.connect() }
                self.updateReadiness(now: now)
                self.checkpointIfDue(now: now)
            }
        }
        maintenance = Task { [weak self] in
            while !Task.isCancelled {
                let recovering = self?.readiness == .slowLink || self?.readiness == .poorMap || self?.awaitingTiming == true
                let preparingTimedHeat = self?.currentHeat?.orderOnly == false && self?.currentHeat?.state != "closed" && self?.archive == nil
                let timed = preparingTimedHeat || (self?.archive != nil && self?.archive?.invalidFromClientUs == nil && self?.recordingOrderOnly == false)
                let age = self?.lastQualifiedSample.map { Double(monoUs()) - NativeClockPrecision.mid($0) }
                try? await Task.sleep(nanoseconds: NativeProbeSchedule.delayNs(timed: timed, recovering: recovering, ageUs: age))
                guard let self, !Task.isCancelled else { return }
                if self.connected {
                    await self.sync()
                    await self.reportNativeStatus()
                }
            }
        }
        polling = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 2_000_000_000)
                guard let self, !Task.isCancelled else { return }
                if self.connected, let ws = self.socket, let info = try? await self.request("/api/native/session"),
                   self.socket === ws, (info["sessionId"] as? String).map({ $0 == self.sessionID }) ?? true {
                    self.supportsNativeStatus = (info["features"] as? [String])?.contains("native-status-v1") == true
                    self.cableClock = self.directActive && (info["features"] as? [String])?.contains("usb-clock-v1") == true
                    self.supportsAutoSync = (info["features"] as? [String])?.contains(NativeClockPrecision.version) == true
                    self.pcAppVersion = info["appVersion"] as? String
                    let transport = info["transport"] as? [String: Any]
                    let apiVersion = info["nativeApiVersion"] as? Int ?? 1
                    if self.nativeApiVersion != apiVersion { self.nativeApiVersion = apiVersion }
                    let stops = (info["stopRequests"] as? [[String: Any]] ?? []).compactMap { $0["captureId"] as? String }
                    if self.stopCaptureIds != stops { self.stopCaptureIds = stops }
                    self.transportLabel = transport?["label"] as? String ?? "传输接口未确认"
                    let wanted = info["previewWanted"] as? Bool ?? false
                    if self.previewWanted != wanted { self.previewWanted = wanted }
                    if !wanted { self.closeStream() }
                }
            }
        }
    }
    deinit {
        receiving?.cancel(); maintenance?.cancel(); burst?.cancel()
        polling?.cancel(); evidenceTimer?.cancel(); streamSending?.cancel()
        socket?.cancel(); streamSocket?.cancel()
        usbTransport?.invalidateAndCancel()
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
            let (bytes, response) = try await manualTransport.data(for: request)
            guard let http = response as? HTTPURLResponse else { throw failure("电脑响应无效") }
            let data = (try? JSONSerialization.jsonObject(with: bytes)) as? [String: Any] ?? [:]
            guard (200..<300).contains(http.statusCode) else {
                throw failure((data["error"] as? String) ?? "配对失败（\(http.statusCode)），请扫描电脑当前二维码")
            }
            guard data["protocol"] as? Int == 4, let token = data["token"] as? String, !token.isEmpty else { throw failure("需要协议v4电脑程序") }
            let value = NativeCredentials(server: target.server, token: token, computerId: data["computerId"] as? String)
            if persistent { try Self.saveCredentials(value) }
            wifiBackup = value
            manualPreferred = true
            disconnected("已配对，正在建立时间连接")
            usbTransport?.invalidateAndCancel(); usbTransport = nil; transport = manualTransport
            credentials = value; needsPair = false; resetSession("")
            updateReadiness(now: monoUs()); pairingRevision += 1; connect()
        } catch {
            if (error as NSError).domain == NSURLErrorDomain && [-1200, -1202].contains((error as NSError).code) {
                status = "电脑HTTPS证书尚未被系统信任，请先按电脑“设备与配对”页面完成证书信任，再扫码；不跳过证书校验"
            } else { status = "配对失败：\(error.localizedDescription)" }
        }
    }
    private func tryWifiBackup() {
        guard let backup = wifiBackup, let pc = backup.computerId, pc == credentials?.usb?.computerId,
              archive == nil || archive?.computerId == pc else { return }
        disconnected("USB断开，尝试 Wi-Fi")
        usbTransport?.invalidateAndCancel(); usbTransport = nil; transport = manualTransport
        credentials = backup; needsPair = false; resetSession("")
        pairingRevision += 1; connect()
    }
    private func configureUsbTransport(_ bootstrap: NativeUsbBootstrap) {
        usbTransport?.invalidateAndCancel()
        let configuration = URLSessionConfiguration.default
        configuration.waitsForConnectivity = false
        let session = URLSession(configuration: configuration, delegate: NativeUsbTrust(bootstrap), delegateQueue: nil)
        usbTransport = session; transport = session
    }
    private var usbDocuments: URL? { FileManager.default.urls(for: .documentDirectory, in: .userDomainMask).first }
    private func writeUsbIdentity() {
        guard persistent, let folder = usbDocuments else { return }
        do {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            var value: [String: Any] = ["version": 1, "deviceId": deviceID, "appVersion": Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.5.16",
                                        "connected": connected && credentials?.usb != nil]
            if let tunnel = direct.identity { value["direct"] = tunnel }
            if let usb = credentials?.usb {
                value["bootstrapId"] = usb.bootstrapId; value["computerId"] = usb.computerId; value["sessionId"] = usb.sessionId
            }
            let bytes = try JSONSerialization.data(withJSONObject: value, options: [.sortedKeys])
            let path = folder.appendingPathComponent(NativeUsbBootstrap.identityFile)
            if (try? Self.readMailbox(path, maximum: 16_384)) != bytes {
                try bytes.write(to: path, options: .atomic)
                #if os(iOS)
                try FileManager.default.setAttributes([.protectionKey: FileProtectionType.completeUntilFirstUserAuthentication], ofItemAtPath: path.path)
                #endif
            }
        } catch { if !connected { status = "USB连接信息尚未保存，请检查手机存储空间后重试" } }
    }
    static func readMailbox(_ path: URL, maximum: Int) throws -> Data {
        let descriptor = open(path.path, O_RDONLY | O_NOFOLLOW | O_NONBLOCK)
        guard descriptor >= 0 else { throw failure("无法打开USB连接文件") }
        let file = FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
        defer { try? file.close() }
        var metadata = stat()
        guard fstat(descriptor, &metadata) == 0, metadata.st_mode & mode_t(S_IFMT) == mode_t(S_IFREG),
              metadata.st_size > 0, metadata.st_size <= Int64(maximum) else { throw failure("USB连接文件大小无效") }
        var bytes = Data()
        while bytes.count <= maximum {
            guard let chunk = try file.read(upToCount: maximum + 1 - bytes.count), !chunk.isEmpty else { break }
            bytes.append(chunk)
        }
        guard bytes.count == Int(metadata.st_size), bytes.count <= maximum else { throw failure("USB连接文件大小已改变") }
        return bytes
    }
    private func checkUsbBootstrap() {
        guard !pairing, let folder = usbDocuments else { return }
        let path = folder.appendingPathComponent(NativeUsbBootstrap.connectionFile)
        guard FileManager.default.fileExists(atPath: path.path) else { return }
        do {
            let bytes = try Self.readMailbox(path, maximum: 65_536)
            if try acceptUsbBootstrap(bytes) { try? FileManager.default.removeItem(at: path) }
        } catch { if !connected { status = "USB自动连接尚未完成，请保持插线，电脑会自动重试" } }
    }
    @discardableResult func acceptUsbBootstrap(_ data: Data) throws -> Bool {
        let usb = try NativeUsbBootstrap.parse(data, deviceID: deviceID, allowLoopback: !persistent, directPort: direct.identity?["api"] as? Int)
        guard !pairing else { return false }
        // Changing computers during capture must not associate a recording with
        // a different race. A reconnect/restart of this PC preserves originals
        // but interrupts timing evidence through the existing recovery path.
        if let archive, archive.computerId != usb.computerId {
            status = "录像中保留当前电脑；停录后会自动连接USB电脑"; return false
        }
        if credentials?.usb == nil && (manualPreferred && (connected || connecting) || archive != nil && connected) {
            return false
        }
        let next = NativeCredentials(server: usb.server, token: usb.token, usb: usb)
        if credentials == next && !needsPair {
            if !connected && !connecting { connect() }
            return true
        }
        // The cable listener ports are process-local. Never replace a saved QR
        // credential with them or replay an old local port on next launch.
        if persistent && usb.version == 1 && wifiBackup == nil { try Self.saveCredentials(next) }
        manualPreferred = false
        disconnected("已识别USB电脑，正在自动连接…")
        credentials = next; configureUsbTransport(usb); needsPair = false; resetSession("")
        transportLabel = usb.version == 2 ? "USB直连 · 连接中" : "USB有线 · 自动连接中"
        updateReadiness(now: monoUs()); pairingRevision += 1; connect(); writeUsbIdentity()
        return true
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
                    let (message, received) = try await Self.timedReceive(ws)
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
                    self.disconnected(self.credentials?.usb != nil ? "USB连接已中断或电脑已重启，插回USB后会自动重连；原片保留" : "配对失效或旧客户端仍占用；结束旧组并关闭旧网页后重新扫码")
                } else { self.disconnected("连接中断，原片继续保存；正在重连") }
            }
        }
    }
    // Timestamp completion before returning to the UI actor. Preview rendering
    // must not be counted as network round-trip time.
    nonisolated private static func timedReceive(_ ws: URLSessionWebSocketTask) async throws -> (URLSessionWebSocketTask.Message, Int64) {
        let message = try await ws.receive()
        return (message, monoUs())
    }
    private func receive(_ bytes: Data, received: Int64) throws {
        let envelope = try decoder.decode(NativeEnvelope.self, from: bytes)
        guard let object = try JSONSerialization.jsonObject(with: bytes) as? [String: Any], let body = object["data"] else { return }
        let data = try JSONSerialization.data(withJSONObject: body)
        defer { updateReadiness(now: monoUs()) }
        switch envelope.type {
        case "cameraCommand":
            if let command = body as? [String: Any] { cameraCommand(command) }
        case "previewSignal":
            if let signal = body as? [String: Any] { onPreviewSignal?(signal) }
        case "state":
            let state = try decoder.decode(NativeState.self, from: data)
            if let usb = credentials?.usb, usb.sessionId != state.sessionId {
                needsPair = true; disconnected("电脑已重启，等待USB自动重新连接"); return
            }
            guard state.protocol == 4 else { needsPair = true; disconnected("电脑协议不匹配，需要v4"); return }
            let restartSync = !connected || state.sessionId != sessionID
            if state.sessionId != sessionID { resetSession(state.sessionId) }
            if let expected = credentials?.usb?.computerId ?? credentials?.computerId, state.computerId != expected {
                needsPair = true; disconnected("电脑标识与配对不符，请重新配对"); return
            }
            if computerID != state.computerId { computerID = state.computerId; pairingRevision += 1 }
            connecting = false; connected = true; timyOnline = state.timyOnline
            if restartSync { startBurst() }
            currentHeat = state.currentHeat?.heat
            if let archive, archive.invalidFromClientUs == nil, archive.heatId == currentHeat?.id, archive.sessionId == currentHeat?.sessionId {
                self.archive?.start = currentHeat?.start
            }
            if !state.timyOnline {
                if !recordingOrderOnly { interruptEvidence("录像期间Timy3离线，需要重新核验") }
                latestClock = nil; anchors = []
            } else if let clock = state.deviceClock { acceptClock(clock) }
            status = state.timyOnline ? "电脑已连接；持续采样对齐中" : "电脑已连接，等待Timy3在线"
        case "deviceClock":
            let packet = try decoder.decode(NativeClockPacket.self, from: data)
            guard connected, timyOnline, packet.sessionId == sessionID else { return }
            acceptClock(packet.reading)
        case "sync":
            let reply = try decoder.decode(NativeSyncReply.self, from: data)
            guard connected, reply.sessionId == sessionID, reply.clockEpoch == clockEpoch, let sent = pending.removeValue(forKey: reply.id), sent == reply.t1 else { return }
            let sample = NativeSyncSample(id: reply.id, proof: reply.proof, t1: sent, t2: reply.t2, t3: reply.t3, t4: received)
            guard sample.valid else { return }
            if sample.rtt <= NativeClockPrecision.maxRtt {
                if let before = lastQualifiedSample, NativeClockPrecision.isStep(before, sample) {
                    if !recordingOrderOnly, archive?.clockEpoch == clockEpoch {
                        awaitingTiming = false
                        logSync("clock-step", now: received)
                        archive?.invalidate(at: before.t4, reason: "检测到手机与电脑时钟跳变")
                        evidenceWarning = "同步证据已中断：时钟跳变；原片继续保存"
                        checkpointIfDue(now: received, force: true)
                    }
                    resetClockEpoch()
                    return
                }
                lastQualifiedSample = sample
            }
            // Bound history even if the last reply in every burst is lost.
            if samples.count >= 6000 { samples.removeFirst(samples.count - 5999) }
            samples.append(sample)
            // Preserve slow observations too. Fit once at the end of a burst
            // to keep regression work off the path to the next measurement.
            if let outstanding = pendingCable, outstanding.id == reply.id {
                pendingCable = nil
                if let next = outstanding.burst.following(rtt: sample.rtt, now: monoUs()),
                   sendCableProbe(next) { return }
            }
            // Four attempts per 43 ms plus the initial connection burst.
            samples.removeAll { received - $0.t4 > NativeSyncLimits.historyUs }
            if let map = NativeClockMap.make(session: sessionID, samples: NativeClockMap.fitInput(samples, now: received), now: received, epoch: clockEpoch) {
                // A sliding bucket boundary can temporarily lose a fit point.
                // Never refresh the previous proof's timestamp or archive it twice.
                if let previous = latestMap, !map.usable,
                   previous.canBridge(map, observation: sample) { return }
                latestMap = map; maps.append(map); maps = Array(maps.suffix(120))
            }
        case "error":
            status = (body as? [String: Any])?["message"] as? String ?? "电脑拒绝操作"
        default: break
        }
    }
    private func acceptClock(_ clock: NativeDeviceClock) {
        guard clock.sessionId == sessionID, clock.id != latestClock?.id, clock.hostUs > lastTimyHostUs,
              !clock.connectionId.isEmpty, !clock.deviceId.isEmpty,
              clock.source == "timy" || (!persistent && clock.source == "simulation"),
              (0..<86_400_000_000).contains(clock.deviceTimeUs) else { return }
        if let last = latestClock {
            if last.connectionId != clock.connectionId || last.deviceId != clock.deviceId || last.source != clock.source {
                interruptEvidence("Timy3连接已改变，需要新录像重新对齐")
                anchors = []
            } else if clock.deviceTimeUs < last.deviceTimeUs ||
                        abs(Double(clock.deviceTimeUs - last.deviceTimeUs) - Double(clock.hostUs - last.hostUs)) > NativeSyncLimits.clockJumpUs {
                interruptEvidence("Timy3时钟回拨、跨午夜或USB延迟异常，需要人工核验")
                anchors = []
            }
        }
        lastTimyHostUs = clock.hostUs
        latestClock = clock; anchors.append(clock); anchors = Array(anchors.suffix(30))
    }
    private func resetSession(_ session: String) {
        if session != sessionID {
            interruptEvidence("电脑已重启或同步会话改变，需要新录像重新对齐")
            lastTimyHostUs = 0; supportsNativeStatus = false; lastStatusUs = 0
        }
        sessionID = session; resetClockEpoch(); anchors = []; latestClock = nil; currentHeat = nil
    }
    private func resetClockEpoch() {
        pendingCable = nil
        clockEpoch = UUID().uuidString; samples = []; pending = [:]; maps = []; latestMap = nil; lastQualifiedSample = nil
    }
    private func disconnected(_ reason: String) {
        cableClock = false; direct.resetClock()
        interruptEvidence(reason)
        receiving?.cancel(); burst?.cancel(); socket?.cancel(with: .goingAway, reason: nil); socket = nil
        computerID = nil; pcAppVersion = nil
        closeStream(); connecting = false; connected = false; timyOnline = false; previewWanted = false; status = reason
        stopCaptureIds = []; nativeApiVersion = 0; supportsNativeStatus = false; supportsAutoSync = false; lastStatusUs = 0
        // A reconnect, including one to the same session, needs new sync samples.
        // Keep the highest seen USB timestamp so a replayed state cannot re-arm.
        resetSession(sessionID)
        updateReadiness(now: monoUs())
    }
    func recordingReadiness(now: Int64 = monoUs()) -> NativeRecordingReadiness {
        if persistent && connected && (!supportsAutoSync || computerID == nil || pcAppVersion == nil) { return .unsupportedComputer }
        return NativeRecordingReadiness.evaluate(paired: credentials != nil && !needsPair, authenticated: connected && socket != nil &&
            now >= lastReceivedUs && now - lastReceivedUs <= NativeSyncLimits.connectionAgeUs,
            session: sessionID, timyOnline: timyOnline, map: latestMap, anchor: latestClock, now: now,
            allowSimulation: !persistent)
    }
    private func logSync(_ event: String, now: Int64) {
        guard archive != nil, !recordingOrderOnly else { return }
        let recent = samples.filter { $0.t4 <= now && now - $0.t4 <= NativeSyncLimits.mapAgeUs }
        let entry = NativeSyncDiagnostic(atClientUs: now, event: event, state: String(describing: readiness),
            previousMapUs: archive?.maps.last?.sampledClientUs, currentMapUs: latestMap?.sampledClientUs,
            lastQualifiedUs: lastQualifiedSample?.t4, rttUs: latestMap?.rttUs, residualUs: latestMap?.fitResidualUs,
            recentCount: recent.count, qualifiedCount: recent.filter { $0.rtt <= NativeClockPrecision.maxRtt }.count,
            rejection: latestMap?.rejection(at: now), fitState: latestMap?.driftState, spanUs: latestMap?.sampleSpanUs)
        var log = archive?.syncDiagnostics ?? []
        log.append(entry)
        archive?.syncDiagnostics = Array(log.suffix(64))
    }
    private func updateReadiness(now: Int64) {
        let state = recordingReadiness(now: now)
        if readiness != state { readiness = state }
        guard archive != nil, archive?.invalidFromClientUs == nil else { return }
        guard !recordingOrderOnly else { return }
        guard archive?.sessionId == sessionID, archive?.clockEpoch == clockEpoch else {
            interruptEvidence("对时会话已改变")
            return
        }
        // A tentative map without a corroborating USB reading is not yet
        // a timed prefix. Do not freeze the entire take on its first miss.
        let confirmed = archive?.evidenceThroughClientUs != nil
        guard state == .ready, let map = latestMap, map.usable, let anchor = latestClock else {
            switch state {
            case .slowLink, .poorMap, .waitingForMap, .calibrating, .waitingForAnchor:
                if !confirmed {
                    archive?.maps.removeAll()
                    archive?.anchors.removeAll()
                    if !awaitingTiming { logSync("waiting", now: now); awaitingTiming = true }
                    return
                }
                if let last = archive?.maps.last, now >= last.sampledClientUs,
                   Double(now - last.sampledClientUs) <= NativeClockPrecision.supportAge {
                    if !awaitingTiming { logSync("waiting", now: now); awaitingTiming = true }
                    return
                }
            default: break
            }
            interruptEvidence(state.reason ?? "缺少连续计时证据")
            return
        }
        if awaitingTiming && confirmed {
            guard let last = archive?.maps.last, last.overlaps(map) else {
                if cableClock, let previous = archive?.maps.last,
                   previous.canWaitForOverlap(map, now: now) {
                    readiness = .poorMap
                    return
                }
                interruptEvidence("前后对时证据不连续")
                return
            }
        }
        if awaitingTiming { logSync("recovered", now: now) }
        if archive?.maps.last?.id != map.id { archive?.maps.append(map) }
        if archive?.anchors.last?.id != anchor.id { archive?.anchors.append(anchor) }
        if awaitingTiming { awaitingTiming = false }
        trackEvidence(now: now)
    }
    private func trackEvidence(now: Int64) {
        guard let map = latestMap, let stamp = latestClock?.clientTime(using: map),
              let started = archive?.recordingStartedClientUs else { return }
        // The newest USB reading and network map jointly bound this prefix.
        let through = min(stamp, map.sampledClientUs, now)
        let previous = archive?.evidenceThroughClientUs ?? 0
        if through >= started { archive?.evidenceThroughClientUs = max(previous, through) }
    }
    private func interruptEvidence(_ reason: String) {
        guard archive != nil, archive?.invalidFromClientUs == nil else { return }
        awaitingTiming = false
        logSync(reason, now: monoUs())
        archive?.interrupt(reason: reason)
        evidenceWarning = "同步证据已中断：\(reason)；原片继续保存"
        checkpointIfDue(now: monoUs(), force: true)
    }
    private func checkpointIfDue(now: Int64, force: Bool = false) {
        guard let archive, let archiveFolder, !savedFrozenEvidence,
              force || now - lastCheckpointUs >= NativeSyncLimits.checkpointUs else { return }
        if checkpointInFlight {
            checkpointNeedsFlush = checkpointNeedsFlush || force
            return
        }
        checkpointInFlight = true; lastCheckpointUs = now
        checkpointQueue.async { [weak self] in
            let file = archiveFolder.appendingPathComponent("alignment-checkpoint.json")
            let errorText: String?
            do {
                try JSONEncoder().encode(archive).write(to: file, options: .atomic)
                errorText = nil
            } catch { errorText = error.localizedDescription }
            DispatchQueue.main.async {
                guard let self else { return }
                self.checkpointInFlight = false
                if self.archiveFolder == archiveFolder {
                    if let errorText {
                        self.evidenceWarning = "时间证据周期保存失败：\(errorText)；原片继续保存"
                    } else {
                        self.savedFrozenEvidence = archive.invalidFromClientUs != nil
                        if self.archive?.invalidFromClientUs == nil { self.evidenceWarning = nil }
                    }
                }
                if self.checkpointNeedsFlush {
                    self.checkpointNeedsFlush = false
                    self.checkpointIfDue(now: monoUs(), force: true)
                }
            }
        }
    }
    private func reportNativeStatus() async {
        let now = monoUs()
        guard connected, supportsNativeStatus, let ws = socket, !sessionID.isEmpty,
              lastStatusUs == 0 || now - lastStatusUs >= Self.statusIntervalUs else { return }
        lastStatusUs = now
        guard let bytes = try? nativeStatusBytes(now: now) else { return }
        try? await ws.send(.string(String(decoding: bytes, as: UTF8.self)))
    }
    func nativeStatusBytes(now: Int64) throws -> Data {
        var sync: [String: Any] = ["quality": recordingReadiness(now: now).quality]
        if let map = latestMap, map.isFresh(session: sessionID, now: now) {
            if let estimate = map.prediction(at: now) { sync["predictionUs"] = estimate }
            if map.rttUs.isFinite, map.rttUs >= 0 { sync["rttUs"] = map.rttUs }
            if map.jitterUs.isFinite, map.jitterUs >= 0 { sync["jitterUs"] = map.jitterUs }
        }
        var body: [String: Any] = ["sessionId": sessionID, "sync": sync]
        if onCameraCommand != nil { body["cameraStamp"] = now }
        if let uploadQueue, let data = try? JSONEncoder().encode(uploadQueue),
           let queue = try? JSONSerialization.jsonObject(with: data) { body["queue"] = queue }
        return try JSONSerialization.data(withJSONObject: ["type": "nativeStatus", "data": body])
    }
    #if NATIVE_BATCH1_TESTS
    func injectDisconnect() { disconnected("测试：录像中连接中断") }
    #endif
    private func startBurst() {
        burst?.cancel()
        burst = Task { [weak self] in
            for _ in 0..<30 {
                guard !Task.isCancelled else { return }
                await self?.sync(); try? await Task.sleep(nanoseconds: 50_000_000)
            }
        }
    }
    private func sendCableProbe(_ burst: NativeProbeSchedule.CableBurst) -> Bool {
        guard let socket, connected, !sessionID.isEmpty else { return false }
        let id = UUID().uuidString
        if cableClock, let usb = credentials?.usb, directActive,
           let sent = direct.probe(token: usb.token, session: sessionID, epoch: clockEpoch, id: id, reply: { [weak self, weak socket] bytes, arrived in
               Task { @MainActor in
                   guard let self, let socket, self.socket === socket, self.cableClock,
                         (try? self.decoder.decode(NativeEnvelope.self, from: bytes))?.type == "sync" else { return }
                   try? self.receive(bytes, received: arrived)
               }
           }) {
            pending[id] = sent
            pendingCable = (id, burst)
            return true
        }
        return false
    }

    private func sync() async {
        guard let socket, !sessionID.isEmpty else { return }
        let now = monoUs()
        pending = pending.filter { now - $0.value <= NativeSyncLimits.mapAgeUs }
        if sendCableProbe(.init(started: now)) { return }
        let id = UUID().uuidString
        // Both strings are locally generated UUIDs. Prepare before measuring RTT.
        let prefix = #"{"type":"sync","data":{"id":"\#(id)","clockEpoch":"\#(clockEpoch)","t1":"#
        let sent = monoUs()
        pending[id] = sent
        do {
            try await socket.send(.string(prefix + String(sent) + "}}"))
        } catch { status = "同步发送失败，等待重连；原片继续保存" }
    }
    func reportLifecycleIssue(_ text: String) { status = text }
    func beginRecording(folder: URL) throws {
        guard !pairing else { throw failure("请等待电脑配对结束，再开始录像") }
        let now = monoUs()
        let timing = recordingReadiness(now: now)
        if let reason = timing.captureBlock(orderOnly: orderOnly) { throw failure(reason) }
        guard archive == nil else { throw failure("上次录像时间记录尚未保存，请先停止并检查原片") }
        let heat = currentHeat?.state != "closed" ? currentHeat : nil
        let timed = !orderOnly && timing == .ready
        var initial = NativeAlignmentArchive(session: sessionID, heat: heat,
                                             maps: timed ? maps.filter(\.usable) : [], anchors: timed ? anchors : [])
        initial.clockEpoch = clockEpoch
        initial.clientDeviceId = deviceID; initial.computerId = computerID; initial.recordingStartedClientUs = now
        try JSONEncoder().encode(initial).write(to: folder.appendingPathComponent("alignment-initial.json"), options: .atomic)
        recordingOrderOnly = orderOnly
        awaitingTiming = !timed && !recordingOrderOnly
        archive = initial; archiveFolder = folder
        evidenceWarning = nil; lastCheckpointUs = now
        checkpointNeedsFlush = false; savedFrozenEvidence = false
    }
    func recordingStartBlock() -> String? {
        guard let archive, archive.sessionId == sessionID else { return "同步会话已改变，请重新开录" }
        guard archive.heatId == (currentHeat?.state == "closed" ? nil : currentHeat?.id),
              recordingOrderOnly == orderOnly else { return "组次已改变，请重新开录" }
        return recordingReadiness().captureBlock(orderOnly: recordingOrderOnly)
    }
    func finishRecording() throws -> URL? {
        updateReadiness(now: monoUs())
        guard var archive, let folder = archiveFolder else { return nil }
        if awaitingTiming && !recordingOrderOnly && archive.invalidFromClientUs == nil {
            logSync("stopped-while-waiting", now: monoUs())
            archive.syncDiagnostics = self.archive?.syncDiagnostics
            archive.interrupt(reason: "停录时对时尚未恢复")
        }
        if archive.evidenceCompleteness == nil { archive.evidenceCompleteness = "finalized" }
        defer { self.archive = nil; archiveFolder = nil; awaitingTiming = false; recordingOrderOnly = false }
        let file = folder.appendingPathComponent("timy-alignment.json")
        try JSONEncoder().encode(archive).write(to: file, options: .atomic)
        return file
    }
    func liveTime() -> NativeAlignedTime? {
        guard !recordingOrderOnly, !orderOnly, recordingReadiness() == .ready else { return nil }
        return NativeAlignmentArchive(session: sessionID, heat: currentHeat, maps: maps, anchors: anchors).align(clientUs: monoUs(), frameClockVerified: true)
    }
    func request(_ path: String, method: String = "GET", body: Data? = nil, contentType: String = "application/json") async throws -> [String: Any] {
        guard let credentials else { throw NativeHTTPError(status: 401, message: "请打开电脑软件并插入USB线，等待自动连接") }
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
            if self.credentials == credentials, [401, 403].contains(code) { needsPair = true; disconnected(credentials.usb != nil ? "等待USB自动恢复连接；本机文件保留" : "配对已失效，请重新扫码；本机文件保留") }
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
                    let status = "电脑监看：已发送编码流 · 接收帧率见电脑"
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
        if let map, map.isFresh(session: session, now: sentUs), map.usable {
            header["clockSessionId"] = session; header["clockOffsetUs"] = map.offsetUs
            header["clockRttUs"] = map.rttUs; header["clockJitterUs"] = map.jitterUs; header["clockSampledClientUs"] = map.sampledClientUs
        }
        let json = try JSONSerialization.data(withJSONObject: header)
        var size = UInt32(json.count).bigEndian; var output = withUnsafeBytes(of: &size) { Data($0) }
        output.append(json); output.append(packet.suffix(from: 4+length)); return output
    }
}

import Foundation
import Security
import Darwin

// Only the local fixture's generated CA is trusted in this test transport.
// Production uses URLSession.shared and the system certificate trust policy.
final class FixtureTrust: NSObject, URLSessionDelegate {
    let root: SecCertificate
    init(_ data: Data) { root = SecCertificateCreateWithData(nil, data as CFData)! }
    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        guard challenge.protectionSpace.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              let trust = challenge.protectionSpace.serverTrust else { completionHandler(.performDefaultHandling, nil); return }
        SecTrustSetAnchorCertificates(trust, [root] as CFArray); SecTrustSetAnchorCertificatesOnly(trust, true)
        guard SecTrustEvaluateWithError(trust, nil) else { completionHandler(.cancelAuthenticationChallenge, nil); return }
        completionHandler(.useCredential, URLCredential(trust: trust))
    }
}
@main struct NativeLinkNetworkTests {
    @MainActor static func wait(_ message: String, _ predicate: () -> Bool, timeoutUs: Int64 = 45_000_000, detail: () -> String = { "" }) async throws {
        let deadline = monoUs() + timeoutUs
        var satisfied = predicate()
        while !satisfied, monoUs() < deadline { try await Task.sleep(nanoseconds: 50_000_000); satisfied = predicate() }
        if !satisfied { print("::error::wait failed: \(message) \(detail())") }
        precondition(satisfied, message + " " + detail()); print("PASS \(message)")
    }
    // Every remaining hard assertion goes through require so a trap on a CI
    // runner always leaves a ::error:: annotation naming the failed check;
    // a bare precondition or force unwrap would exit 133 with no visible cause.
    @MainActor static func require(_ condition: Bool, _ message: String) {
        if !condition { print("::error::require failed: \(message)") }
        precondition(condition, message)
    }
    // beginRecording re-evaluates readiness at call time; the stored readiness
    // the test polls can be up to one evidence-timer tick stale, and the
    // support-window gates are time-sensitive, so a single attempt can throw
    // on a slow runner even though qualified support is present. Retry until
    // the fresh evaluation inside beginRecording accepts.
    @MainActor static func beginRecordingEventually(_ link: NativeTimyLink, folder: URL) async throws {
        let deadline = monoUs() + 120_000_000
        var lastError: Error?
        while monoUs() < deadline {
            do { try link.beginRecording(folder: folder); return } catch {
                lastError = error
                try await Task.sleep(nanoseconds: 100_000_000)
            }
        }
        print("::error::beginRecording failed: \(String(describing: lastError)) fresh=\(link.recordingReadiness()) stored=\(link.readiness) map=\(String(describing: link.latestMap))")
        throw lastError ?? NSError(domain: "NativeLinkNetworkTests", code: 1, userInfo: [NSLocalizedDescriptionKey: "beginRecording did not succeed before deadline"])
    }
    static func checkpoint(at file: URL) -> [String: Any]? {
        guard let data = try? Data(contentsOf: file) else { return nil }
        return (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
    }
    static func checkpointAcknowledged(at file: URL) -> Bool {
        guard let value = checkpoint(at: file), let acknowledged = value["acknowledged"] as? Bool else { return false }
        return acknowledged
    }
    @MainActor static func main() async throws {
        setbuf(stdout, nil)
        let folder = URL(fileURLWithPath: CommandLine.arguments[1]), port = try String(contentsOf: folder.appendingPathComponent("port.txt"), encoding: .utf8)
        let trust = FixtureTrust(try Data(contentsOf: folder.appendingPathComponent("root.der")))
        let transport = URLSession(configuration: .ephemeral, delegate: trust, delegateQueue: nil)
        let link = NativeTimyLink(persistent: false, transport: transport)
        let server = "https://127.0.0.1:\(port)"
        await link.pair(server + "/setup#secret=fixture-secret")
        try await wait("native app pairs and receives v4 state over TLS", { link.connected && link.timyOnline && link.currentHeat?.start != nil }, detail: { "status=\(link.status) connected=\(link.connected)" })
        let early = folder.appendingPathComponent("early-capture")
        try FileManager.default.createDirectory(at: early, withIntermediateDirectories: true)
        try link.beginRecording(folder: early)
        require(link.recordingStartBlock() == nil && link.awaitingTiming, "early capture should not require a drift fit")
        guard let earlyFile = try link.finishRecording() else { preconditionFailure("missing early archive") }
        let untimed = try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: earlyFile))
        require(untimed.maps.isEmpty && untimed.anchors.isEmpty, "early capture cannot fabricate timing evidence")
        print("PASS immediate capture without timing evidence")
        try await wait("native text WebSocket sync produces five-sample clock maps", { link.latestMap != nil && link.latestClock != nil }, detail: { "status=\(link.status) map=\(String(describing: link.latestMap))" })
        try await wait("recording waits for qualified tracking support", { link.recordingReadiness() == .ready }, timeoutUs: 120_000_000, detail: { "fresh=\(link.recordingReadiness()) stored=\(link.readiness) map=\(String(describing: link.latestMap))" })
        var live: NativeAlignedTime?
        try await wait("live mapped device time is available", { live = link.liveTime(); return live?.deviceTimeUs != nil && live?.elapsedUs != nil }, timeoutUs: 120_000_000, detail: { "fresh=\(link.recordingReadiness()) stored=\(link.readiness) map=\(String(describing: link.latestMap))" })
        print("PASS native CoreMedia clock and live Timy3 fixture time map independently of message-arrival display")
        let recording = folder.appendingPathComponent("recording")
        try FileManager.default.createDirectory(at: recording, withIntermediateDirectories: true)
        try await wait("native v2 capabilities remain separate from v4 transport", { link.nativeApiVersion == 2 })
        let lifecycle = NativeCaptureLifecycle(link: link)
        lifecycle.change(folder: recording, heatId: "fixture-heat", session: link.sessionID, state: "starting", note: "fixture")
        // The fixture drops the first acknowledgement; the lifecycle backs off
        // (2s, then doubling) before retrying, and a slow runner can push the
        // first failure past any fixed sleep. Poll with retries until the
        // acknowledgement is persisted instead of assuming a fixed delay.
        let checkpointFile = recording.appendingPathComponent("capture-state.json")
        let ackDeadline = monoUs() + 30_000_000
        while !checkpointAcknowledged(at: checkpointFile), monoUs() < ackDeadline {
            await lifecycle.retry()
            try await Task.sleep(nanoseconds: 200_000_000)
        }
        require(checkpointAcknowledged(at: checkpointFile), "persisted capture state acknowledgement missing: \(String(describing: checkpoint(at: checkpointFile)))")
        print("PASS persisted capture state retries a lost acknowledgement without changing capture identity")
        let recoveredLifecycle = NativeCaptureLifecycle(link: link, root: folder)
        recoveredLifecycle.recover()
        try await wait("process recovery marks abandoned capture as incomplete", {
            guard let update = checkpoint(at: checkpointFile)?["update"] as? [String: Any] else { return false }
            return update["state"] as? String == "failed" && update["heatId"] as? String == "fixture-heat"
        }, detail: { String(describing: checkpoint(at: checkpointFile)) })
        print("PASS process recovery preserves its old group instead of claiming saved")
        try await wait("recording waits for qualified tracking support", { link.recordingReadiness() == .ready }, timeoutUs: 120_000_000, detail: { "fresh=\(link.recordingReadiness()) stored=\(link.readiness) map=\(String(describing: link.latestMap))" })
        try await beginRecordingEventually(link, folder: recording)
        let frameClientUs = monoUs()
        try await Task.sleep(nanoseconds: 700_000_000)
        guard let file = try link.finishRecording() else { print("::error::finishRecording returned nil after beginRecording"); preconditionFailure("finishRecording returned nil") }
        recoveredLifecycle.change(folder: recording, heatId: "fixture-heat", session: link.sessionID, state: "saved", note: "original saved")
        let archive = try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: file))
        require(archive.maps.count > 0 && archive.anchors.count > 0 && archive.start != nil, "archive evidence incomplete maps=\(archive.maps.count) anchors=\(archive.anchors.count) start=\(String(describing: archive.start))")
        let time = archive.align(clientUs: frameClientUs, frameClockVerified: true)
        require(time.elapsedUs != nil && !time.timingAccuracyVerified, "align failed reasons=\(time.reasons) invalid=\(String(describing: archive.invalidReason)) maps=\(archive.maps.count) anchors=\(archive.anchors.count)")
        print("PASS per-recording original sync proof samples, USB anchors and shared START survive file recovery")
        try Data(repeating: 73, count: 2_200_000).write(to: recording.appendingPathComponent("recording.mp4"))
        for name in ["frames.json", "cadence-report.json", "capture-session.json"] {
            try Data("{\"fixture\":true}".utf8).write(to: recording.appendingPathComponent(name))
        }
        let uploader = NativeOriginalUploader(link: link, root: folder)
        uploader.paused = true; await uploader.enqueue(recording)
        try await wait("active capture pauses raw-video transfer", { uploader.status.contains("停录后") }, detail: { uploader.status })
        uploader.paused = false; await uploader.retry()
        try await wait("native uploader resumes a lost acknowledgement and confirms the exact original", { uploader.status.contains("完整确认") }, detail: { uploader.status })
        require(FileManager.default.fileExists(atPath: recording.appendingPathComponent("recording.mp4").path), "phone deleted the original after computer acknowledgement")
        print("PASS phone retains the original after computer acknowledgement")
        try await wait("desktop transport is labeled by the actual endpoint interface", { link.transportLabel == "local fixture transport" })
        let json = try JSONSerialization.data(withJSONObject: ["v": 1, "clientUs": monoUs()-5000])
        var length = UInt32(json.count).bigEndian
        var packet = withUnsafeBytes(of: &length) { Data($0) }; packet.append(json); packet.append(Data([0,0,0,2,65,1]))
        // Upload retries can outlast qualified support. Verify both contracts.
        let unclocked = try NativeStreamTiming.stamp(packet, queuedUs: monoUs()-1000, sentUs: monoUs(), map: nil, session: link.sessionID)
        let rawLength = [UInt8](unclocked.prefix(4)).reduce(0) { ($0 << 8) | Int($1) }
        let rawHeader = try JSONSerialization.jsonObject(with: unclocked.subdata(in: 4..<(4+rawLength))) as? [String: Any]
        require(rawHeader?["sentClientUs"] != nil && rawHeader?["clockSessionId"] == nil && unclocked.suffix(6) == packet.suffix(6), "preview without a clock must remain untimed")
        try await wait("qualified clock returns after upload", {
            guard let map = link.latestMap else { return false }
            return map.isFresh(session: link.sessionID, now: monoUs()) && map.usable
        })
        let stamped = try NativeStreamTiming.stamp(packet, queuedUs: monoUs()-1000, sentUs: monoUs(), map: link.latestMap, session: link.sessionID)
        require(stamped.suffix(6) == Data([0,0,0,2,65,1]), "stream stamp altered encoded bytes")
        let head = [UInt8](stamped.prefix(4)).reduce(0) { ($0 << 8) | Int($1) }
        guard let telemetry = try JSONSerialization.jsonObject(with: stamped.subdata(in: 4..<(4+head))) as? [String: Any] else { print("::error::stream telemetry is not a JSON object"); preconditionFailure("stream telemetry decode") }
        require(telemetry["sentClientUs"] != nil && telemetry["clockSessionId"] as? String == link.sessionID, "stream telemetry mismatch \(telemetry)")
        print("PASS stream diagnostics retain encoded bytes and use the current clock session")
        await link.publishPreview(Data([255,216,1,2,255,217]), clientUs: monoUs())
        let second = folder.appendingPathComponent("recording-2")
        try FileManager.default.createDirectory(at: second, withIntermediateDirectories: true)
        try await beginRecordingEventually(link, folder: second)
        _ = try await transport.data(from: URL(string: server + "/test/restart")!)
        try await wait("PC session restart is detected", { link.sessionID == "fixture-session-2" })
        guard let interruptedFile = try link.finishRecording() else { print("::error::finishRecording returned nil for interrupted recording"); preconditionFailure("finishRecording returned nil") }
        let interrupted = try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: interruptedFile))
        let interruptedTime = interrupted.align(clientUs: frameClientUs, frameClockVerified: true)
        require(interruptedTime.deviceTimeUs == nil, "restart mapped an old recording with new clock samples reasons=\(interruptedTime.reasons)")
        print("PASS restart cannot map an old recording with new clock samples")
        let (data, _) = try await transport.data(from: URL(string: server + "/test/stats")!)
        let statsObject = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] ?? [:]
        let stats = statsObject.mapValues { ($0 as? NSNumber)?.intValue ?? -1 }
        require(stats["textSyncs", default: -1] >= 5 && stats["binarySyncs", default: -1] == 0, "fixture sync stats \(stats)")
        print("fixture stats: \(stats)")
        require(stats["previewFrames", default: -1] >= 1, "previewFrames missing stats=\(stats)")
        require(stats["uploadCompleteCount", default: -1] >= 3, "uploadCompleteCount short stats=\(stats)")
        require(stats["failedVideoAck", default: -1] == 1, "failedVideoAck mismatch stats=\(stats)")
        require(stats["captureStates", default: -1] >= 2 && stats["failedCaptureAck", default: -1] == 1, "capture stats \(stats)")
        print("PASS native preview and hash-checked resumable original upload share the authenticated wired-capable connection")
        print("PASS native requests use the actual desktop v4 text-message format")
        await link.pair(server + "/setup#secret=wrong-secret")
        try await wait("HTTP pairing errors are surfaced without deleting recordings", { link.status.contains("fixture bad secret") }, detail: { link.status })
        let cert = try Data(contentsOf: folder.appendingPathComponent("root.der")).base64EncodedString()
        // A manually paired connection is intentionally sticky. Its existing
        // state and map cannot demonstrate that a USB bootstrap succeeded.
        let manualOffer = NativeUsbBootstrap(version: 1, deviceId: link.deviceID,
            server: URL(string: server)!, token: String(repeating: "a", count: 64),
            bootstrapId: UUID().uuidString, computerId: "fixture-usb-computer", sessionId: "fixture-session-2",
            rootCertificate: cert, serverCertificate: cert)
        try await wait("manual connection remains available", { link.connected })
        let replaced = try link.acceptUsbBootstrap(JSONEncoder().encode(manualOffer))
        require(!replaced && link.connected, "USB interrupted an active manual connection")
        let usbLink = NativeTimyLink(persistent: false, transport: transport)
        func usbOffer(_ session: String = "fixture-session-2", leaf: String? = nil) throws -> Data {
            try JSONEncoder().encode(NativeUsbBootstrap(version: 1, deviceId: usbLink.deviceID,
                server: URL(string: server)!, token: String(repeating: "a", count: 64),
                bootstrapId: UUID().uuidString, computerId: "fixture-usb-computer", sessionId: session,
                rootCertificate: cert, serverCertificate: leaf ?? cert))
        }
        let accepted = try usbLink.acceptUsbBootstrap(usbOffer())
        require(accepted, "USB bootstrap was not applied")
        try await wait("USB bootstrap connects without invoking QR pairing", { usbLink.connected && usbLink.sessionID == "fixture-session-2" && usbLink.latestMap != nil })
        let autoFolder = folder.appendingPathComponent("usb-recording")
        try FileManager.default.createDirectory(at: autoFolder, withIntermediateDirectories: true)
        try await beginRecordingEventually(usbLink, folder: autoFolder)
        let foreign = NativeUsbBootstrap(version: 1, deviceId: usbLink.deviceID, server: URL(string: server)!,
            token: String(repeating: "a", count: 64), bootstrapId: "foreign", computerId: "other-computer", sessionId: "other-session",
            rootCertificate: cert, serverCertificate: cert)
        let foreignAccepted = try usbLink.acceptUsbBootstrap(JSONEncoder().encode(foreign))
        require(!foreignAccepted, "foreign USB bootstrap was accepted during active recording")
        require(usbLink.connected, "foreign automatic bootstrap interrupted the current recording status=\(usbLink.status)")
        _ = try usbLink.finishRecording()
        print("PASS automatic USB connection cannot move an active recording to another computer")
        _ = try await transport.data(from: URL(string: server + "/test/restart")!)
        try await wait("USB detects a restarted PC without reusing an old session", { !usbLink.connected })
        let refreshed = try usbLink.acceptUsbBootstrap(usbOffer("fixture-session-3"))
        require(refreshed, "USB restart offer was not applied")
        try await wait("fresh USB bootstrap reconnects automatically after PC restart", { usbLink.connected && usbLink.sessionID == "fixture-session-3" && usbLink.latestMap != nil })
        let incorrectPin = Data(repeating: 1, count: 128).base64EncodedString()
        try usbLink.acceptUsbBootstrap(usbOffer("fixture-session-3", leaf: incorrectPin))
        try await wait("USB rejects a mismatched server certificate", { !usbLink.connected && usbLink.status.contains("连接中断") })
        try usbLink.acceptUsbBootstrap(usbOffer("fixture-session-3"))
        try await wait("correct USB pin recovers without deleting original evidence", { usbLink.connected && usbLink.latestMap != nil })
        require(FileManager.default.fileExists(atPath: recording.appendingPathComponent("recording.mp4").path), "original evidence deleted during USB pin recovery")
        print("PASS USB validates the exact delivered certificate rather than trusting arbitrary TLS servers")
        print("Native HTTPS/WebSocket alignment integration passed; synthetic local fixture only")
    }
}

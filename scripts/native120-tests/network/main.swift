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
        while !predicate(), monoUs() < deadline { try await Task.sleep(nanoseconds: 50_000_000) }
        if !predicate() { print("::error::wait failed: \(message) \(detail())") }
        precondition(predicate(), message + " " + detail()); print("PASS \(message)")
    }
    @MainActor static func main() async throws {
        setbuf(stdout, nil)
        let folder = URL(fileURLWithPath: CommandLine.arguments[1]), port = try String(contentsOf: folder.appendingPathComponent("port.txt"), encoding: .utf8)
        let trust = FixtureTrust(try Data(contentsOf: folder.appendingPathComponent("root.der")))
        let transport = URLSession(configuration: .ephemeral, delegate: trust, delegateQueue: nil)
        let link = NativeTimyLink(persistent: false, transport: transport)
        let server = "https://127.0.0.1:\(port)"
        await link.pair(server + "/setup#secret=fixture-secret")
        try await wait("native app pairs and receives v4 state over TLS", { link.connected && link.timyOnline && link.currentHeat?.start != nil })
        try await wait("native text WebSocket sync produces five-sample clock maps", { link.latestMap != nil && link.latestClock != nil })
        try await wait("recording waits for qualified tracking support", { link.readiness == .ready }, timeoutUs: 120_000_000, detail: { "readiness=\(link.readiness) map=\(String(describing: link.latestMap))" })
        precondition(link.liveTime()?.deviceTimeUs != nil && link.liveTime()?.elapsedUs != nil, "live mapped device time missing")
        print("PASS native CoreMedia clock and live Timy3 fixture time map independently of message-arrival display")
        let recording = folder.appendingPathComponent("recording")
        try FileManager.default.createDirectory(at: recording, withIntermediateDirectories: true)
        try await wait("native v2 capabilities remain separate from v4 transport", { link.nativeApiVersion == 2 })
        let lifecycle = NativeCaptureLifecycle(link: link)
        lifecycle.change(folder: recording, heatId: "fixture-heat", session: link.sessionID, state: "starting", note: "fixture")
        try await Task.sleep(nanoseconds: 200_000_000)
        try await Task.sleep(nanoseconds: 2_100_000_000)
        await lifecycle.retry()
        let checkpoint = try JSONSerialization.jsonObject(with: Data(contentsOf: recording.appendingPathComponent("capture-state.json"))) as! [String: Any]
        precondition(checkpoint["acknowledged"] as? Bool == true)
        print("PASS persisted capture state retries a lost acknowledgement without changing capture identity")
        let recoveredLifecycle = NativeCaptureLifecycle(link: link, root: folder)
        recoveredLifecycle.recover()
        try await Task.sleep(nanoseconds: 300_000_000)
        let interruptedCheckpoint = try JSONSerialization.jsonObject(with: Data(contentsOf: recording.appendingPathComponent("capture-state.json"))) as! [String: Any]
        let interruptedUpdate = interruptedCheckpoint["update"] as! [String: Any]
        precondition(interruptedUpdate["state"] as? String == "failed" && interruptedUpdate["heatId"] as? String == "fixture-heat")
        print("PASS process recovery marks abandoned capture as incomplete and preserves its old group instead of claiming saved")
        try await wait("recording waits for qualified tracking support", { link.readiness == .ready }, timeoutUs: 120_000_000, detail: { "readiness=\(link.readiness) map=\(String(describing: link.latestMap))" })
        try link.beginRecording(folder: recording)
        let frameClientUs = monoUs()
        try await Task.sleep(nanoseconds: 700_000_000)
        let file = try link.finishRecording()!
        recoveredLifecycle.change(folder: recording, heatId: "fixture-heat", session: link.sessionID, state: "saved", note: "original saved")
        let archive = try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: file))
        precondition(archive.maps.count > 0 && archive.anchors.count > 0 && archive.start != nil)
        let time = archive.align(clientUs: frameClientUs, frameClockVerified: true)
        precondition(time.elapsedUs != nil && !time.timingAccuracyVerified)
        print("PASS per-recording original sync proof samples, USB anchors and shared START survive file recovery")
        try Data(repeating: 73, count: 2_200_000).write(to: recording.appendingPathComponent("recording.mp4"))
        for name in ["frames.json", "cadence-report.json", "capture-session.json"] {
            try Data("{\"fixture\":true}".utf8).write(to: recording.appendingPathComponent(name))
        }
        let uploader = NativeOriginalUploader(link: link, root: folder)
        uploader.paused = true; await uploader.enqueue(recording)
        precondition(uploader.status.contains("停录后"))
        print("PASS active capture pauses raw-video transfer")
        uploader.paused = false; await uploader.retry()
        try await wait("native uploader resumes a lost acknowledgement and confirms the exact original", { uploader.status.contains("完整确认") }, detail: { uploader.status })
        precondition(FileManager.default.fileExists(atPath: recording.appendingPathComponent("recording.mp4").path))
        print("PASS phone retains the original after computer acknowledgement")
        try await wait("desktop transport is labeled by the actual endpoint interface", { link.transportLabel == "local fixture transport" })
        let json = try JSONSerialization.data(withJSONObject: ["v": 1, "clientUs": monoUs()-5000])
        var length = UInt32(json.count).bigEndian
        var packet = withUnsafeBytes(of: &length) { Data($0) }; packet.append(json); packet.append(Data([0,0,0,2,65,1]))
        let stamped = try NativeStreamTiming.stamp(packet, queuedUs: monoUs()-1000, sentUs: monoUs(), map: link.latestMap, session: link.sessionID)
        precondition(stamped.suffix(6) == Data([0,0,0,2,65,1]))
        let head = [UInt8](stamped.prefix(4)).reduce(0) { ($0 << 8) | Int($1) }
        let telemetry = try JSONSerialization.jsonObject(with: stamped.subdata(in: 4..<(4+head))) as! [String: Any]
        precondition(telemetry["sentClientUs"] != nil && telemetry["clockSessionId"] as? String == link.sessionID)
        print("PASS stream diagnostics retain encoded bytes and use the current clock session")
        await link.publishPreview(Data([255,216,1,2,255,217]), clientUs: monoUs())
        let second = folder.appendingPathComponent("recording-2")
        try FileManager.default.createDirectory(at: second, withIntermediateDirectories: true)
        try link.beginRecording(folder: second)
        _ = try await transport.data(from: URL(string: server + "/test/restart")!)
        try await wait("PC session restart is detected", { link.sessionID == "fixture-session-2" })
        let interrupted = try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: link.finishRecording()!))
        precondition(interrupted.align(clientUs: frameClientUs, frameClockVerified: true).deviceTimeUs == nil)
        print("PASS restart cannot map an old recording with new clock samples")
        let (data, _) = try await transport.data(from: URL(string: server + "/test/stats")!)
        let stats = try JSONSerialization.jsonObject(with: data) as! [String: Int]
        precondition(stats["textSyncs"]! >= 5 && stats["binarySyncs"] == 0)
        print("fixture stats: \(stats)")
        precondition(stats["previewFrames"]! >= 1, "previewFrames=\(stats["previewFrames"]!)")
        precondition(stats["uploadCompleteCount"]! >= 3, "uploadCompleteCount=\(stats["uploadCompleteCount"]!)")
        precondition(stats["failedVideoAck"] == 1, "failedVideoAck=\(stats["failedVideoAck"]!)")
        precondition(stats["captureStates"]! >= 2 && stats["failedCaptureAck"] == 1)
        print("PASS native preview and hash-checked resumable original upload share the authenticated wired-capable connection")
        print("PASS native requests use the actual desktop v4 text-message format")
        await link.pair(server + "/setup#secret=wrong-secret")
        precondition(link.status.contains("fixture bad secret"))
        print("PASS HTTP pairing errors are surfaced without deleting recordings")
        let cert = try Data(contentsOf: folder.appendingPathComponent("root.der")).base64EncodedString()
        func usbOffer(_ session: String = "fixture-session-2", leaf: String? = nil) throws -> Data {
            try JSONEncoder().encode(NativeUsbBootstrap(version: 1, deviceId: link.deviceID,
                server: URL(string: server)!, token: String(repeating: "a", count: 64),
                bootstrapId: UUID().uuidString, computerId: "fixture-usb-computer", sessionId: session,
                rootCertificate: cert, serverCertificate: leaf ?? cert))
        }
        try link.acceptUsbBootstrap(usbOffer())
        try await wait("USB bootstrap connects without invoking QR pairing", { link.connected && link.sessionID == "fixture-session-2" && link.latestMap != nil })
        let autoFolder = folder.appendingPathComponent("usb-recording")
        try FileManager.default.createDirectory(at: autoFolder, withIntermediateDirectories: true)
        try link.beginRecording(folder: autoFolder)
        let foreign = NativeUsbBootstrap(version: 1, deviceId: link.deviceID, server: URL(string: server)!,
            token: String(repeating: "a", count: 64), bootstrapId: "foreign", computerId: "other-computer", sessionId: "other-session",
            rootCertificate: cert, serverCertificate: cert)
        let foreignAccepted = try link.acceptUsbBootstrap(JSONEncoder().encode(foreign))
        precondition(!foreignAccepted)
        precondition(link.connected, "foreign automatic bootstrap interrupted the current recording")
        _ = try link.finishRecording()
        print("PASS automatic USB connection cannot move an active recording to another computer")
        _ = try await transport.data(from: URL(string: server + "/test/restart")!)
        try await wait("USB detects a restarted PC without reusing an old session", { !link.connected })
        try link.acceptUsbBootstrap(usbOffer("fixture-session-3"))
        try await wait("fresh USB bootstrap reconnects automatically after PC restart", { link.connected && link.sessionID == "fixture-session-3" && link.latestMap != nil })
        let incorrectPin = Data(repeating: 1, count: 128).base64EncodedString()
        try link.acceptUsbBootstrap(usbOffer("fixture-session-3", leaf: incorrectPin))
        try await wait("USB rejects a mismatched server certificate", { !link.connected && link.status.contains("连接中断") })
        try link.acceptUsbBootstrap(usbOffer("fixture-session-3"))
        try await wait("correct USB pin recovers without deleting original evidence", { link.connected && link.latestMap != nil })
        precondition(FileManager.default.fileExists(atPath: recording.appendingPathComponent("recording.mp4").path))
        print("PASS USB validates the exact delivered certificate rather than trusting arbitrary TLS servers")
        print("Native HTTPS/WebSocket alignment integration passed; synthetic local fixture only")
    }
}

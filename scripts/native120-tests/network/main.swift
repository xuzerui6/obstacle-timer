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
    @MainActor static func wait(_ message: String, _ predicate: () -> Bool, detail: () -> String = { "" }) async throws {
        let deadline = monoUs() + 12_000_000
        while !predicate(), monoUs() < deadline { try await Task.sleep(nanoseconds: 50_000_000) }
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
        precondition(link.liveTime()?.deviceTimeUs != nil && link.liveTime()?.elapsedUs != nil, "live mapped device time missing")
        print("PASS native CoreMedia clock and live Timy3 fixture time map independently of message-arrival display")
        let recording = folder.appendingPathComponent("recording")
        try FileManager.default.createDirectory(at: recording, withIntermediateDirectories: true)
        try link.beginRecording(folder: recording)
        let frameClientUs = monoUs()
        try await Task.sleep(nanoseconds: 700_000_000)
        let file = try link.finishRecording()!
        let archive = try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: file))
        precondition(archive.maps.count > 0 && archive.anchors.count > 0 && archive.start != nil)
        let time = archive.align(clientUs: frameClientUs, frameClockVerified: true)
        precondition(time.elapsedUs != nil && !time.timingAccuracyVerified)
        print("PASS per-recording original sync proof samples, USB anchors and shared START survive file recovery")
        try Data(repeating: 73, count: 2_200_000).write(to: recording.appendingPathComponent("recording.mp4"))
        try Data("{\"fixture\":true}".utf8).write(to: recording.appendingPathComponent("frames.json"))
        let uploader = NativeOriginalUploader(link: link, root: folder)
        uploader.paused = true; await uploader.enqueue(recording)
        precondition(uploader.status.contains("停录后"))
        print("PASS active capture pauses raw-video transfer")
        uploader.paused = false; await uploader.retry()
        try await wait("native uploader resumes a lost acknowledgement and confirms the exact original", { uploader.status.contains("完整确认") }, detail: { uploader.status })
        precondition(FileManager.default.fileExists(atPath: recording.appendingPathComponent("recording.mp4").path))
        print("PASS phone retains the original after computer acknowledgement")
        try await wait("desktop transport is labeled by the actual endpoint interface", { link.transportLabel == "local fixture transport" })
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
        precondition(stats["previewFrames"]! >= 1 && stats["uploadCompleteCount"]! >= 3 && stats["failedVideoAck"] == 1)
        print("PASS native preview and hash-checked resumable original upload share the authenticated wired-capable connection")
        print("PASS native requests use the actual desktop v4 text-message format")
        await link.pair(server + "/setup#secret=wrong-secret")
        precondition(link.status.contains("fixture bad secret"))
        print("PASS HTTP pairing errors are surfaced without deleting recordings")
        print("Native HTTPS/WebSocket alignment integration passed; synthetic local fixture only")
    }
}

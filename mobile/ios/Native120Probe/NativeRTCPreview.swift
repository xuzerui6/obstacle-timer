import AVFoundation
import WebRTC
import CoreImage

// Preview only. A busy renderer drops preview work rather than stalling the
// original writer. The viewfinder and timed capture share the same source.
final class CablePreviewFrames {
    private let work = DispatchQueue(label: "finish.preview.usb", qos: .utility)
    private let slot = DispatchSemaphore(value: 1)
    private let context = CIContext(options: [.cacheIntermediates: false])
    private var encoder: NativeVideoEncoder?
    private var last: Int64 = 0
    private var sequence = 0
    private var stream = UUID().uuidString
    private var portrait: Bool?
    private let output: (Data, Bool) -> Void
    init(_ output: @escaping (Data, Bool) -> Void) { self.output = output }
    func offer(_ pixel: CVPixelBuffer, degrees: Int, us: Int64, line: Double) {
        guard slot.wait(timeout: .now()) == .success else { return }
        work.async { [self] in
            defer { slot.signal() }
            guard us - last >= 60_000 else { return }
            last = us
            let w = CVPixelBufferGetWidth(pixel), h = CVPixelBufferGetHeight(pixel)
            let tall = h > w
            let scale = min(1.0, 768.0 / Double(max(w,h)))
            let width = Int(Double(w) * scale) / 2 * 2, height = Int(Double(h) * scale) / 2 * 2
            if portrait != tall || encoder == nil {
                encoder = try? NativeVideoEncoder(width: width, height: height, fps: 15)
                portrait = tall; stream = UUID().uuidString; sequence = 0
            }
            guard let encoder else { return }
            var buffer: CVPixelBuffer?
            let attrs = [kCVPixelBufferIOSurfacePropertiesKey as String: [String: Any]()]
            guard CVPixelBufferCreate(nil, width, height, kCVPixelFormatType_32BGRA, attrs as CFDictionary, &buffer) == kCVReturnSuccess,
                  let buffer else { return }
            context.render(CIImage(cvPixelBuffer: pixel).transformed(by: CGAffineTransform(
                scaleX: CGFloat(width) / CGFloat(w), y: CGFloat(height) / CGFloat(h))), to: buffer)
            sequence += 1
            let result = encoder.encode(buffer, pts: CMTime(value: us, timescale: 1_000_000)) { [stream, sequence, output] code, _, sample in
                guard code == noErr, let sample,
                      let packet = try? NativeVideoEncoder.packet(sample, streamID: stream, sequence: sequence,
                          clientUs: us, fps: 15, encoderMode: "usb-preview", frameClockVerified: false,
                          rotationDegrees: degrees, finishLine: line) else { return }
                output(packet.0, packet.1)
            }
            if result != noErr { self.encoder = nil }
        }
    }
}


// WebRTC uses the viewfinder or the existing recording output, never a second camera.
private final class PreviewFrames {
    let source: RTCVideoSource
    private let capturer: RTCVideoCapturer
    private let work = DispatchQueue(label: "finish.preview.frames", qos: .utility)
    private let slot = DispatchSemaphore(value: 1)
    private var portrait: Bool?

    init(_ source: RTCVideoSource) {
        self.source = source
        capturer = RTCVideoCapturer(delegate: source)
    }

    func offer(_ pixel: CVPixelBuffer, degrees: Int, us: Int64) {
        guard slot.wait(timeout: .now()) == .success else { return }
        work.async { [self] in
            defer { slot.signal() }
            let tall = CVPixelBufferGetHeight(pixel) > CVPixelBufferGetWidth(pixel)
            if portrait != tall {
                source.adaptOutputFormat(toWidth: tall ? 720 : 1280, height: tall ? 1280 : 720, fps: 30)
                portrait = tall
            }
            guard let rotation = RTCVideoRotation(rawValue: degrees) else { return }
            let frame = RTCVideoFrame(buffer: RTCCVPixelBuffer(pixelBuffer: pixel), rotation: rotation, timeStampNs: us * 1000)
            source.capturer(capturer, didCapture: frame)
        }
    }
}

@MainActor final class NativeRTCPreview: NSObject, RTCPeerConnectionDelegate {
    private static let factory: RTCPeerConnectionFactory = {
        RTCInitializeSSL()
        return RTCPeerConnectionFactory(encoderFactory: RTCDefaultVideoEncoderFactory(),
                                        decoderFactory: RTCDefaultVideoDecoderFactory())
    }()
    private let capture: CaptureEngine
    private let send: ([String: Any]) -> Void
    private var peer: RTCPeerConnection?
    private var viewer = ""
    private var generation = ""
    private var pending: [RTCIceCandidate] = []
    private var answered = false
    var finishLine = 0.5 { didSet { if answered { sendLine() } } }

    init(capture: CaptureEngine, send: @escaping ([String: Any]) -> Void) {
        self.capture = capture
        self.send = send
        super.init()
    }

    func close() {
        capture.setPreviewSink(nil)
        let old = peer
        peer = nil
        viewer = ""
        generation = ""
        pending.removeAll()
        answered = false
        old?.delegate = nil
        old?.close()
    }

    private func signal(_ kind: String, _ body: [String: Any]) {
        guard !viewer.isEmpty else { return }
        var message = body
        message["kind"] = kind
        message["generation"] = generation
        message["viewerId"] = viewer
        send(message)
    }

    private func sendLine() { signal("capture", ["finishLine":finishLine, "target":30, "transport":"webrtc"]) }

    private func failed() {
        signal("status", ["closed":true, "status":"预览连接中断，正在重试"])
        close()
    }

    func receive(_ message: [String: Any]) {
        guard let id = message["viewerId"] as? String, !id.isEmpty, let kind = message["kind"] as? String else { return }
        if kind == "watch" { start(id); return }
        guard viewer == id, let pc = peer else { return }
        if kind == "stop" { close(); return }
        guard message["generation"] as? String == generation else { return }
        if kind == "answer", let description = message["description"] as? [String: Any],
           description["type"] as? String == "answer", let sdp = description["sdp"] as? String {
            pc.setRemoteDescription(RTCSessionDescription(type: .answer, sdp: sdp)) { [weak self] error in
                Task { @MainActor in
                    guard let self, self.peer === pc else { return }
                    guard error == nil else { self.failed(); return }
                    self.answered = true
                    for candidate in self.pending { pc.add(candidate) { _ in } }
                    self.pending.removeAll()
                    self.sendLine()
                }
            }
        } else if kind == "candidate", let item = message["candidate"] as? [String: Any],
                  let sdp = item["candidate"] as? String, !sdp.isEmpty {
            let candidate = RTCIceCandidate(sdp: sdp, sdpMLineIndex: (item["sdpMLineIndex"] as? NSNumber)?.int32Value ?? 0, sdpMid: item["sdpMid"] as? String)
            if answered { pc.add(candidate) { _ in } }
            else if pending.count < 64 { pending.append(candidate) }
        }
    }

    private func start(_ id: String) {
        close()
        viewer = id
        generation = UUID().uuidString
        let config = RTCConfiguration()
        config.sdpSemantics = .unifiedPlan
        config.iceServers = []
        let constraints = RTCMediaConstraints(mandatoryConstraints: nil, optionalConstraints: nil)
        guard let pc = Self.factory.peerConnection(with: config, constraints: constraints, delegate: self) else { failed(); return }
        peer = pc
        let frames = PreviewFrames(Self.factory.videoSource())
        let track = Self.factory.videoTrack(with: frames.source, trackId: "finish-preview")
        guard pc.add(track, streamIds: ["finish"]) != nil else { failed(); return }
        capture.setPreviewSink { pixel, degrees, us in frames.offer(pixel, degrees: degrees, us: us) }
        pc.offer(for: constraints) { [weak self] offer, _ in
            Task { @MainActor in
                guard let self, self.peer === pc else { return }
                guard let offer else { self.failed(); return }
                pc.setLocalDescription(offer) { [weak self] error in
                    Task { @MainActor in
                        guard let self, self.peer === pc else { return }
                        guard error == nil else { self.failed(); return }
                        self.signal("offer", ["description":["type":"offer","sdp":offer.sdp]])
                    }
                }
            }
        }
    }

    nonisolated func peerConnection(_ pc: RTCPeerConnection, didGenerate candidate: RTCIceCandidate) {
        Task { @MainActor [weak self] in
            guard let self, self.peer === pc else { return }
            self.signal("candidate", ["candidate":["candidate":candidate.sdp, "sdpMid":candidate.sdpMid ?? "0",
                                                   "sdpMLineIndex":candidate.sdpMLineIndex] as [String:Any]])
        }
    }
    nonisolated func peerConnection(_ pc: RTCPeerConnection, didChange state: RTCIceConnectionState) {
        if state == .failed {
            Task { @MainActor [weak self] in
                guard let self, self.peer === pc else { return }
                self.failed()
            }
        }
    }
    nonisolated func peerConnection(_ pc: RTCPeerConnection, didChange state: RTCSignalingState) {}
    nonisolated func peerConnection(_ pc: RTCPeerConnection, didChange state: RTCIceGatheringState) {}
    nonisolated func peerConnection(_ pc: RTCPeerConnection, didAdd stream: RTCMediaStream) {}
    nonisolated func peerConnection(_ pc: RTCPeerConnection, didRemove stream: RTCMediaStream) {}
    nonisolated func peerConnectionShouldNegotiate(_ pc: RTCPeerConnection) {}
    nonisolated func peerConnection(_ pc: RTCPeerConnection, didRemove candidates: [RTCIceCandidate]) {}
    nonisolated func peerConnection(_ pc: RTCPeerConnection, didOpen dataChannel: RTCDataChannel) {}
}

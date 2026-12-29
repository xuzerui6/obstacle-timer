import Foundation
import AVFoundation
import VideoToolbox
precondition(NativeVideoEncoder.displayRotation(capture: 1, display: 1) == 0)
precondition(NativeVideoEncoder.displayRotation(capture: 1, display: 3) == 270)
precondition(NativeVideoEncoder.displayRotation(capture: 1, display: 4) == 90)
precondition(NativeVideoEncoder.displayRotation(capture: 1, display: 2) == 180)
precondition(NativeVideoEncoder.displayRotation(capture: 3, display: 4) == 180)
precondition(NativeVideoEncoder.displayRotation(capture: 4, display: 3) == 180)
print("PASS portrait, both landscape directions and upside-down map relative to frozen encoded pixels without changing PTS")

func failure(_ text: String) -> NSError { NSError(domain: "HfrFixture", code: 1, userInfo: [NSLocalizedDescriptionKey:text]) }
func verifyEncoding(_ directory: URL, fps: Int) throws {
try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
let url = directory.appendingPathComponent("encoded.mp4")
let writer = try AVAssetWriter(url: url, fileType: .mp4)
let encoder = try NativeVideoEncoder(width: 320, height: 180, fps: fps)
let lock = NSLock(), done = DispatchSemaphore(value: 0)
var input: AVAssetWriterInput?, packets = Data(), count = 0, keyFrames = 0, errors: [String] = []
// Match the phone's bounded pipeline. Some encoders buffer the first
// frame until subsequent input arrives, even without frame reordering.
let capacity = 24
for index in 0..<600 {
    if index >= capacity {
        precondition(done.wait(timeout: .now()+10) == .success, "encoder callback timeout")
    }
    var image: CVPixelBuffer?
    precondition(CVPixelBufferCreate(nil, 320, 180, kCVPixelFormatType_32BGRA, [kCVPixelBufferIOSurfacePropertiesKey: [:]] as CFDictionary, &image) == kCVReturnSuccess)
    CVPixelBufferLockBaseAddress(image!, [])
    memset(CVPixelBufferGetBaseAddress(image!), Int32(index % 255), CVPixelBufferGetBytesPerRow(image!)*180)
    CVPixelBufferUnlockBaseAddress(image!, [])
    let pts = CMTime(value: Int64(1200 + index), timescale: CMTimeScale(fps))
    let code = encoder.encode(image!, pts: pts) { status, flags, sample in
        lock.lock(); defer { lock.unlock(); done.signal() }
        do {
            guard status == noErr, !flags.contains(.frameDropped), let sample else { throw failure("encoder dropped fixture frame") }
            if input == nil {
                input = AVAssetWriterInput(mediaType: .video, outputSettings: nil, sourceFormatHint: CMSampleBufferGetFormatDescription(sample))
                input!.mediaTimeScale = 1_000_000; writer.add(input!)
                guard writer.startWriting() else { throw writer.error! }; writer.startSession(atSourceTime: pts)
            }
            guard input!.isReadyForMoreMediaData, input!.append(sample) else { throw failure("fixture passthrough append failed") }
            let (packet, key) = try NativeVideoEncoder.packet(sample, streamID: "encoder-fixture", sequence: index+1, clientUs: 1_000_000+Int64(index)*1_000_000/Int64(fps), fps: fps, finishLine: 0.35)
            let headerLength = [UInt8](packet.prefix(4)).reduce(0) { ($0 << 8) | Int($1) }
            let header = try JSONSerialization.jsonObject(with: packet.subdata(in: 4..<(4+headerLength))) as! [String: Any]
            precondition((header["fps"] as? NSNumber)?.intValue == fps)
            precondition((header["finishLine"] as? NSNumber)?.doubleValue == 0.35)
            var length = UInt32(packet.count).bigEndian
            packets.append(withUnsafeBytes(of: &length) { Data($0) }); packets.append(packet); count += 1; if key { keyFrames += 1 }
        } catch { errors.append(error.localizedDescription) }
    }
    precondition(code == noErr, "encode submit failed")
}
encoder.finish()
for _ in 0..<capacity {
    precondition(done.wait(timeout: .now()+10) == .success, "missing callback after encoder drain")
}
precondition(errors.isEmpty, errors.joined(separator: ";")); precondition(count == 600); precondition(keyFrames >= 5, "low latency encoder must preserve periodic reconnect key frames")
input!.markAsFinished(); let finalized = DispatchSemaphore(value: 0)
writer.finishWriting { finalized.signal() }
precondition(finalized.wait(timeout: .now()+10) == .success && writer.status == .completed)
let pts = try MediaFrameIndex.read(url)
precondition(pts.count == 600)
for (index, value) in pts.enumerated() { precondition(abs(value-Int64((Double(index)/Double(fps)*1_000_000).rounded()))<=2, "passthrough changed camera PTS") }
try packets.write(to: directory.appendingPathComponent("packets.bin"))
print("Encoder low-latency requested/accepted: \(encoder.lowLatency); frame delay limit: \(encoder.frameDelayLimited); key frames: \(keyFrames)")
print("PASS \(fps) fps · 600 actual VideoToolbox access units, decoder configuration and MP4 passthrough timestamps; no physical FPS or timing accuracy claim")

}
let outputFolder = URL(fileURLWithPath: CommandLine.arguments[1])
try verifyEncoding(outputFolder, fps: 120)
try verifyEncoding(outputFolder.deletingLastPathComponent().appendingPathComponent("hfr-100"), fps: 100)

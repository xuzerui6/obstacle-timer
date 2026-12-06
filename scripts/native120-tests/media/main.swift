import AVFoundation
import Foundation

func check(_ value: Bool, _ message: String) { precondition(value, message); print("PASS \(message)") }

// Demonstrate the old stop-processing conversion exits on the very input that
// now returns nil. Run in a subprocess so a regression cannot kill the suite.
if CommandLine.arguments.contains("--old-invalid-conversion") {
    let value = CMTimeGetSeconds(CMTime.invalid) * 1_000_000
    print(Int64(value.rounded()))
    exit(0)
}
let old = Process()
old.executableURL = URL(fileURLWithPath: CommandLine.arguments[0])
old.arguments = ["--old-invalid-conversion"]
old.standardError = FileHandle.nullDevice; old.standardOutput = FileHandle.nullDevice
try old.run(); old.waitUntilExit()
check(old.terminationStatus != 0, "old invalid timestamp conversion reproduces the stop trap")
for invalid in [CMTime.invalid, .indefinite, .positiveInfinity, .negativeInfinity,
                CMTime(value: 1, timescale: 0), CMTime(value: Int64.max, timescale: 1)] {
    check(MediaFrameIndex.microseconds(invalid) == nil, "invalid or overflowing media time is rejected without a trap")
}
check(MediaFrameIndex.microseconds(.zero) == 0, "zero PTS is a valid first frame")
check(MediaFrameIndex.microseconds(CMTime(value: 1, timescale: 120)) == 8333, "120fps rational timestamp rounds to actual microseconds")
check(MediaFrameIndex.microseconds(CMTime(value: 2, timescale: 120)) == 16667, "rounding does not accumulate frame-count drift")
check(MediaFrameIndex.microseconds(CMTime(value: -1, timescale: 120)) == -8333, "negative numeric timestamps remain numeric")

func buffer(count: Int, time: CMTime) throws -> CMSampleBuffer {
    var sample: CMSampleBuffer?
    var timing = CMSampleTimingInfo(duration: CMTime(value: 1, timescale: 120), presentationTimeStamp: time, decodeTimeStamp: .invalid)
    let status = CMSampleBufferCreate(allocator: kCFAllocatorDefault, dataBuffer: nil, dataReady: true,
        makeDataReadyCallback: nil, refcon: nil, formatDescription: nil, sampleCount: count,
        sampleTimingEntryCount: count == 0 ? 0 : 1, sampleTimingArray: &timing, sampleSizeEntryCount: 0,
        sampleSizeArray: nil, sampleBufferOut: &sample)
    guard status == noErr, let sample else { throw NSError(domain: "fixture", code: Int(status)) }
    return sample
}
check(try MediaFrameIndex.timestamps(buffer(count: 0, time: .invalid)).isEmpty, "zero-sample end marker is skipped, not counted or converted")
do {
    _ = try MediaFrameIndex.timestamps(buffer(count: 1, time: .invalid))
    fatalError("invalid frame was silently accepted")
} catch { print("PASS invalid real sample produces a recoverable error") }
check(try MediaFrameIndex.timestamps(buffer(count: 1, time: CMTime(value: 1, timescale: 120))) == [8333], "real sample timing is retained")
check(try MediaFrameIndex.timestamps(buffer(count: 2, time: .zero)) == [0, 8333], "batched buffers preserve each sample's actual timing")

// Exercise actual AVAssetWriter -> compressed AVAssetReader, including its end
// marker, rather than only synthetic arrays of nominal frame intervals.
let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
defer { try? FileManager.default.removeItem(at: folder) }
let file = folder.appendingPathComponent("120fps.mp4")
let writer = try AVAssetWriter(url: file, fileType: .mp4)
let input = AVAssetWriterInput(mediaType: .video, outputSettings: [AVVideoCodecKey: AVVideoCodecType.h264,
    AVVideoWidthKey: 64, AVVideoHeightKey: 64,
    AVVideoCompressionPropertiesKey: [AVVideoAllowFrameReorderingKey: false]])
let adapter = AVAssetWriterInputPixelBufferAdaptor(assetWriterInput: input,
    sourcePixelBufferAttributes: [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32ARGB,
                                 kCVPixelBufferWidthKey as String: 64, kCVPixelBufferHeightKey as String: 64])
input.mediaTimeScale = 1_000_000
writer.add(input)
check(writer.startWriting(), "fixture writer starts")
writer.startSession(atSourceTime: .zero)
var pixel: CVPixelBuffer?
check(CVPixelBufferCreate(kCFAllocatorDefault, 64, 64, kCVPixelFormatType_32ARGB, nil, &pixel) == kCVReturnSuccess, "fixture pixel buffer created")
for i in 0..<1201 {
    let deadline = Date().addingTimeInterval(10)
    while !input.isReadyForMoreMediaData && writer.status == .writing && Date() < deadline { Thread.sleep(forTimeInterval: 0.001) }
    precondition(input.isReadyForMoreMediaData, "encoder timed out")
    guard adapter.append(pixel!, withPresentationTime: CMTime(value: Int64(i) * 8_336_667, timescale: 1_000_000_000)) else {
        throw writer.error ?? NSError(domain: "fixture-append", code: 1)
    }
}
input.markAsFinished()
let done = DispatchSemaphore(value: 0)
writer.finishWriting { done.signal() }
check(done.wait(timeout: .now() + 30) == .success && writer.status == .completed, "fixture original is sealed")
let pts = try MediaFrameIndex.read(file)
check(pts.count == 1201, "compressed reader indexes only actual frames")
check(pts.enumerated().allSatisfy { abs($0.element - MediaFrameIndex.microseconds(CMTime(value: Int64($0.offset) * 8_336_667, timescale: 1_000_000_000))!) <= 1 },
      "microsecond MP4 time scale preserves fractional camera cadence instead of default 600-tick quantization")
check(FrameRateReport(pts: pts, dropped: 0).meets120CaptureCheck, "real encoded fixture survives stop indexing without invented timestamps")
print("Native stop-processing regression passed; generated fixture is not a device accuracy measurement")

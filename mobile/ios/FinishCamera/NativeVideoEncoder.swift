import AVFoundation
import VideoToolbox

// One real-time encoder feeds both the MP4 writer and the live receiver.
final class NativeVideoEncoder {
    private var session: VTCompressionSession?
    private let fps: Int
    init(width: Int, height: Int, fps: Int) throws {
        self.fps = fps
        let code = VTCompressionSessionCreate(allocator: nil, width: Int32(width), height: Int32(height), codecType: kCMVideoCodecType_H264,
            encoderSpecification: nil, imageBufferAttributes: nil, compressedDataAllocator: nil, outputCallback: nil, refcon: nil, compressionSessionOut: &session)
        guard code == noErr, let session else { throw failure("120fps编码器创建失败：\(code)") }
        let properties: [String: Any] = [kVTCompressionPropertyKey_RealTime as String: true,
            kVTCompressionPropertyKey_AllowFrameReordering as String: false,
            kVTCompressionPropertyKey_ExpectedFrameRate as String: fps,
            kVTCompressionPropertyKey_AverageBitRate as String: max(6_000_000, min(80_000_000, width * height * fps / 8)),
            kVTCompressionPropertyKey_MaxKeyFrameInterval as String: fps,
            kVTCompressionPropertyKey_ProfileLevel as String: kVTProfileLevel_H264_High_AutoLevel]
        guard VTSessionSetProperties(session, propertyDictionary: properties as CFDictionary) == noErr,
              VTCompressionSessionPrepareToEncodeFrames(session) == noErr else { throw failure("120fps编码参数不受支持") }
    }
    func encode(_ image: CVPixelBuffer, pts: CMTime, output: @escaping (OSStatus, VTEncodeInfoFlags, CMSampleBuffer?) -> Void) -> OSStatus {
        guard let session else { return -1 }
        return VTCompressionSessionEncodeFrame(session, imageBuffer: image, presentationTimeStamp: pts,
            duration: CMTime(value: 1, timescale: CMTimeScale(fps)), frameProperties: nil, infoFlagsOut: nil, outputHandler: output)
    }
    func finish() { if let session { VTCompressionSessionCompleteFrames(session, untilPresentationTimeStamp: .invalid); VTCompressionSessionInvalidate(session) }; session = nil }
    deinit { if let session { VTCompressionSessionInvalidate(session) } }
    // Version 1 wire format: UInt32 big-endian JSON header length, JSON, AVCC
    // access unit. A complete decoder configuration accompanies every key frame.
    static func packet(_ sample: CMSampleBuffer, streamID: String, sequence: Int, clientUs: Int64, fps: Int) throws -> (Data, Bool) {
        guard let format = CMSampleBufferGetFormatDescription(sample), let block = CMSampleBufferGetDataBuffer(sample),
              let pts = MediaFrameIndex.microseconds(CMSampleBufferGetPresentationTimeStamp(sample)) else { throw failure("编码帧无效") }
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sample, createIfNecessary: false) as? [[String: Any]]
        let key = attachments?.first?[kCMSampleAttachmentKey_NotSync as String] as? Bool != true
        let dimensions = CMVideoFormatDescriptionGetDimensions(format)
        var header: [String: Any] = ["v": 1, "streamId": streamID, "sequence": sequence, "ptsUs": pts, "clientUs": clientUs, "key": key,
            "width": dimensions.width, "height": dimensions.height, "fps": fps]
        if key {
            guard let rawExtensions = CMFormatDescriptionGetExtensions(format) else { throw failure("缺少视频格式扩展") }
            let extensions = rawExtensions as NSDictionary
            guard let atoms = extensions[kCMFormatDescriptionExtension_SampleDescriptionExtensionAtoms] as? NSDictionary,
                  let avcc = atoms["avcC"] as? Data, avcc.count >= 7 else { throw failure("缺少H264配置") }
            header["codec"] = String(format: "avc1.%02X%02X%02X", avcc[1], avcc[2], avcc[3]); header["description"] = avcc.base64EncodedString()
        }
        let json = try JSONSerialization.data(withJSONObject: header)
        var length = UInt32(json.count).bigEndian
        var packet = withUnsafeBytes(of: &length) { Data($0) }; packet.append(json)
        let count = CMBlockBufferGetDataLength(block)
        var bytes = Data(count: count)
        let code = bytes.withUnsafeMutableBytes { CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: count, destination: $0.baseAddress!) }
        guard code == noErr else { throw failure("无法读取编码帧") }
        packet.append(bytes); return (packet, key)
    }
}

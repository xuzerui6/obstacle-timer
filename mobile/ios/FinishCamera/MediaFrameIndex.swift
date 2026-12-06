import AVFoundation

// CMTimeGetSeconds(.invalid/.indefinite) returns NaN. Converting that Double
// to Int64 traps outside Swift's do/catch. Keep conversion in rational time.
enum MediaFrameIndex {
    static func microseconds(_ time: CMTime) -> Int64? {
        guard time.isValid, time.isNumeric, time.timescale > 0, time.epoch == 0 else { return nil }
        let scaled = CMTimeConvertScale(time, timescale: 1_000_000, method: .roundHalfAwayFromZero)
        guard scaled.isValid, scaled.isNumeric, scaled.timescale == 1_000_000 else { return nil }
        return scaled.value
    }

    static func timestamps(_ buffer: CMSampleBuffer) throws -> [Int64] {
        // AVAssetReader may return a zero-sample end/duration marker without a
        // presentation timestamp. It is not a video frame.
        let count = CMSampleBufferGetNumSamples(buffer)
        guard count > 0 else { return [] }
        var result: [Int64] = []
        for index in 0..<count {
            var timing = CMSampleTimingInfo()
            guard CMSampleBufferGetSampleTimingInfo(buffer, at: index, timingInfoOut: &timing) == noErr,
                  let pts = microseconds(timing.presentationTimeStamp) else {
                throw error("原片含无效帧时间戳；未估算或补造时间")
            }
            result.append(pts)
        }
        return result
    }

    static func read(_ video: URL) throws -> [Int64] {
        let asset = AVURLAsset(url: video)
        guard let track = asset.tracks(withMediaType: .video).first else { throw error("录像缺少视频轨道") }
        let reader = try AVAssetReader(asset: asset)
        let output = AVAssetReaderTrackOutput(track: track, outputSettings: nil)
        output.alwaysCopiesSampleData = false
        guard reader.canAdd(output) else { throw error("无法读取视频轨道") }
        reader.add(output)
        guard reader.startReading() else { throw reader.error ?? error("无法建立帧索引") }
        var result: [Int64] = []
        do {
            while let buffer = output.copyNextSampleBuffer() { result.append(contentsOf: try timestamps(buffer)) }
            guard reader.status == .completed, !result.isEmpty else { throw reader.error ?? error("读取视频帧索引失败") }
        } catch {
            reader.cancelReading()
            throw error
        }
        return result
    }

    private static func error(_ message: String) -> NSError {
        NSError(domain: "MediaFrameIndex", code: 1, userInfo: [NSLocalizedDescriptionKey: message])
    }
}

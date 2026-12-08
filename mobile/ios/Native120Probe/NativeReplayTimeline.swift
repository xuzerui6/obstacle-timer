import Foundation

enum NativeReplayTimeline {
    static func frame(zero: NativeReplayZero?, archive: NativeAlignmentArchive?, pts: Int64, clientUs: Int64, verified: Bool) -> NativeAlignedTime {
        if let zero { return zero.frame(pts: pts, clientUs: clientUs, verified: verified, invalidFrom: archive?.invalidFromClientUs) }
        if let archive { return archive.align(clientUs: clientUs, frameClockVerified: verified) }
        return NativeAlignedTime(frameClientUs: clientUs, hostUs: nil, deviceTimeUs: nil, elapsedUs: nil, mapId: nil, deviceClockId: nil,
            reasons: ["原片没有历史同步记录，无法显示该帧电计时间"])
    }
}

struct NativeReplayZero: Codable {
    let requestId: String, framePtsUs: Int64, version: Int
    let deviceUs: Int64?, startDeviceUs: Int64?
    let reason: String
    func frame(pts: Int64, clientUs: Int64, verified: Bool, invalidFrom: Int64?) -> NativeAlignedTime {
        func missing(_ text: String) -> NativeAlignedTime {
            NativeAlignedTime(frameClientUs: clientUs, hostUs: nil, deviceTimeUs: nil, elapsedUs: nil, mapId: requestId, deviceClockId: nil, reasons: [text])
        }
        guard verified, clientUs > 0, invalidFrom.map({ clientUs < $0 }) ?? true else { return missing("原片帧时钟待核验或已中断") }
        guard framePtsUs >= 0, pts >= framePtsUs, let t0 = deviceUs else { return missing("电脑基准待核验或当前画面位于片段0秒之前") }
        let delta = pts - framePtsUs
        guard delta < 86_400_000_000, t0 >= 0, t0 < 86_400_000_000 - delta else { return missing("片段跨午夜，需电脑复核") }
        let device = t0 + delta
        return NativeAlignedTime(frameClientUs: clientUs, hostUs: nil, deviceTimeUs: device,
            elapsedUs: startDeviceUs.flatMap { device >= $0 ? device - $0 : nil }, mapId: requestId, deviceClockId: nil,
            reasons: ["电脑固定基准v\(version)＋原片实际PTS差", "辅助回放／精度未验收，采用成绩由电脑裁判确认"])
    }
}

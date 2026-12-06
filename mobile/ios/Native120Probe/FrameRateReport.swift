import Foundation

struct FrameRateReport: Codable {
    let targetFPS = 120
    let frames: Int
    let dropped: Int?
    let durationUs: Int64
    let averageFPS: Double?
    let p95GapUs: Int64?
    let maximumGapUs: Int64?
    let orderedPTS: Bool
    let enoughFrames: Bool
    let meets120CaptureCheck: Bool
    let timingAccuracyVerified = false

    init(pts: [Int64], dropped: Int?) {
        frames = pts.count; self.dropped = dropped
        let differences = zip(pts.dropFirst(), pts).map { $0.subtractingReportingOverflow($1) }
        let gaps = differences.map(\.partialValue)
        let span = (pts.last ?? 0).subtractingReportingOverflow(pts.first ?? 0)
        orderedPTS = !gaps.isEmpty && !span.overflow && differences.allSatisfy { !$0.overflow && $0.partialValue > 0 }
        durationUs = orderedPTS ? span.partialValue : 0
        averageFPS = durationUs > 0 ? Double(pts.count - 1) * 1_000_000 / Double(durationUs) : nil
        let sorted = gaps.sorted()
        p95GapUs = orderedPTS ? sorted[Int(ceil(Double(sorted.count) * 0.95)) - 1] : nil
        maximumGapUs = orderedPTS ? sorted.last : nil
        enoughFrames = frames >= 1200
        meets120CaptureCheck = enoughFrames && orderedPTS && dropped == 0 &&
            averageFPS.map { abs($0 - 120) <= 2.4 } == true &&
            p95GapUs.map { $0 <= 9500 } == true && maximumGapUs.map { $0 <= 10000 } == true
    }
}

import Foundation
func check(_ value: Bool, _ message: String) { if !value { fatalError(message) }; print("PASS \(message)") }
let pts = (0...1200).map { Int64((Double($0) * 1_000_000 / 120).rounded()) }
let good = FrameRateReport(pts: pts, dropped: 0)
check(good.meets120CaptureCheck && abs(good.averageFPS! - 120) < 0.001, "actual 120fps PTS produce a capture-only check")
check(!good.timingAccuracyVerified, "120fps never certifies Timy3 clock alignment or 10ms accuracy")
let slow = FrameRateReport(pts: (0...1200).map { Int64((Double($0) * 1_000_000 / 60).rounded()) }, dropped: 0)
check(!slow.meets120CaptureCheck && abs(slow.averageFPS! - 60) < 0.001, "60fps cannot be relabelled as 120fps")
var gap = pts; for i in 600..<gap.count { gap[i] += 8333 }
check(!FrameRateReport(pts: gap, dropped: 0).meets120CaptureCheck, "a missing frame is rejected even when average fps looks close")
check(!FrameRateReport(pts: pts, dropped: 1).meets120CaptureCheck, "reported capture or encoder drops prevent a pass")
check(!FrameRateReport(pts: Array(pts.prefix(50)), dropped: 0).meets120CaptureCheck, "short recordings require another independent test")
check(!FrameRateReport(pts: [0, 8333, 8333, 16667], dropped: 0).orderedPTS, "duplicate timestamps are not invented unique frames")
check(FrameRateReport(pts: [], dropped: 0).averageFPS == nil, "empty input has no fabricated frame rate")
check(!FrameRateReport(pts: [100, 0], dropped: 0).meets120CaptureCheck, "reversed clock timestamps cannot pass")
check(!FrameRateReport(pts: pts, dropped: nil).meets120CaptureCheck, "recovered recordings with unknown capture drops cannot pass")
check(!FrameRateReport(pts: [Int64.min, Int64.max], dropped: 0).orderedPTS, "overflowing timestamp spans are rejected without trapping")
// A short stall at startup must not be hidden by a long regular tail.
let longTake = (0..<6135).map { Int64($0) * 8337 }
let intact = FrameRateReport(pts: longTake, dropped: 0)
check(intact.meets120CaptureCheck && intact.frames == 6135, "retain all original frames after delayed delivery")
var missingSecond = longTake
missingSecond.remove(at: 1)
let startupGap = FrameRateReport(pts: missingSecond, dropped: 0)
check(startupGap.maximumGapUs == 16674 && !startupGap.meets120CaptureCheck, "reject missing second frame even without a drop callback")
missingSecond.remove(at: 1)
check(!FrameRateReport(pts: missingSecond, dropped: 2).meets120CaptureCheck, "reject two missing startup frames")
print("14 native capture statistics checks passed; synthetic data only")

let hundredPTS = (0...1000).map { Int64($0) * 10_000 }
let hundredReport = FrameRateReport(pts: hundredPTS, dropped: 0, targetFPS: 100)
check(hundredReport.meetsTargetCaptureCheck && !hundredReport.meets120CaptureCheck && hundredReport.averageFPS == 100, "100 fps is measured separately")
check(!hundredReport.timingAccuracyVerified, "100 fps never certifies time accuracy")
check(!FrameRateReport(pts: pts, dropped: 0, targetFPS: 100).meetsTargetCaptureCheck, "120 is not 100")
check(!FrameRateReport(pts: hundredPTS, dropped: 1, targetFPS: 100).meetsTargetCaptureCheck, "reject reported loss at 100 fps")
var missing100 = hundredPTS
missing100.remove(at: 500)
check(!FrameRateReport(pts: missing100, dropped: 0, targetFPS: 100).meetsTargetCaptureCheck, "reject an actual gap at 100 fps")

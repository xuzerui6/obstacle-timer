import SwiftUI
import AVFoundation
import UIKit
import Combine

@main struct Native120ProbeApp: App {
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            Native120Screen()
                .onAppear { UIApplication.shared.isIdleTimerDisabled = scenePhase == .active }
        }
        // Keep the timing station awake between heats, including review and upload.
        .onChange(of: scenePhase) { phase in
            UIApplication.shared.isIdleTimerDisabled = phase == .active
        }
    }
}

private enum NativeCapturePhase: Equatable {
    case idle, configuring, recording, finishing
}

@MainActor final class Native120Model: ObservableObject {
    let capture = CaptureEngine()
    weak var previewHost: UIView?
    var previewVisible: Bool {
        guard let host = previewHost, host.window != nil,
              let layer = host.layer as? AVCaptureVideoPreviewLayer else { return false }
        return layer.isPreviewing
    }
    let link = NativeTimyLink()
    private var cableFrames: CablePreviewFrames?
    private func updateCablePreview(_ wanted: Bool, line: Double) {
        guard wanted && link.directActive && link.connected else {
            if cableFrames != nil { capture.setPreviewSink(nil); cableFrames = nil }
            return
        }
        if cableFrames == nil {
            preview.close()
            cableFrames = CablePreviewFrames { [weak self] bytes, key in
                Task { @MainActor in
                    guard let self, self.link.directActive, self.cableFrames != nil else { return }
                    self.link.publishStream(bytes, key: key)
                }
            }
        }
        capture.setPreviewSink { [weak frames = cableFrames] pixel, rotation, now in
            frames?.offer(pixel, degrees: rotation, us: now, line: line)
        }
    }
    private lazy var preview = NativeRTCPreview(capture: capture) { [weak self] signal in self?.link.sendPreview(signal) }
    lazy var uploader = NativeOriginalUploader(link: link)
    lazy var lifecycle = NativeCaptureLifecycle(link: link)
    @Published var replayBasis = "尚未固定片段0秒；回放先显示历史映射预览（估算）"
    private var replayZero: NativeReplayZero?
    private var clientBreaks: [Int] = []
    private var activeFolder: URL?
    private var activeHeat: String?
    private var activeSession = ""
    private var backgroundSave: UIBackgroundTaskIdentifier = .invalid
    private var replayRefreshBusy = false
    private var lastReplayRefresh: Int64 = 0
    private var lastLifecycleRetry: Int64 = 0
    @Published var modes: [CaptureMode] = []
    @Published var modeID = -1
    @Published var status = "正在检查相机"
    @Published var report: FrameRateReport?
    @Published var exports: [URL] = []
    @Published var preparing = false
    @Published private var phase: NativeCapturePhase = .idle
    @Published private(set) var configuration: CaptureConfiguration?
    @Published private(set) var cadenceWarning: String?
    @Published private(set) var acquisitionFPS: Double?
    @Published private(set) var writtenFPS: Double?
    private var acquisition = CaptureCadence(), written = CaptureCadence()
    private var configurationAt: Int64?
    private var captureFailure: String?
    var recording: Bool { phase == .recording }
    var captureInProgress: Bool { phase != .idle }
    var canStop: Bool { phase == .recording || phase == .configuring }
    var canPair: Bool { !captureInProgress && !link.pairing && !preparing }
    var selectedMode: CaptureMode? { modes.first { $0.id == modeID } }
    var startBlock: String? {
        if link.pairing { return "正在配对电脑" }
        if let reason = link.captureBlock() { return reason }
        if preparing { return "正在处理，请稍候" }
        if selectedMode == nil { return "请选择可用的 100 或 120 fps 模式" }
        return nil
    }
    @Published var elapsed = 0
    @Published var showExport = false
    @Published var showScanner = false
    @Published var showPairText = false
    @Published var pairingText = ""
    @Published var liveDeviceTime = "—"
    @Published var selectedFrame = 0.0
    @Published var frameImage: UIImage?
    @Published var frameLabel = "录完后逐帧复核"
    @Published var alignedTime: NativeAlignedTime?
    @Published var finishLine = {
        let value = UserDefaults.standard.object(forKey: "native-finish-line") as? Double ?? 0.5
        return value.isFinite && value >= 0 && value <= 1 ? value : 0.5
    }()
    @Published var bib = ""
    private var desktopTake = false
    private var record: CaptureRecord?
    private var alignment: NativeAlignmentArchive?
    private var generator: AVAssetImageGenerator?
    private let decodeQueue = DispatchQueue(label: "native.timy.frame-review", qos: .userInitiated)
    private var generation = 0
    private var decodedFrameIndex: Int?
    private var requestedFrameIndex: Int?
    private var seeker = NativeFrameSeek()
    private var permissionsChecked = false
    private var started: Date?
    private var observations = Set<AnyCancellable>()

    init() {
        #if DEBUG
        // Render the layout fixture on the first pass. Otherwise SwiftUI attaches a
        // simulator capture layer before inspect() replaces it with the test image.
        if layoutPreview {
            frameImage = NativeCameraLayoutFixture.image()
            status = "布局测试图像 · 未开启相机或生成计时"
            permissionsChecked = true
            return
        }
        #endif
        $finishLine.sink { [weak self] value in
            self?.capture.setFinishLine(value); UserDefaults.standard.set(value, forKey: "native-finish-line")
        }.store(in: &observations)
        UIDevice.current.beginGeneratingDeviceOrientationNotifications()
        NotificationCenter.default.publisher(for: UIDevice.orientationDidChangeNotification).receive(on: DispatchQueue.main).sink { [weak self] _ in
            self?.capture.setDisplayOrientation(NativeCameraOrientation.current)
        }.store(in: &observations)
        link.objectWillChange.sink { [weak self] _ in self?.objectWillChange.send() }.store(in: &observations)
        uploader.objectWillChange.sink { [weak self] _ in self?.objectWillChange.send() }.store(in: &observations)
        link.$pairingRevision.dropFirst().sink { [weak self] _ in
            Task { await self?.uploader.recover() }
        }.store(in: &observations)
        link.$connected.removeDuplicates().filter { $0 }.sink { [weak self] _ in
            Task { await self?.uploader.recover() }
        }.store(in: &observations)
        link.onCameraCommand = { [weak self] action, heat, captureID in
            guard let self else { return "相机不可用" }
            switch action {
            case "start":
                guard UIApplication.shared.applicationState == .active, !self.layoutPreview,
                      !self.showScanner, !self.showExport, !self.showPairText else { return "请将相机保持在前台" }
                guard !self.captureInProgress else { return "已有录像进行中" }
                if let reason = self.startBlock { return reason }
                if self.reviewing { self.prepareNext() }
                self.start()
                guard self.captureInProgress else { return self.status }
                self.desktopTake = true
                return nil
            case "stop":
                guard self.canStop, self.activeSession == self.link.sessionID, self.activeHeat == heat,
                      self.activeFolder?.lastPathComponent == captureID else { return "当前录像已变化" }
                self.stop()
                return nil
            default: return "不支持的相机操作"
            }
        }
        link.onPreviewSignal = { [weak self] message in
            guard let self, !self.link.directActive else { return }
            self.preview.receive(message)
        }
        link.$previewWanted.combineLatest($finishLine).sink { [weak self] wanted, line in
            self?.updateCablePreview(wanted, line: line)
        }.store(in: &observations)
        link.$connected.dropFirst().filter { !$0 }.sink { [weak self] _ in self?.preview.close() }.store(in: &observations)
        $finishLine.sink { [weak self] value in self?.preview.finishLine = value }.store(in: &observations)
        link.$stopCaptureIds.sink { [weak self] ids in
            guard let self, let folder = self.activeFolder, ids.contains(folder.lastPathComponent), self.canStop else { return }
            self.stop()
        }.store(in: &observations)
        capture.onConfiguration = { [weak self] configuration in
            guard let self, self.captureInProgress else { return }
            self.configuration = configuration; self.configurationAt = monoUs()
        }
        capture.onCadence = { [weak self] acquisition, written in
            guard let self, self.canStop else { return }
            self.acquisition = acquisition; self.written = written
            self.refreshCadence(now: monoUs())
        }
        capture.onFirst = { [weak self] _, mode, _ in
            guard let self, self.phase == .configuring, let folder = self.activeFolder else { return }
            self.phase = .recording; self.started = Date()
            self.status = "已收到首帧，正在保存原片：\(mode.label)"
            self.lifecycle.change(folder: folder, heatId: self.activeHeat, session: self.activeSession, state: "recording", note: "已收到实际采集帧")
        }
        capture.onStoppingWithError = { [weak self] message in
            self?.captureFailure = message
            self?.beginFinishing(note: message)
        }
        capture.onStop = { [weak self] record in self?.finished(record) }
        capture.onError = { [weak self] message in self?.failed(message) }
    }
    var layoutPreview: Bool {
        #if DEBUG
        return ProcessInfo.processInfo.arguments.contains("--layout-preview")
        #else
        return false
        #endif
    }
    private var layoutState: String? {
        layoutPreview ? ProcessInfo.processInfo.arguments.first { $0.hasPrefix("--camera-state=") } : nil
    }
    var simulateStalledPreview: Bool { layoutState == "--camera-state=preview-stalled" }
    var controlReadiness: NativeRecordingReadiness {
        switch layoutState {
        case "--camera-state=waiting": return .waitingForAnchor
        case "--camera-state=ready", "--camera-state=recording", "--camera-state=configuring", "--camera-state=finishing": return .ready
        default: return layoutPreview ? .unpaired : link.readiness
        }
    }
    private var controlPhase: NativeCapturePhase {
        switch layoutState {
        case "--camera-state=configuring": return .configuring
        case "--camera-state=recording", "--camera-state=recording-offline": return .recording
        case "--camera-state=finishing": return .finishing
        default: return phase
        }
    }
    var cameraStateText: String {
        switch controlPhase {
        case .configuring: return "配置中"
        case .recording: return "录像中 · 实际入片 \(Self.fpsText(layoutPreview ? 119.8 : writtenFPS))"
        case .finishing: return "停止封装"
        case .idle:
            if !layoutPreview, startBlock == nil {
                if link.orderOnly { return "可录像 · PK 只判名次" }
                if controlReadiness != .ready { return "可录像 · 计时未就绪" }
            }
            switch controlReadiness {
            case .unpaired: return "未配对"
            case .ready: return layoutPreview || startBlock == nil ? "可录像" : "无法开录"
            default: return "已配对，等待同步"
            }
        }
    }
    var controlBlock: String? {
        guard controlPhase == .idle else { return nil }
        return layoutPreview ? controlReadiness.reason : startBlock
    }
    var cameraActionLabel: String {
        switch controlPhase {
        case .configuring: return "停止配置并保留原片"
        case .recording: return "停止录像并检查原片"
        case .finishing: return "正在封装，请稍候"
        case .idle: return "开启相机并录像"
        }
    }
    var isTakingVideo: Bool { controlPhase == .recording }
    var offlineTake: Bool { isTakingVideo && (layoutPreview ? layoutState == "--camera-state=recording-offline" : !link.connected) }
    var reviewing: Bool { showPairEntry && (record != nil || layoutState == "--camera-state=saved") }
    var receipt: String { layoutPreview ? "电脑已确认 5/5" : uploader.reviewedReceipt }
    var takeTime: String {
        let seconds = isTakingVideo ? (layoutPreview ? 18 : elapsed) : 0
        return String(format: "%02d:%02d", seconds / 60, seconds % 60)
    }
    func prepareNext() {
        guard !captureInProgress, !preparing else { return }
        generation += 1
        generator?.cancelAllCGImageGeneration()
        record = nil; generator = nil; frameImage = nil; alignedTime = nil; bib = ""
        decodedFrameIndex = nil; requestedFrameIndex = nil; seeker = NativeFrameSeek()
        uploader.reviewedFolder = nil
        status = "准备下一组 · 上一段原片保留，补传继续"
    }
    var cameraActionEnabled: Bool { controlPhase != .finishing && controlBlock == nil }
    var cameraActionIsStop: Bool { controlPhase != .idle }
    var showPairEntry: Bool { controlPhase == .idle }
    func cameraAction() {
        guard !layoutPreview else { return }
        if canStop { stop() } else { start() }
    }
    static func fpsText(_ fps: Double?) -> String {
        fps.map { String(format: "%.1f fps", $0) } ?? "等待测量"
    }
    private func refreshCadence(now: Int64) {
        guard canStop, let configurationAt else { return }
        let acquisitionFPS = acquisition.rate(at: now, since: configurationAt)
        let writtenFPS = written.rate(at: now, since: configurationAt)
        if self.acquisitionFPS != acquisitionFPS { self.acquisitionFPS = acquisitionFPS }
        if self.writtenFPS != writtenFPS { self.writtenFPS = writtenFPS }
        let minimum = Double(selectedMode?.fps ?? 120) * CaptureCadence.minimumRateRatio
        let warnings: [String] = [(acquisitionFPS, "采集"), (writtenFPS, "入片")].compactMap { rate, label -> String? in
            guard let rate, rate < minimum else { return nil }
            return label
        }
        let warning = warnings.isEmpty ? nil : warnings.joined(separator: "及") + "帧率持续偏低，原片继续保存"
        if cadenceWarning != warning { cadenceWarning = warning }
    }
    func inspect() async {
        guard !permissionsChecked else { return }; permissionsChecked = true
        lifecycle.recover(); Task { await uploader.recover() }
        preparing = true
        let allowed = await AVCaptureDevice.requestAccess(for: .video)
        guard allowed else { preparing = false; status = "相机权限未允许，请在系统设置中为本App开启相机权限"; return }
        modes = capture.modes().filter { $0.fps == 120 || $0.fps == 100 }
        let saved = UserDefaults.standard.string(forKey: "finishCameraFormat")
        modeID = (modes.first { $0.label == saved } ?? modes.first)?.id ?? -1
        preparing = false
        status = modes.isEmpty ? "后置相机不支持 100 或 120 fps" : "相机已就绪"
    }
    func selectFormat(_ id: Int) {
        guard !captureInProgress, !preparing, let mode = modes.first(where: { $0.id == id }) else { return }
        modeID = id
        UserDefaults.standard.set(mode.label, forKey: "finishCameraFormat")
        configuration = nil
        status = mode.label
    }
    func start() {
        guard !layoutPreview, !captureInProgress else { return }
        if let reason = startBlock { status = reason; return }
        guard let mode = selectedMode else { return }
        phase = .configuring
        uploader.reviewedFolder = nil
        do {
            let base = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
                .appendingPathComponent("Native120Runs", isDirectory: true)
            let folder = base.appendingPathComponent(newID(), isDirectory: true)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            if let available = try? folder.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]).volumeAvailableCapacityForImportantUsage, available < 268_435_456 { throw failure("可用空间不足256MB，请先保留并转存旧原片，再开始录像") }
            try link.beginRecording(folder: folder)
            activeFolder = folder; uploader.activeRecordingFolder = folder; uploader.paused = true
            activeHeat = link.currentHeat?.state == "closed" ? nil : link.currentHeat?.id; activeSession = link.sessionID
            lifecycle.change(folder: folder, heatId: activeHeat, session: activeSession, state: "starting", note: "正在配置 \(mode.fps) fps 相机")
            report = nil; exports = []; elapsed = 0; started = nil; captureFailure = nil
            configuration = nil; configurationAt = nil; acquisition = CaptureCadence(); written = CaptureCadence()
            cadenceWarning = nil; acquisitionFPS = nil; writtenFPS = nil
            record = nil; alignment = nil; generator = nil; frameImage = nil; alignedTime = nil; replayZero = nil; generation += 1
            decodedFrameIndex = nil; requestedFrameIndex = nil; seeker = NativeFrameSeek()
            status = "正在配置 \(mode.fps) fps 相机…"
            capture.start(folder: folder, mode: mode, automaticExposure: true, orientation: NativeCameraOrientation.current,
                          pcAppVersion: link.pcAppVersion, algorithmVersion: NativeClockPrecision.version + "+fixed-zero-pts-v1") { [weak self] in
                guard let self, self.phase == .configuring, self.activeFolder == folder else { return "录像配置已取消" }
                return self.link.recordingStartBlock()
            }
        } catch { phase = .idle; status = "无法开录：\(error.localizedDescription)" }
    }
    func tick() {
        if recording, let start = started { elapsed = Int(Date().timeIntervalSince(start)) }
        let now = monoUs()
        refreshCadence(now: now)
        if now - lastLifecycleRetry > 3_000_000 { lastLifecycleRetry = now; Task { await lifecycle.retry() } }
        if !captureInProgress, record != nil, link.connected, now - lastReplayRefresh > 2_000_000 { lastReplayRefresh = now; Task { await refreshReplayBasis() } }
    }
    static func deviceText(_ us: Int64?) -> String {
        guard let us, us >= 0 else { return "—" }
        return String(format: "%02lld:%02lld:%02lld.%03lld", us / 3_600_000_000, us / 60_000_000 % 60, us / 1_000_000 % 60, us % 1_000_000 / 1000)
    }
    static func elapsedText(_ us: Int64?) -> String { us.map { String(format: "%.3f 秒", Double($0)/1_000_000) } ?? "待核验" }
    func stop() {
        guard canStop else { return }
        beginFinishing(note: "正在封装原片并读取实际帧时间戳…")
        capture.stop()
    }
    private func beginFinishing(note: String) {
        guard canStop else { return }
        phase = .finishing; status = note
        if let folder = activeFolder { lifecycle.change(folder: folder, heatId: activeHeat, session: activeSession, state: "stopping", note: note) }
        if backgroundSave == .invalid { backgroundSave = UIApplication.shared.beginBackgroundTask(withName: "SaveNativeOriginal") { [weak self] in
            self?.status = "后台保存时间已到；原片保留，下次打开后检查恢复报告"; self?.endBackgroundSave()
        } }
    }
    private func clearCapture() {
        endBackgroundSave()
        desktopTake = false
        activeFolder = nil; activeHeat = nil; activeSession = ""
        phase = .idle; uploader.activeRecordingFolder = nil; uploader.paused = false
    }
    private func failed(_ message: String) {
        guard let folder = activeFolder else { return }
        defer { clearCapture(); Task { await uploader.recover() } }
        status = captureFailure.map { $0 + "；" + message } ?? message
        lifecycle.change(folder: folder, heatId: activeHeat, session: activeSession, state: "failed", note: status)
        do { _ = try link.finishRecording() }
        catch { status += "；时间记录保存失败：\(error.localizedDescription)" }
    }
    func recoverLastOriginal() {
        guard !captureInProgress, !preparing else { return }
        Task { await uploader.recover() }
        preparing = true; status = "正在读取上次原片；不会开启相机…"
        record = nil; alignment = nil; generator = nil; frameImage = nil; alignedTime = nil; decodedFrameIndex = nil; generation += 1
        DispatchQueue.global(qos: .userInitiated).async {
            do {
                let base = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
                    .appendingPathComponent("Native120Runs", isDirectory: true)
                let folders = try FileManager.default.contentsOfDirectory(at: base, includingPropertiesForKeys: [.contentModificationDateKey])
                let originals = folders.map { folder -> (URL, Date) in
                    let video = folder.appendingPathComponent("recording.mp4")
                    let date = try? video.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate
                    return (video, date ?? .distantPast)
                }.filter { FileManager.default.fileExists(atPath: $0.0.path) }.sorted { $0.1 > $1.1 }
                guard let (video, pts) = originals.lazy.compactMap({ candidate -> (URL, [Int64])? in
                    guard let pts = try? MediaFrameIndex.read(candidate.0), !pts.isEmpty else { return nil }
                    return (candidate.0, pts)
                }).first else { throw failure("没有可读取帧时间戳的原片") }
                let folder = video.deletingLastPathComponent()
                let sessionFile = folder.appendingPathComponent("capture-session.json")
                let metadata = try? readJSON(sessionFile)
                let dropped = (metadata?["dropped"] as? NSNumber)?.intValue
                let result = FrameRateReport(pts: pts, dropped: dropped, targetFPS: (metadata?["fps"] as? NSNumber)?.intValue ?? 120)
                let reportFile = folder.appendingPathComponent("recovered-cadence-report.json")
                try JSONEncoder().encode(result).write(to: reportFile, options: .atomic)
                let recovered = try? CaptureRecord.load(folder)
                DispatchQueue.main.async {
                    let recoveredEvidence = try? NativeOriginalUploader.recoverAlignment(in: folder)
                    let alignment = recoveredEvidence?.0
                    let files = [video, reportFile] + ([sessionFile, folder.appendingPathComponent("frames.json")] + (recoveredEvidence.map { [$0.1] } ?? []))
                        .filter { FileManager.default.fileExists(atPath: $0.path) }
                    self.preparing = false; self.report = result; self.exports = files
                    if let recovered, recovered.pts == pts {
                        self.openReview(recovered, alignment: alignment)
                        if let alignment, !alignment.sessionId.isEmpty {
                            self.lifecycle.change(folder: recovered.folder, heatId: alignment.heatId, session: alignment.sessionId,
                                state: "saved", note: "用户恢复原片报告；实际PTS与保存的帧索引一致，原文件保留")
                        }
                    }
                    self.status = dropped == nil ? "原片帧率报告已恢复；旧版未保存采集丢帧计数，不判定采集通过，也不恢复计时时钟" :
                        "原片帧率报告已恢复；不补造帧时钟，不生成比赛成绩"
                    if let reason = alignment?.invalidReason { self.status += "；" + reason }
                }
            } catch {
                DispatchQueue.main.async { self.preparing = false; self.status = "原片保留，恢复未完成：\(error.localizedDescription)" }
            }
        }
    }
    private func endBackgroundSave() { if backgroundSave != .invalid { UIApplication.shared.endBackgroundTask(backgroundSave); backgroundSave = .invalid } }
    private func finished(_ record: CaptureRecord) {
        guard activeFolder == record.folder else { return }
        defer { clearCapture() }
        let result = FrameRateReport(pts: record.pts, dropped: record.dropped, targetFPS: record.fps)
        report = result
        let file = record.folder.appendingPathComponent("cadence-report.json")
        do {
            let alignmentFile = try link.finishRecording()
            let archive = try alignmentFile.map { try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: $0)) }
            try JSONEncoder().encode(result).write(to: file, options: .atomic)
            exports = [record.video, record.folder.appendingPathComponent("frames.json"), record.folder.appendingPathComponent("capture-session.json"), file] + (alignmentFile.map { [$0] } ?? [])
            if !desktopTake { openReview(record, alignment: archive) }
            status = captureFailure.map { $0 + "；已保存原片和逐帧索引" } ?? "原片和逐帧索引已保存；请选择撞线帧查看Timy3对应时间。"
            if let reason = archive?.invalidReason { status += "；" + reason }
            lifecycle.change(folder: record.folder, heatId: activeHeat, session: activeSession, state: "saved", note: "手机原片与帧索引已保存；电脑接收单独确认")
            Task { await uploader.enqueue(record.folder) }
        } catch {
            status = "原片保留，报告保存失败：\(error.localizedDescription)"
            lifecycle.change(folder: record.folder, heatId: activeHeat, session: activeSession, state: "failed", note: status)
            Task { await uploader.recover() }
        }
    }
    private func openReview(_ record: CaptureRecord, alignment: NativeAlignmentArchive?) {
        clientBreaks = Array(repeating: 0, count: record.clientTimes.count)
        if record.clientTimes.count > 1 { for i in 1..<record.clientTimes.count { clientBreaks[i] = clientBreaks[i-1] + (record.clientTimes[i] <= record.clientTimes[i-1] ? 1 : 0) } }
        uploader.reviewedFolder = record.folder
        self.record = record; self.alignment = alignment; replayZero = nil; replayBasis = "尚未固定片段0秒；回放先显示历史映射预览（估算）"
        generation += 1; requestedFrameIndex = nil; decodedFrameIndex = nil; seeker = NativeFrameSeek()
        let generator = AVAssetImageGenerator(asset: AVURLAsset(url: record.video)); generator.appliesPreferredTrackTransform = true
        generator.requestedTimeToleranceBefore = CMTime(value: 1, timescale: 1_000_000)
        generator.requestedTimeToleranceAfter = CMTime(value: 1, timescale: 1_000_000)
        self.generator = generator; selectFrame(record.pts.count - 1)
    }
    var frameCount: Int { record?.pts.count ?? 0 }
    var frameReady: Bool { frameImage != nil && decodedFrameIndex == Int(selectedFrame) }
    func selectFrame(_ index: Int) {
        guard let record else { return }
        let index = max(0, min(index, record.pts.count - 1))
        selectedFrame = Double(index)
        if requestedFrameIndex == index && (seeker.busy || decodedFrameIndex == index) { return }
        requestedFrameIndex = index
        frameLabel = "正在定位第\(index + 1)/\(record.pts.count)帧…"
        if let next = seeker.request(index) { decodeFrame(next) }
    }
    private func decodeFrame(_ index: Int) {
        guard let record, let generator else { return }
        let pts = record.pts[index], request = generation
        decodeQueue.async {
            do {
                var actual = CMTime.zero
                let cg = try generator.copyCGImage(at: CMTime(value: pts, timescale: 1_000_000), actualTime: &actual)
                guard let actualUs = MediaFrameIndex.microseconds(actual), abs(actualUs - pts) <= 2 else { throw failure("解码未对应所选帧，不用近似关键帧代替") }
                let image = UIImage(cgImage: cg)
                DispatchQueue.main.async {
                    guard request == self.generation else { return }
                    self.frameImage = NativeCameraOrientation.rotated(image, degrees: record.rotations.indices.contains(index) ? record.rotations[index] : 0); self.decodedFrameIndex = index; self.frameLabel = "帧\(index + 1)/\(record.pts.count) · 原片PTS \(pts)μs"
                    self.updateReplayTime(index)
                    if let next = self.seeker.finished() { self.decodeFrame(next) }
                }
            } catch {
                DispatchQueue.main.async { if request == self.generation { self.frameLabel = "帧解码失败：\(error.localizedDescription)"; if let next = self.seeker.finished() { self.decodeFrame(next) } } }
            }
        }
    }
    private func updateReplayTime(_ index: Int) {
        guard let record, index >= 0, index < record.pts.count else { return }
        var valid = record.verified
        if let zero = replayZero { var a = 0, b = record.pts.count; while a < b { let m = (a+b)/2; if record.pts[m] < zero.framePtsUs { a = m+1 } else { b = m } }; valid = valid && a < record.pts.count && record.pts[a] == zero.framePtsUs && index >= a && clientBreaks[index] == clientBreaks[a] }
        if replayZero == nil { valid = valid && clientBreaks[index] == 0 }
        alignedTime = NativeReplayTimeline.frame(zero: replayZero, archive: alignment, pts: record.pts[index], clientUs: record.clientTimes[index], verified: valid)
    }
    private func refreshReplayBasis() async {
        guard !replayRefreshBusy, let record, link.nativeApiVersion >= 2 else { return }
        replayRefreshBusy = true; defer { replayRefreshBusy = false }
        let id = record.folder.lastPathComponent
        do {
            let response = try await link.request("/api/native/recordings/\(id)/review-state")
            guard self.record?.folder.lastPathComponent == id else { return }
            if alignment?.start == nil, let object = response["start"], !(object is NSNull),
               response["sessionId"] as? String == alignment?.sessionId {
                alignment?.start = try JSONDecoder().decode(NativeRaceStart.self, from: JSONSerialization.data(withJSONObject: object))
            }
            if let object = response["zero"], !(object is NSNull) {
                let zero = try JSONDecoder().decode(NativeReplayZero.self, from: JSONSerialization.data(withJSONObject: object))
                replayZero = zero; replayBasis = "电脑基准v\(zero.version) · T₀ \(Self.deviceText(zero.deviceUs)) · 只读辅助回放"
            } else { replayZero = nil; replayBasis = "尚未固定片段0秒；回放先显示历史映射预览（估算）" }
            if let index = decodedFrameIndex { updateReplayTime(index) }
        } catch { replayBasis = "电脑基准暂未同步；本机原片保留，已保存基准可继续辅助回放" }
    }
    func saveFrameReview() {
        guard let record, let image = frameImage, decodedFrameIndex == Int(selectedFrame) else { status = "请先等待所选帧解码完成"; return }
        do {
            let id = newID(), base = record.folder.appendingPathComponent("manual-review-" + id)
            let json = base.appendingPathExtension("json"), jpg = base.appendingPathExtension("jpg")
            let index = Int(selectedFrame)
            var payload: [String: Any] = ["id": id, "bib": bib, "selectedFrame": index, "framePtsUs": record.pts[index],
                "frameClientUs": record.clientTimes[index], "finishLine": finishLine, "cameraMappingVerified": record.verified,
                "recordingId": record.folder.lastPathComponent, "timingAccuracyVerified": false, "origin": "phone-bookmark"]
            if let zero = replayZero { payload["zeroId"] = zero.requestId; payload["zeroVersion"] = zero.version; payload["timingMethod"] = "fixed-zero-pts-v1" }
            if let alignment { payload["sessionId"] = alignment.sessionId; payload["heatId"] = alignment.heatId }
            if let time = alignedTime { payload["timing"] = try JSONSerialization.jsonObject(with: JSONEncoder().encode(time)) }
            let rendered = UIGraphicsImageRenderer(size: image.size).image { context in
                image.draw(at: .zero); let cg = context.cgContext; cg.setStrokeColor(UIColor.green.cgColor); cg.setLineWidth(2)
                cg.move(to: CGPoint(x: image.size.width * finishLine, y: 0)); cg.addLine(to: CGPoint(x: image.size.width * finishLine, y: image.size.height)); cg.strokePath()
            }
            guard let bytes = rendered.jpegData(compressionQuality: 0.95) else { throw failure("截图生成失败") }
            try bytes.write(to: jpg, options: .atomic); try saveJSON(json, payload)
            exports.append(contentsOf: [json, jpg]); status = "所选帧、号码和时间依据已另存；原记录保留，未写入电脑正式排名"
            Task { await uploader.enqueue(record.folder) }
        } catch { status = "保存未完成，原片保留：\(error.localizedDescription)" }
    }
}

struct Native120Screen: View {
    @StateObject private var model = Native120Model()
    @State private var fullScreen = true
    @Environment(\.scenePhase) private var scenePhase
    @State private var previewRetry = 0
    @State private var previewFailed = false
    private var standbyDevice: AVCaptureDevice? {
        guard scenePhase == .active, !model.layoutPreview, !model.captureInProgress,
              !model.showScanner, !model.showExport, !model.reviewing else { return nil }
        guard !model.preparing, AVCaptureDevice.authorizationStatus(for: .video) == .authorized else { return nil }
        return model.selectedMode?.device ?? AVCaptureDevice.default(.builtInWideAngleCamera, for: .video, position: .back)
    }
    // Start on first appearance as well as device changes. A running session
    // alone is not proof that the attached preview layer is displaying frames.
    @MainActor private func startPreview() async {
        guard !Task.isCancelled else { return }
        previewFailed = false
        let simulate = model.simulateStalledPreview
        let device = standbyDevice
        guard device != nil || simulate else {
            if !model.layoutPreview { model.capture.setViewfinder(nil) }
            return
        }
        for attempt in 0..<2 {
            for _ in 0..<40 {
                if simulate { break }
                if let host = model.previewHost, host.window != nil, !host.bounds.isEmpty { break }
                do { try await Task.sleep(nanoseconds: 50_000_000) } catch { return }
            }
            guard !Task.isCancelled, !model.captureInProgress, !model.reviewing,
                  !model.showScanner, !model.showExport else { return }
            if model.previewVisible { return }
            if !simulate { model.capture.setViewfinder(device, restart: attempt > 0 || previewRetry > 0) }
            for _ in 0..<30 {
                do { try await Task.sleep(nanoseconds: simulate ? 10_000_000 : 100_000_000) } catch { return }
                if model.previewVisible || model.captureInProgress { return }
            }
        }
        guard !Task.isCancelled else { return }
        previewFailed = true
    }
    private let timer = Timer.publish(every: 0.5, on: .main, in: .common).autoconnect()
    var body: some View {
        NavigationStack {
            GeometryReader { geometry in
                let width = max(1, geometry.size.width), height = max(1, geometry.size.height)
                let sideBySide = width > height && !fullScreen
                let sidebar = min(340, max(250, width * 0.30))
                let previewWidth = sideBySide ? max(1, width - sidebar - 12) : width
                let previewHeight = fullScreen || sideBySide ? height : height * 0.62
                let arrangement = sideBySide ? AnyLayout(HStackLayout(alignment: .top, spacing: 12)) : AnyLayout(VStackLayout(alignment: .leading, spacing: 12))
                // AnyLayout preserves this single preview's identity across rotation
                // and fullscreen changes; neither action restarts the capture session.
                arrangement {
                    NativeCameraViewport(model: model, fullScreen: $fullScreen)
                        .ignoresSafeArea(.container, edges: fullScreen ? .all : [])
                        .overlay { NativeCameraControls(model: model, fullScreen: $fullScreen) }
                        .overlay {
                            if previewFailed && (standbyDevice != nil || model.simulateStalledPreview) {
                                Button {
                                    previewFailed = false
                                    previewRetry += 1
                                } label: {
                                    Label("重试相机预览", systemImage: "arrow.clockwise")
                                        .font(.headline).foregroundStyle(.white).cameraGlass()
                                }.accessibilityIdentifier("retryViewfinder")
                            }
                        }
                        .frame(width: previewWidth, height: previewHeight)
                    if !fullScreen {
                        ScrollView { details.padding(12) }
                            .frame(width: sideBySide ? sidebar : width,
                                   height: sideBySide ? height : max(1, height - previewHeight - 12))
                            .accessibilityIdentifier("cameraDetails")
                    }
                }
            }
            .padding(fullScreen ? 0 : 12)
            .background { if fullScreen { Color.black.ignoresSafeArea() } }
            .navigationTitle("终点相机").navigationBarTitleDisplayMode(.inline)
            .toolbar(fullScreen ? .hidden : .visible, for: .navigationBar)
            .task(id: "\(standbyDevice?.uniqueID ?? "off")-\(previewRetry)") {
                await startPreview()
            }
            .onDisappear { if !model.layoutPreview { model.capture.setViewfinder(nil) } }
            .task { await model.inspect() }
            .onReceive(timer) { _ in
                if !model.layoutPreview { model.tick() }
                if previewFailed && model.previewVisible { previewFailed = false }
            }
            .onReceive(NotificationCenter.default.publisher(for: UIApplication.willResignActiveNotification)) { _ in
                if model.canStop { model.stop() }
            }
            .sheet(isPresented: $model.showExport) { Native120Export(files: model.exports) }
            .sheet(isPresented: $model.showScanner) {
                if model.layoutPreview {
                    Button("关闭扫码预览") { model.showScanner = false }.accessibilityIdentifier("cameraPairScannerPreview")
                } else {
                    NativePairScanner { text in model.showScanner = false; Task { await model.link.pair(text) } }
                }
            }
        }
        .statusBar(hidden: fullScreen)
    }
    private var details: some View {
        VStack(alignment: .leading, spacing: 18) {
            if !model.modes.isEmpty {
                Picker("录像格式", selection: Binding(get: { model.modeID }, set: { model.selectFormat($0) })) {
                    ForEach(model.modes) { mode in Text(mode.label).tag(mode.id) }
                }
                .pickerStyle(.menu)
                .disabled(model.captureInProgress || model.preparing)
                .accessibilityIdentifier("recordingFormat")
                if !model.modes.contains(where: { $0.fps == 100 }) {
                    Text("当前相机未提供 100 fps").font(.caption).foregroundStyle(.secondary)
                }
            }
            Text(model.link.status).font(.callout)
            Text(model.link.transportLabel).font(.headline)
            Text(model.link.streamStatus).font(.caption).foregroundStyle(.secondary)
            Text(model.uploader.status).font(.callout).foregroundStyle(.secondary).accessibilityIdentifier("cameraUploadQueueState")
            if let issue = model.uploader.queueIssue { Text(issue).font(.callout).foregroundStyle(.orange) }
            DisclosureGroup("备用连接方式") {
            Button("粘贴配对链接") { model.showPairText.toggle() }
                .buttonStyle(.bordered).disabled(!model.canPair)
            if model.showPairText {
                TextField("电脑当前完整配对链接", text: $model.pairingText).textInputAutocapitalization(.never).autocorrectionDisabled()
                Button("连接电脑") { let text = model.pairingText; model.pairingText = ""; Task { await model.link.pair(text) } }.disabled(!model.canPair)
            }
            Button("扫码连接") { model.showScanner = true }.buttonStyle(.bordered).disabled(!model.canPair)
            }
            Text("Timy3最新USB读数：\(Native120Model.deviceText(model.link.latestClock?.deviceTimeUs))").monospacedDigit()
            TimelineView(.animation(minimumInterval: 1.0 / 30, paused: model.layoutPreview)) { _ in
                Text("对齐估算时间：\(Native120Model.deviceText(model.link.liveTime()?.deviceTimeUs))").font(.headline).monospacedDigit()
            }
            if let map = model.link.latestMap, map.isFresh(session: model.link.sessionID, now: monoUs()) {
                if model.link.readiness == .ready, let bound = map.prediction(at: monoUs()) {
                    Text(bound <= 1_500 ? "对时 A 级 · 预测误差 ≤ 1.50 ms" : "对时 B 级 · 预测误差 ≤ 2.50 ms").font(.caption.bold())
                }
                Text(String(format: "连接往返 %.2fms · 同步波动 %.2fms", map.rttUs / 1000, map.jitterUs / 1000)).font(.caption)
                if map.algorithm == NativeClockMap.autoAlgorithm {
                    Text(map.driftState == "tracking" ? "自动对时中 · 已跟踪走时变化" : map.driftState == "unstable" ? "通信有波动 · 使用最近有效对时" : "自动对时中 · 正在积累走时记录").font(.caption)
                    Text("USB与相机固定延迟尚未校准；以上数值不代表计时误差").font(.caption).foregroundStyle(.secondary)
                }
            }
            Text("当前组：\(model.link.currentHeat?.name ?? "未关联") · 起跑 \(Native120Model.deviceText(model.link.currentHeat?.start?.deviceTimeUs))").font(.callout)
            Text(model.status).accessibilityIdentifier("captureStatus")
            HStack {
                Text("终点线 \(Int(model.finishLine*100))%")
                Slider(value: $model.finishLine, in: 0...1).accessibilityIdentifier("finishLinePosition")
                Button("居中") { model.finishLine = 0.5 }
            }
            Text("拖动画面上的绿线或调整滑块，录像和回放均可使用。").font(.caption).foregroundStyle(.secondary)
            if let configuration = model.configuration {
                Text(configuration.label).font(.caption).monospacedDigit()
                if !configuration.matched { Text("相机回读与请求配置不同，已保留原片").font(.caption).foregroundStyle(.orange) }
            }
            if model.captureInProgress {
                Text("采集PTS \(Native120Model.fpsText(model.acquisitionFPS)) · 入片PTS \(Native120Model.fpsText(model.writtenFPS))")
                    .font(.caption).monospacedDigit()
            }
            if let report = model.report {
                Group {
                    Text("原片 \(report.targetFPS) fps · 帧数 \(report.frames)")
                    Text("原片平均入片帧率：\(report.averageFPS.map { String(format: "%.3f fps", $0) } ?? "无有效时间轴")")
                    Text("P95帧间隔：\(report.p95GapUs.map { String(format: "%.3f ms", Double($0)/1000) } ?? "—")")
                    Text("最大帧间隔：\(report.maximumGapUs.map { String(format: "%.3f ms", Double($0)/1000) } ?? "—")")
                    Text("采集/编码丢帧：\(report.dropped.map(String.init) ?? "未知（旧录像）")")
                }.font(.callout).monospacedDigit()
            }
            if model.frameCount > 0, !model.captureInProgress {
                Text(model.replayBasis).font(.caption).foregroundStyle(.secondary)
                Text(model.frameLabel).font(.caption).monospacedDigit()
                Slider(value: $model.selectedFrame, in: 0...Double(max(1, model.frameCount - 1)), step: 1)
                    .onChange(of: model.selectedFrame) { model.selectFrame(Int($0)) }
                HStack {
                    Button("上一帧") { model.selectFrame(Int(model.selectedFrame) - 1) }
                    Button("下一帧") { model.selectFrame(Int(model.selectedFrame) + 1) }
                }.buttonStyle(.bordered)
                Text("该帧Timy3时间（估算）：\(Native120Model.deviceText(model.alignedTime?.deviceTimeUs))").monospacedDigit()
                Text("本组用时（估算）：\(model.alignedTime?.elapsedUs.map { String(format: "%.3f秒", Double($0)/1_000_000) } ?? "—")").font(.headline).monospacedDigit()
                Text(model.alignedTime?.reasons.joined(separator: "；") ?? "此录像没有可核验的时间映射；旧原片不补造时钟").font(.caption).foregroundStyle(.orange)
                TextField("选手号码（可逐人另存）", text: $model.bib)
                Button("保存画面标记（供电脑参考）") { model.saveFrameReview() }.disabled(!model.frameReady)
            }
            if !model.exports.isEmpty {
                Button("导出原片与逐帧报告") { model.showExport = true }.buttonStyle(.bordered)
            }
            Button("恢复上次原片报告") { model.recoverLastOriginal() }.buttonStyle(.bordered)
                .disabled(model.captureInProgress || model.preparing)
            Text("电脑“原片判读”内监看、设置片段0秒、选帧并确认采用成绩。手机负责高帧率录像、补传和辅助回放；原文件保留。人工视频成绩标记精度未验收。").font(.footnote).foregroundStyle(.secondary)
        }
    }
}
private extension View {
    func cameraGlass() -> some View {
        padding(.horizontal, 10).padding(.vertical, 6)
            .background(.black.opacity(0.44), in: Capsule())
            .overlay { Capsule().strokeBorder(.white.opacity(0.26), lineWidth: 0.7) }
    }
}

private struct NativeCameraControls: View {
    @ObservedObject var model: Native120Model
    @Binding var fullScreen: Bool
    @State private var adjusting = false

    var body: some View {
        GeometryReader { geometry in
            let wide = geometry.size.width > geometry.size.height
            ZStack {
                VStack(alignment: .leading, spacing: 4) {
                    HStack(alignment: .top, spacing: 4) {
                        badges
                        Spacer(minLength: 0)
                        Button { fullScreen.toggle() } label: {
                            Image(systemName: fullScreen ? "gearshape.fill" : "arrow.up.left.and.arrow.down.right")
                                .font(.headline).cameraGlass().frame(width: 44, height: 44)
                                .contentShape(Rectangle())
                        }
                        .accessibilityLabel(fullScreen ? "退出全屏，设置与判读" : "全屏")
                        .accessibilityIdentifier("cameraFullscreenToggle")
                    }
                    notices.padding(.trailing, wide ? 165 : 0)
                    Spacer(minLength: 0)
                    if adjusting {
                        HStack {
                            Slider(value: $model.finishLine, in: 0...1).tint(.green)
                                .accessibilityIdentifier("fullscreenFinishLinePosition")
                            Button("居中") { model.finishLine = 0.5 }
                            Button("完成") { adjusting = false }
                        }.cameraGlass().frame(maxWidth: 340)
                    } else {
                        HStack(spacing: 0) {
                            Button { adjusting = true } label: {
                                Image(systemName: "slider.horizontal.3").cameraGlass().frame(width: 44, height: 44)
                            }.accessibilityLabel("调整终点线").accessibilityIdentifier("cameraLineToggle")
                            if model.showPairEntry {
                                Button { model.showScanner = true } label: {
                                    Image(systemName: "qrcode.viewfinder").cameraGlass().frame(width: 44, height: 44)
                                }.accessibilityLabel("备用连接").disabled(!model.canPair)
                                    .accessibilityIdentifier("cameraPairEntry")
                            }
                        }
                    }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                shutter
                    .padding(.bottom, !wide && adjusting ? 52 : 0)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: wide ? .trailing : .bottom)
            }
            .padding(10)
            .foregroundStyle(.white).font(.caption.bold()).buttonStyle(.plain)
            .monospacedDigit().dynamicTypeSize(...DynamicTypeSize.large)
        }
    }

    private var badges: some View {
        VStack(alignment: .leading, spacing: 4) {
            if model.offlineTake {
                Label("电脑已断开 · 手机仍在录像", systemImage: "exclamationmark.triangle.fill")
                    .padding(8).background(Color.red, in: Capsule())
                    .accessibilityIdentifier("cameraOfflineWarning")
            }
            HStack(spacing: 4) {
                if model.link.connected && !model.offlineTake { Image(systemName: "link").foregroundStyle(.green) }
                Text(model.cameraStateText).lineLimit(1).minimumScaleFactor(0.68)
                    .accessibilityIdentifier("cameraFieldState")
                if !model.reviewing, let mode = model.selectedMode { Text("\(mode.fps) fps") }
            }.cameraGlass()
            if model.reviewing {
                Text("原片回放").cameraGlass()
            } else if let heat = model.link.currentHeat, heat.state != "closed" {
                Text(heat.name).lineLimit(1).cameraGlass()
            }
            if adjusting && fullScreen {
                TimelineView(.animation(minimumInterval: 1.0 / 15, paused: model.layoutPreview)) { _ in
                    VStack(alignment: .leading) {
                        Text("Timy3估算 \(Native120Model.deviceText(model.reviewing ? model.alignedTime?.deviceTimeUs : model.link.liveTime()?.deviceTimeUs))")
                            .accessibilityIdentifier("fullscreenTimyTime")
                        Text("本组用时 \(Native120Model.elapsedText(model.reviewing ? model.alignedTime?.elapsedUs : model.link.liveTime()?.elapsedUs))")
                            .accessibilityIdentifier("fullscreenElapsedTime")
                    }.cameraGlass()
                }
            }
        }
    }

    @ViewBuilder private var notices: some View {
        if let reason = model.controlBlock {
            Text(reason).cameraGlass().accessibilityIdentifier("cameraGuardReason")
        }
        if model.captureInProgress {
            if model.link.recordingOrderOnly {
                Text("PK 只判名次").cameraGlass()
            } else if model.link.awaitingTiming {
                Text("等待有效对时，请勿采信用时").cameraGlass()
            }
            if let issue = model.cadenceWarning ?? model.link.evidenceWarning {
                Text(issue).lineLimit(2).cameraGlass().foregroundStyle(.yellow)
            }
        } else if !model.layoutPreview && !model.preparing && model.selectedMode != nil &&
                    (model.status.contains("失败") || model.status.hasPrefix("无法开录") || model.status.contains("；已保存原片")) {
            Text(model.status).lineLimit(2).cameraGlass()
        }
    }

    @ViewBuilder private var shutter: some View {
        if model.reviewing {
            VStack(spacing: 10) {
                Text("手机已保存 · \(model.receipt)").cameraGlass()
                    .accessibilityIdentifier("cameraReceipt")
                Button { model.prepareNext() } label: {
                    Label("准备下一组", systemImage: "arrow.right").font(.subheadline.bold()).cameraGlass()
                        .frame(minHeight: 44)
                }.disabled(model.preparing).accessibilityIdentifier("cameraNext")
            }
        } else {
            VStack(spacing: 4) {
                HStack(spacing: 5) {
                    Circle().fill(model.isTakingVideo ? Color.red : model.cameraActionEnabled ? Color.green : Color.gray)
                        .frame(width: 8, height: 8)
                    Text(model.takeTime)
                }.cameraGlass().accessibilityLabel("录像时长 \(model.takeTime)")
                Button { model.cameraAction() } label: {
                    ZStack {
                        Circle().fill(.black.opacity(0.35))
                        Circle().strokeBorder(.white, lineWidth: 4)
                        if model.cameraActionIsStop {
                            RoundedRectangle(cornerRadius: 5).fill(.red).frame(width: 26, height: 26)
                        } else {
                            Circle().fill(model.cameraActionEnabled ? Color.red : Color.gray).padding(8)
                        }
                    }.frame(width: 72, height: 72)
                }.accessibilityLabel(model.cameraActionLabel)
                    .accessibilityIdentifier("primaryCameraAction").disabled(!model.cameraActionEnabled)
                Text(model.cameraActionIsStop ? (model.cameraActionEnabled ? "停止录像" : "封装中") : "开始录像")
                    .cameraGlass()
            }
        }
    }
}

private struct Native120Export: UIViewControllerRepresentable {
    let files: [URL]
    func makeUIViewController(context: Context) -> UIActivityViewController { UIActivityViewController(activityItems: files, applicationActivities: nil) }
    func updateUIViewController(_ controller: UIActivityViewController, context: Context) {}
}

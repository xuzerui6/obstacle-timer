import SwiftUI
import AVFoundation
import UIKit
import Combine

@main struct Native120ProbeApp: App {
    var body: some Scene { WindowGroup { Native120Screen() } }
}

@MainActor final class Native120Model: ObservableObject {
    let capture = CaptureEngine()
    let link = NativeTimyLink()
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
    @Published var status = "120fps原生采集验机 · 不连接比赛或生成成绩"
    @Published var report: FrameRateReport?
    @Published var exports: [URL] = []
    @Published var preparing = false
    @Published var recording = false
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
        $finishLine.sink { [weak self] value in
            self?.capture.setFinishLine(value); UserDefaults.standard.set(value, forKey: "native-finish-line")
        }.store(in: &observations)
        UIDevice.current.beginGeneratingDeviceOrientationNotifications()
        NotificationCenter.default.publisher(for: UIDevice.orientationDidChangeNotification).receive(on: DispatchQueue.main).sink { [weak self] _ in
            self?.capture.setDisplayOrientation(NativeCameraOrientation.current)
        }.store(in: &observations)
        capture.$recording.receive(on: DispatchQueue.main).sink { [weak self] value in self?.recording = value; self?.uploader.paused = value; UIApplication.shared.isIdleTimerDisabled = value }.store(in: &observations)
        link.objectWillChange.sink { [weak self] _ in self?.objectWillChange.send() }.store(in: &observations)
        uploader.objectWillChange.sink { [weak self] _ in self?.objectWillChange.send() }.store(in: &observations)
        link.$previewWanted.sink { [weak self] in self?.capture.setPreviewEnabled($0) }.store(in: &observations)
        capture.onStream = { [weak self] bytes, key in Task { @MainActor in self?.link.publishStream(bytes, key: key) } }
        link.$stopCaptureIds.sink { [weak self] ids in
            guard let self, let folder = self.activeFolder, ids.contains(folder.lastPathComponent), self.recording else { return }
            self.stop()
        }.store(in: &observations)
        capture.onFirst = { [weak self] _, mode, _ in
            self?.started = Date(); self?.status = "正在保存原片：\(mode.label)，录完自动同步电脑"
            if let self, let folder = self.activeFolder { self.lifecycle.change(folder: folder, heatId: self.activeHeat, session: self.activeSession, state: "recording", note: "已收到实际采集帧") }
        }
        capture.onStop = { [weak self] record in self?.finished(record) }
        capture.onError = { [weak self] message in
            self?.preparing = false; self?.status = message
            if let self, let folder = self.activeFolder { self.lifecycle.change(folder: folder, heatId: self.activeHeat, session: self.activeSession, state: "failed", note: message); self.endBackgroundSave() }
            do { _ = try self?.link.finishRecording() } catch { self?.status = message + "；时间记录保存失败：\(error.localizedDescription)" }
        }
    }
    var layoutPreview: Bool {
        #if DEBUG
        return ProcessInfo.processInfo.arguments.contains("--layout-preview")
        #else
        return false
        #endif
    }
    func inspect() async {
        guard !permissionsChecked else { return }; permissionsChecked = true
        #if DEBUG
        if layoutPreview {
            frameImage = NativeCameraLayoutFixture.image()
            status = "布局测试图像 · 未开启相机或生成计时"
            return
        }
        #endif
        preparing = true
        let allowed = await AVCaptureDevice.requestAccess(for: .video)
        guard allowed else { preparing = false; status = "相机权限未允许，请在系统设置中为本App开启相机权限"; return }
        modes = capture.modes().filter { $0.fps == 120 }
        modeID = modes.first?.id ?? -1; preparing = false
        lifecycle.recover(); Task { await uploader.recover() }
        status = modes.isEmpty ? "系统未报告可用120fps后置相机模式；不会降到60fps" : "发现\(modes.count)个120fps模式；点击开始后才开启相机"
    }
    func start() {
        guard !preparing, !recording, let mode = modes.first(where: { $0.id == modeID }), mode.fps == 120 else { return }
        do {
            let base = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
                .appendingPathComponent("Native120Runs", isDirectory: true)
            let folder = base.appendingPathComponent(newID(), isDirectory: true)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            if let available = try? folder.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]).volumeAvailableCapacityForImportantUsage, available < 268_435_456 { throw failure("可用空间不足256MB，请先保留并转存旧原片，再开始录像") }
            try link.beginRecording(folder: folder)
            activeFolder = folder; activeHeat = link.currentHeat?.state == "closed" ? nil : link.currentHeat?.id; activeSession = link.sessionID
            lifecycle.change(folder: folder, heatId: activeHeat, session: activeSession, state: "starting", note: "正在配置120fps相机")
            report = nil; exports = []; elapsed = 0; started = nil; preparing = true
            record = nil; alignment = nil; generator = nil; frameImage = nil; alignedTime = nil; replayZero = nil; generation += 1
            decodedFrameIndex = nil; requestedFrameIndex = nil; seeker = NativeFrameSeek()
            status = "正在配置原生120fps相机…"
            capture.start(folder: folder, mode: mode, orientation: NativeCameraOrientation.current)
            preparing = false
        } catch { preparing = false; status = "无法保存原片：\(error.localizedDescription)" }
    }
    func tick() {
        if recording, let start = started { elapsed = Int(Date().timeIntervalSince(start)) }
        let now = monoUs()
        if now - lastLifecycleRetry > 3_000_000 { lastLifecycleRetry = now; Task { await lifecycle.retry() } }
        if !recording, record != nil, link.connected, now - lastReplayRefresh > 2_000_000 { lastReplayRefresh = now; Task { await refreshReplayBasis() } }
    }
    static func deviceText(_ us: Int64?) -> String {
        guard let us, us >= 0 else { return "—" }
        return String(format: "%02lld:%02lld:%02lld.%03lld", us / 3_600_000_000, us / 60_000_000 % 60, us / 1_000_000 % 60, us % 1_000_000 / 1000)
    }
    static func elapsedText(_ us: Int64?) -> String { us.map { String(format: "%.3f 秒", Double($0)/1_000_000) } ?? "待核验" }
    func stop() {
        guard recording, !preparing else { return }
        preparing = true; status = "正在封装原片并读取实际帧时间戳…"
        if let folder = activeFolder { lifecycle.change(folder: folder, heatId: activeHeat, session: activeSession, state: "stopping", note: status) }
        if backgroundSave == .invalid { backgroundSave = UIApplication.shared.beginBackgroundTask(withName: "SaveNativeOriginal") { [weak self] in
            self?.status = "后台保存时间已到；原片保留，下次打开后检查恢复报告"; self?.endBackgroundSave()
        } }
        capture.stop()
    }
    func recoverLastOriginal() {
        guard !recording, !preparing else { return }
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
                guard let video = originals.first?.0 else { throw failure("没有可恢复原片") }
                let pts = try MediaFrameIndex.read(video)
                let folder = video.deletingLastPathComponent()
                let sessionFile = folder.appendingPathComponent("capture-session.json")
                let metadata = try? readJSON(sessionFile)
                let dropped = (metadata?["dropped"] as? NSNumber)?.intValue
                let result = FrameRateReport(pts: pts, dropped: dropped)
                let reportFile = folder.appendingPathComponent("recovered-cadence-report.json")
                try JSONEncoder().encode(result).write(to: reportFile, options: .atomic)
                let recovered = try? CaptureRecord.load(folder)
                let alignment = try? JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: folder.appendingPathComponent("timy-alignment.json")))
                let files = [video, reportFile] + [sessionFile, folder.appendingPathComponent("frames.json"), folder.appendingPathComponent("timy-alignment.json")]
                    .filter { FileManager.default.fileExists(atPath: $0.path) }
                DispatchQueue.main.async {
                    self.preparing = false; self.report = result; self.exports = files
                    if let recovered, recovered.pts == pts {
                        self.openReview(recovered, alignment: alignment)
                        self.lifecycle.change(folder: recovered.folder, heatId: alignment?.heatId, session: alignment?.sessionId ?? self.link.sessionID,
                            state: "saved", note: "用户恢复原片报告；实际PTS与保存的帧索引一致，原文件保留")
                    }
                    self.status = dropped == nil ? "原片帧率报告已恢复；旧版未保存采集丢帧计数，不判定采集通过，也不恢复计时时钟" :
                        "原片帧率报告已恢复；不补造帧时钟，不生成比赛成绩"
                }
            } catch {
                DispatchQueue.main.async { self.preparing = false; self.status = "原片保留，恢复未完成：\(error.localizedDescription)" }
            }
        }
    }
    private func endBackgroundSave() { if backgroundSave != .invalid { UIApplication.shared.endBackgroundTask(backgroundSave); backgroundSave = .invalid } }
    private func finished(_ record: CaptureRecord) {
        guard activeFolder == record.folder else { return }
        endBackgroundSave(); preparing = false
        let result = FrameRateReport(pts: record.pts, dropped: record.dropped)
        report = result
        let file = record.folder.appendingPathComponent("cadence-report.json")
        do {
            let alignmentFile = try link.finishRecording()
            let archive = try alignmentFile.map { try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: $0)) }
            try JSONEncoder().encode(result).write(to: file, options: .atomic)
            exports = [record.video, record.folder.appendingPathComponent("frames.json"), file] + (alignmentFile.map { [$0] } ?? [])
            openReview(record, alignment: archive)
            status = "原片和逐帧索引已保存；请选择撞线帧查看Timy3对应时间。掉帧按下方报告保留，不自动生成正式成绩。"
            lifecycle.change(folder: record.folder, heatId: activeHeat, session: activeSession, state: "saved", note: "手机原片与帧索引已保存；电脑接收单独确认")
            Task { await uploader.enqueue(record.folder) }
        } catch { status = "原片保留，报告保存失败：\(error.localizedDescription)"; lifecycle.change(folder: record.folder, heatId: activeHeat, session: activeSession, state: "failed", note: status) }
    }
    private func openReview(_ record: CaptureRecord, alignment: NativeAlignmentArchive?) {
        clientBreaks = Array(repeating: 0, count: record.clientTimes.count)
        if record.clientTimes.count > 1 { for i in 1..<record.clientTimes.count { clientBreaks[i] = clientBreaks[i-1] + (record.clientTimes[i] <= record.clientTimes[i-1] ? 1 : 0) } }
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
    @State private var fullScreen = false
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
            .safeAreaInset(edge: .bottom, spacing: 0) { NativeCameraControls(model: model, showStatus: fullScreen) }
            .task { await model.inspect() }
            .onReceive(timer) { _ in model.tick() }
            .onReceive(NotificationCenter.default.publisher(for: UIApplication.willResignActiveNotification)) { _ in
                if model.recording { model.stop() }
            }
            .sheet(isPresented: $model.showExport) { Native120Export(files: model.exports) }
            .sheet(isPresented: $model.showScanner) {
                NativePairScanner { text in model.showScanner = false; Task { await model.link.pair(text) } }
            }
        }
        .statusBar(hidden: fullScreen)
    }
    private var details: some View {
        VStack(alignment: .leading, spacing: 18) {
            Text("120fps · 电脑统一判读 0.5.2").font(.title2.bold())
            Text("不使用Safari采集，不插帧，不自动降级。录完后按实际原片PTS检查帧率。").foregroundStyle(.secondary)
            Text(model.link.status).font(.callout)
            Text(model.link.transportLabel).font(.headline)
            Text(model.link.streamStatus).font(.caption).foregroundStyle(.secondary)
            Text(model.uploader.status).font(.callout).foregroundStyle(.secondary)
            HStack {
                Button("扫码连接电脑") { model.showScanner = true }.disabled(model.recording || model.preparing)
                Button("粘贴配对链接") { model.showPairText.toggle() }.disabled(model.recording || model.preparing)
            }.buttonStyle(.bordered)
            if model.showPairText {
                TextField("电脑当前完整配对链接", text: $model.pairingText).textInputAutocapitalization(.never).autocorrectionDisabled()
                Button("连接电脑") { let text = model.pairingText; model.pairingText = ""; Task { await model.link.pair(text) } }.disabled(model.recording || model.preparing)
            }
            Text("Timy3最新USB读数：\(Native120Model.deviceText(model.link.latestClock?.deviceTimeUs))").monospacedDigit()
            TimelineView(.animation(minimumInterval: 1.0 / 30, paused: model.layoutPreview)) { _ in
                Text("对齐估算时间：\(Native120Model.deviceText(model.link.liveTime()?.deviceTimeUs))").font(.headline).monospacedDigit()
            }
            if let map = model.link.latestMap {
                Text(String(format: "连接往返 %.2fms · 同步波动 %.2fms · 持续更新映射", map.rttUs / 1000, map.jitterUs / 1000)).font(.caption)
            }
            Text("当前组：\(model.link.currentHeat?.name ?? "未关联") · 起跑 \(Native120Model.deviceText(model.link.currentHeat?.start?.deviceTimeUs))").font(.callout)
            Text(model.status).accessibilityIdentifier("captureStatus")
            HStack {
                Text("终点线 \(Int(model.finishLine*100))%")
                Slider(value: $model.finishLine, in: 0...1).accessibilityIdentifier("finishLinePosition")
                Button("居中") { model.finishLine = 0.5 }
            }
            Text("拖动画面上的绿线或调整滑块，录像和回放均可使用。").font(.caption).foregroundStyle(.secondary)
            if !model.modes.isEmpty {
                Picker("120fps模式", selection: $model.modeID) {
                    ForEach(model.modes) { mode in Text(mode.label).tag(mode.id) }
                }.disabled(model.recording || model.preparing)
            }
            if model.recording {
                Text("录像中 · \(model.elapsed)秒").font(.headline).monospacedDigit()
            }
            if let report = model.report {
                Group {
                    Text("原片实际帧数：\(report.frames)")
                    Text("平均采集帧率：\(report.averageFPS.map { String(format: "%.3f fps", $0) } ?? "无有效时间轴")")
                    Text("P95帧间隔：\(report.p95GapUs.map { String(format: "%.3f ms", Double($0)/1000) } ?? "—")")
                    Text("最大帧间隔：\(report.maximumGapUs.map { String(format: "%.3f ms", Double($0)/1000) } ?? "—")")
                    Text("采集/编码丢帧：\(report.dropped.map(String.init) ?? "未知（旧录像）")")
                }.font(.callout).monospacedDigit()
            }
            if model.frameCount > 0, !model.recording {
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
                .disabled(model.recording || model.preparing)
            Text("电脑“原片判读”内监看、设置片段0秒、选帧并确认采用成绩。手机负责120fps录像、补传和辅助回放；原文件保留。人工视频成绩标记精度未验收。").font(.footnote).foregroundStyle(.secondary)
        }
    }
}
private struct NativeCameraControls: View {
    @ObservedObject var model: Native120Model
    var showStatus = false
    var body: some View {
        VStack(spacing: 6) {
            if showStatus { Text(model.status).font(.caption).lineLimit(2).accessibilityIdentifier("fullscreenCaptureStatus") }
            if showStatus {
                HStack { Text("终点线"); Slider(value: $model.finishLine, in: 0...1).accessibilityIdentifier("fullscreenFinishLinePosition"); Button("居中") { model.finishLine = 0.5 } }
            }
            Button {
                if model.recording { model.stop() } else { model.start() }
            } label: {
                Label(model.preparing ? "正在处理，请稍候…" : model.recording ? "停止录像并检查原片" : "开启相机并录像",
                      systemImage: model.recording ? "stop.circle.fill" : "video.fill")
                    .font(.headline).frame(maxWidth: .infinity).padding(.vertical, 5)
            }.buttonStyle(.borderedProminent)
                .accessibilityIdentifier("primaryCameraAction")
                .disabled(model.preparing || model.link.pairing || !model.recording && model.modes.isEmpty)
            Text(model.recording ? "原片120fps目标 · 录完会自动同步到电脑" : "手动开启相机 · 固定120fps目标，不自动降级")
                .font(.caption).foregroundStyle(.secondary)
        }.padding(.horizontal, 16).padding(.top, 10).padding(.bottom, 8).background(.regularMaterial)
    }
}
private struct Native120Export: UIViewControllerRepresentable {
    let files: [URL]
    func makeUIViewController(context: Context) -> UIActivityViewController { UIActivityViewController(activityItems: files, applicationActivities: nil) }
    func updateUIViewController(_ controller: UIActivityViewController, context: Context) {}
}

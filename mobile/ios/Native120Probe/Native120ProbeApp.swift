import SwiftUI
import AVFoundation
import UIKit
import Combine

@main struct Native120ProbeApp: App {
    var body: some Scene { WindowGroup { Native120Screen() } }
}

@MainActor final class Native120Model: ObservableObject {
    let capture = CaptureEngine()
    @Published var modes: [CaptureMode] = []
    @Published var modeID = -1
    @Published var status = "120fps原生采集验机 · 不连接比赛或生成成绩"
    @Published var report: FrameRateReport?
    @Published var exports: [URL] = []
    @Published var preparing = false
    @Published var recording = false
    @Published var elapsed = 0
    @Published var showExport = false
    private var permissionsChecked = false
    private var started: Date?
    private var observations = Set<AnyCancellable>()

    init() {
        capture.$recording.receive(on: DispatchQueue.main).sink { [weak self] in self?.recording = $0 }.store(in: &observations)
        capture.onFirst = { [weak self] _, mode, _ in
            self?.started = Date(); self?.status = "正在保存原片：\(mode.label)，请录制至少10秒"
        }
        capture.onStop = { [weak self] record in self?.finished(record) }
        capture.onError = { [weak self] message in self?.preparing = false; self?.status = message }
    }
    func inspect() async {
        guard !permissionsChecked else { return }; permissionsChecked = true; preparing = true
        let allowed = await AVCaptureDevice.requestAccess(for: .video)
        guard allowed else { preparing = false; status = "相机权限未允许，请在系统设置中为本App开启相机权限"; return }
        modes = capture.modes().filter { $0.fps == 120 }
        modeID = modes.first?.id ?? -1; preparing = false
        status = modes.isEmpty ? "系统未报告可用120fps后置相机模式；不会降到60fps" : "发现\(modes.count)个120fps模式；点击开始后才开启相机"
    }
    func start() {
        guard !preparing, !recording, let mode = modes.first(where: { $0.id == modeID }), mode.fps == 120 else { return }
        do {
            let base = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
                .appendingPathComponent("Native120Runs", isDirectory: true)
            let folder = base.appendingPathComponent(newID(), isDirectory: true)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            report = nil; exports = []; elapsed = 0; started = nil; preparing = true
            status = "正在配置原生120fps相机…"
            capture.start(folder: folder, mode: mode)
            preparing = false
        } catch { preparing = false; status = "无法保存原片：\(error.localizedDescription)" }
    }
    func tick() { if recording, let start = started { elapsed = Int(Date().timeIntervalSince(start)) } }
    func stop() {
        guard recording, !preparing else { return }
        preparing = true; status = "正在封装原片并读取实际帧时间戳…"; capture.stop()
    }
    func recoverLastOriginal() {
        guard !recording, !preparing else { return }
        preparing = true; status = "正在读取上次原片；不会开启相机…"
        DispatchQueue.global(qos: .userInitiated).async {
            do {
                let base = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
                    .appendingPathComponent("Native120Runs", isDirectory: true)
                let folders = try FileManager.default.contentsOfDirectory(at: base, includingPropertiesForKeys: [.contentModificationDateKey])
                let originals = try folders.map { folder -> (URL, Date) in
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
                let files = [video, reportFile] + [sessionFile, folder.appendingPathComponent("frames.json")]
                    .filter { FileManager.default.fileExists(atPath: $0.path) }
                DispatchQueue.main.async {
                    self.preparing = false; self.report = result; self.exports = files
                    self.status = dropped == nil ? "原片帧率报告已恢复；旧版未保存采集丢帧计数，不判定采集通过，也不恢复计时时钟" :
                        "原片帧率报告已恢复；不补造帧时钟，不生成比赛成绩"
                }
            } catch {
                DispatchQueue.main.async { self.preparing = false; self.status = "原片保留，恢复未完成：\(error.localizedDescription)" }
            }
        }
    }
    private func finished(_ record: CaptureRecord) {
        preparing = false
        let result = FrameRateReport(pts: record.pts, dropped: record.dropped)
        report = result
        let file = record.folder.appendingPathComponent("cadence-report.json")
        do {
            try JSONEncoder().encode(result).write(to: file, options: .atomic)
            exports = [record.video, record.folder.appendingPathComponent("frames.json"), file]
            status = result.meets120CaptureCheck ? "原片120fps采集检查通过；尚未验证Timy3时间对齐或10ms精度" :
                result.enoughFrames ? "原片不满足120fps采集检查，请查看间隔与掉帧；文件已保留" : "原片已保留；不足1200帧，请另录至少10秒再检查"
        } catch { status = "原片保留，报告保存失败：\(error.localizedDescription)" }
    }
}

struct Native120Screen: View {
    @StateObject private var model = Native120Model()
    private let timer = Timer.publish(every: 1, on: .main, in: .common).autoconnect()
    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    Text("必须120fps · 原生相机验机版 0.1.1").font(.title2.bold())
                    Text("不使用Safari采集，不插帧，不自动降级。录完后按实际原片PTS检查帧率。").foregroundStyle(.secondary)
                    Native120Preview(session: model.capture.session).frame(height: 310).background(.black).clipShape(RoundedRectangle(cornerRadius: 12))
                    Text(model.status).accessibilityIdentifier("captureStatus")
                    if !model.modes.isEmpty {
                        Picker("120fps模式", selection: $model.modeID) {
                            ForEach(model.modes) { mode in Text(mode.label).tag(mode.id) }
                        }.disabled(model.recording || model.preparing)
                    }
                    if model.recording {
                        Text("录像中 · \(model.elapsed)秒").font(.headline).monospacedDigit()
                        Button("停止并检查原片") { model.stop() }.buttonStyle(.borderedProminent).disabled(model.preparing)
                    } else {
                        Button("开始120fps验机录像") { model.start() }.buttonStyle(.borderedProminent)
                            .disabled(model.preparing || model.modes.isEmpty)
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
                    if !model.exports.isEmpty {
                        Button("导出原片与逐帧报告") { model.showExport = true }.buttonStyle(.bordered)
                    }
                    Button("恢复上次原片报告") { model.recoverLastOriginal() }.buttonStyle(.bordered)
                        .disabled(model.recording || model.preparing)
                    Text("本版仅验证120fps采集，没有连接Timy3、电脑实时预览或成绩上传。所有原片保留在本机，可通过USB文件共享取回。").font(.footnote).foregroundStyle(.secondary)
                }.padding()
            }.navigationTitle("120帧验机").task { await model.inspect() }
                .onReceive(timer) { _ in model.tick() }
                .onReceive(NotificationCenter.default.publisher(for: UIApplication.willResignActiveNotification)) { _ in
                    if model.recording { model.stop() }
                }
                .sheet(isPresented: $model.showExport) { Native120Export(files: model.exports) }
        }
    }
}
private final class Native120PreviewView: UIView {
    override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
    var preview: AVCaptureVideoPreviewLayer { layer as! AVCaptureVideoPreviewLayer }
}
private struct Native120Preview: UIViewRepresentable {
    let session: AVCaptureSession
    func makeUIView(context: Context) -> Native120PreviewView { let view = Native120PreviewView(); view.preview.session = session; view.preview.videoGravity = .resizeAspect; return view }
    func updateUIView(_ view: Native120PreviewView, context: Context) {}
}
private struct Native120Export: UIViewControllerRepresentable {
    let files: [URL]
    func makeUIViewController(context: Context) -> UIActivityViewController { UIActivityViewController(activityItems: files, applicationActivities: nil) }
    func updateUIViewController(_ controller: UIActivityViewController, context: Context) {}
}

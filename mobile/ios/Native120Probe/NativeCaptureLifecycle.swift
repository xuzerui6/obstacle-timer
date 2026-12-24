import Foundation

private struct NativeCaptureUpdate: Codable {
    let captureId: String, deviceId: String, sessionId: String, heatId: String?
    let state: String, revision: Int, note: String, appVersion: String
}
private struct NativeCaptureCheckpoint: Codable {
    let update: NativeCaptureUpdate
    var acknowledged: Bool
    var blocked: String?
    var failures: Int?
    var retryAt: Date?
}

@MainActor final class NativeCaptureLifecycle {
    private unowned let link: NativeTimyLink
    private let root: URL
    private var queued: [URL: NativeCaptureCheckpoint] = [:]
    private var busy = false
    init(link: NativeTimyLink, root: URL? = nil) {
        self.link = link
        self.root = root ?? FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0].appendingPathComponent("Native120Runs")
    }
    func change(folder: URL, heatId: String?, session: String, state: String, note: String) {
        let file = folder.appendingPathComponent("capture-state.json")
        let previous = queued[file] ?? (try? JSONDecoder().decode(NativeCaptureCheckpoint.self, from: Data(contentsOf: file)))
        // An old capture owns its identity even if the computer switches groups.
        let update = NativeCaptureUpdate(captureId: folder.lastPathComponent, deviceId: previous?.update.deviceId ?? link.deviceID,
            sessionId: previous?.update.sessionId ?? session, heatId: previous.map { $0.update.heatId } ?? heatId,
            state: state, revision: (previous?.update.revision ?? 0) + 1, note: note, appVersion: Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "0.5.12")
        let checkpoint = NativeCaptureCheckpoint(update: update, acknowledged: false)
        queued[file] = checkpoint
        do { try JSONEncoder().encode(checkpoint).write(to: file, options: .atomic) }
        catch { link.reportLifecycleIssue("录像状态尚未写入本机：\(error.localizedDescription)；原片独立保存") }
        Task { await retry() }
    }
    func recover() {
        for folder in (try? FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil)) ?? [] {
            let file = folder.appendingPathComponent("capture-state.json")
            if let value = try? JSONDecoder().decode(NativeCaptureCheckpoint.self, from: Data(contentsOf: file)) {
                if ["starting", "recording", "stopping"].contains(value.update.state) {
                    // A fresh app process cannot still be recording that capture.
                    // Keep files; never turn an abandoned session into saved footage.
                    queued[file] = value
                    change(folder: folder, heatId: value.update.heatId, session: value.update.sessionId,
                        state: "failed", note: "App重新启动，上一段录像未确认完整保存；原文件保留，请恢复原片报告核对")
                } else if !value.acknowledged { queued[file] = value }
            }
        }
    }
    func retry() async {
        guard !busy, link.connected, link.nativeApiVersion >= 2 else { return }
        busy = true; defer { busy = false }
        for (file, value) in queued where !value.acknowledged && value.blocked == nil && (value.retryAt ?? .distantPast) <= Date() {
            do {
                _ = try await link.request("/api/native/capture-state", method: "POST", body: JSONEncoder().encode(value.update))
                guard queued[file]?.update.revision == value.update.revision else { continue }
                var receipt = value; receipt.acknowledged = true; queued[file] = receipt
                try JSONEncoder().encode(receipt).write(to: file, options: .atomic)
            } catch {
                guard queued[file]?.update.revision == value.update.revision else { continue }
                var retry = value; retry.failures = (value.failures ?? 0) + 1
                retry.retryAt = Date().addingTimeInterval(min(60, pow(2, Double(min(6, retry.failures!)))))
                queued[file] = retry
                try? JSONEncoder().encode(retry).write(to: file, options: .atomic)
                if let failure = error as? NativeHTTPError, failure.status == 409, queued[file]?.update.revision == value.update.revision {
                    var conflict = value; conflict.blocked = failure.localizedDescription; queued[file] = conflict
                    try? JSONEncoder().encode(conflict).write(to: file, options: .atomic)
                    link.reportLifecycleIssue("录像状态冲突：\(failure.localizedDescription)；本机原片与记录保留")
                }
                return
            }
        }
    }
}

import Foundation
import CoreFoundation
import CryptoKit
import Combine

private struct NativeUploadManifest: Codable, Equatable {
    let recordingId: String, deviceId: String, sessionId: String
    let heatId: String?
    let createdUtc: String
    var computerId: String? = nil
}
private struct NativeUploadFile: Codable, Equatable {
    let kind: String, name: String, length: Int64, sha256: String
}
private struct NativeUploadJob: Codable {
    // Jobs from before this marker could acknowledge a full but unverified .part.
    static let explicitReceiptVersion = 2
    var manifest: NativeUploadManifest
    var files: [NativeUploadFile]
    var acknowledged: Set<String>
    var receiptVersion: Int? = explicitReceiptVersion
    var blocked: String?
    var attempts: Int?
    var hashFailures: Int?
    var retryAfter: Date?

    var pending: Bool { files.contains { !acknowledged.contains($0.kind) } }
    var requiredFilesConfirmed: Bool {
        ["video", "frames", "alignment", "cadence", "session"].allSatisfy(acknowledged.contains)
    }
}

@MainActor final class NativeOriginalUploader: ObservableObject {
    typealias Request = @MainActor (String, String, Data?, String) async throws -> [String: Any]

    @Published private(set) var status = "停录后自动同步原片；电脑确认前本机文件保留"
    @Published private(set) var queueIssue: String?
    var paused = false {
        didSet {
            guard oldValue != paused else { return }
            if paused { status = "上传排队 · 新录像优先，停录后继续补传" }
            refreshQueue()
            if !paused {
                status = "停录后继续补传 · 电脑确认前本机文件保留"
                Task { if rescanRequested { await recover() } else { await retry() } }
            }
        }
    }
    private let link: NativeTimyLink
    private let root: URL
    private let request: Request
    private let connected: @MainActor () -> Bool
    private var timer: Task<Void, Never>?
    private var busy = false
    private var recovering = false, rescanRequested = false
    private var registration = Set<URL>(), registrationRequested = Set<URL>()
    var activeRecordingFolder: URL?
    private var activeUpload: String?
    private var smallPending = false

    init(link: NativeTimyLink, root: URL? = nil, request: Request? = nil,
         connected: (@MainActor () -> Bool)? = nil) {
        self.link = link
        self.root = root ?? FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0].appendingPathComponent("Native120Runs")
        self.request = request ?? { path, method, body, contentType in
            try await link.request(path, method: method, body: body, contentType: contentType)
        }
        self.connected = connected ?? { link.connected }
        timer = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 3_000_000_000)
                guard let self, !Task.isCancelled else { return }
                await self.retry()
            }
        }
    }
    deinit { timer?.cancel() }

    func enqueue(_ folder: URL) async {
        await register(folder)
        refreshQueue()
        await retry()
    }

    // A reconnect can rescan Documents through a different sandbox path alias.
    // Match the recording ID before recovering evidence or hashing a growing MP4.
    private func isActiveTake(_ folder: URL) -> Bool {
        guard let active = activeRecordingFolder else { return false }
        return active.lastPathComponent == folder.lastPathComponent
    }

    private func register(_ folder: URL) async {
        guard !isActiveTake(folder) else { return }
        guard registration.insert(folder).inserted else {
            registrationRequested.insert(folder)
            return
        }
        defer { registration.remove(folder) }
        repeat {
            registrationRequested.remove(folder)
            do { try await registerFiles(folder) }
            catch { if !paused { status = "同步登记待重试：\(error.localizedDescription)；原片保留" } }
        } while registrationRequested.contains(folder)
    }

    private func registerFiles(_ folder: URL) async throws {
        let jobFile = folder.appendingPathComponent("transfer-job.json")
        var job: NativeUploadJob
        let alignment = try Self.recoverAlignment(in: folder)
        if FileManager.default.fileExists(atPath: jobFile.path) { job = try load(jobFile) }
        else {
            guard let (archive, _) = alignment, !archive.sessionId.isEmpty else {
                if !paused { status = "原片保留本机；缺少可核验的历史电脑会话" }
                return
            }
            let date = (try? folder.resourceValues(forKeys: [.creationDateKey]).creationDate) ?? Date()
            job = NativeUploadJob(manifest: NativeUploadManifest(recordingId: folder.lastPathComponent,
                deviceId: archive.clientDeviceId ?? link.deviceID, sessionId: archive.sessionId, heatId: archive.heatId,
                createdUtc: ISO8601DateFormatter().string(from: date), computerId: archive.computerId), files: [], acknowledged: [])
        }
        // A legacy take can only be attributed using its own archive, or while
        // still connected to the exact capture session. Never infer from an IP.
        if job.manifest.computerId == nil {
            job.manifest.computerId = alignment?.0.computerId ??
                (job.manifest.sessionId == link.sessionID ? link.computerID : nil)
            if job.manifest.computerId != nil {
                job.acknowledged.removeAll()
                job.blocked = nil; job.attempts = nil; job.hashFailures = nil; job.retryAfter = nil
                try JSONEncoder().encode(job).write(to: jobFile, options: .atomic)
            }
        }
        guard job.manifest.deviceId == link.deviceID else {
            if !paused { status = "原片属于另一客户端身份，本机文件保留" }
            return
        }
        let fixed = ["frames.json":"frames", "cadence-report.json":"cadence", "capture-session.json":"session", "recording.mp4":"video"]
        let files = try FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)
        var addedFiles = false
        // Match the alignment evidence by file name, not URL equality:
        // directory listings and appendingPathComponent can produce URLs
        // that differ in standardization, which silently skipped the
        // alignment upload (iOS CI run #24: uploadCompleteCount=2).
        let alignmentName = alignment?.1.lastPathComponent
        for file in files {
            let kind: String
            if file.lastPathComponent == alignmentName { kind = "alignment" }
            else if let value = fixed[file.lastPathComponent] { kind = value }
            else if file.lastPathComponent.hasPrefix("manual-review-") && ["json","jpg"].contains(file.pathExtension) {
                let id = String(file.deletingPathExtension().lastPathComponent.dropFirst("manual-review-".count))
                kind = (file.pathExtension == "jpg" ? "image-" : "review-") + id
            } else { continue }
            if job.files.contains(where: { $0.kind == kind }) { continue }
            let measured = try await Task.detached(priority: .utility) { () -> (Int64, String) in
                let input = try FileHandle(forReadingFrom: file); defer { try? input.close() }
                var hash = SHA256(), length: Int64 = 0
                while let bytes = try input.read(upToCount: 1_048_576), !bytes.isEmpty {
                    hash.update(data: bytes); length += Int64(bytes.count)
                }
                return (length, hash.finalize().map { String(format: "%02x", $0) }.joined())
            }.value
            if measured.0 > 0 {
                job.files.append(NativeUploadFile(kind: kind, name: file.lastPathComponent, length: measured.0, sha256: measured.1))
                addedFiles = true
            }
        }
        // Alignment evidence must never be left out of the upload set: if the
        // directory scan somehow missed it, register it explicitly.
        if let alignmentFile = alignment?.1, !job.files.contains(where: { $0.kind == "alignment" }) {
            let measured = try await Task.detached(priority: .utility) { () -> (Int64, String) in
                let input = try FileHandle(forReadingFrom: alignmentFile); defer { try? input.close() }
                var hash = SHA256(), length: Int64 = 0
                while let bytes = try input.read(upToCount: 1_048_576), !bytes.isEmpty {
                    hash.update(data: bytes); length += Int64(bytes.count)
                }
                return (length, hash.finalize().map { String(format: "%02x", $0) }.joined())
            }.value
            if measured.0 > 0 {
                job.files.append(NativeUploadFile(kind: "alignment", name: alignmentFile.lastPathComponent, length: measured.0, sha256: measured.1))
                addedFiles = true
            }
        }
        // Hashing yields the main actor. Reload so registration keeps progress
        // and conflicts that an in-flight upload may have just saved.
        if FileManager.default.fileExists(atPath: jobFile.path) {
            let current = try load(jobFile)
            job.retryAfter = current.retryAfter; job.attempts = current.attempts; job.hashFailures = current.hashFailures
        }
        try save(job, to: jobFile)
        if addedFiles { smallPending = true }
    }

    func recover() async {
        guard !paused else { rescanRequested = true; return }
        if recovering { rescanRequested = true; return }
        recovering = true
        repeat {
            rescanRequested = false
            for folder in folders() ?? [] where !isActiveTake(folder) {
                let hasOriginal = FileManager.default.fileExists(atPath: folder.appendingPathComponent("recording.mp4").path)
                let hasJob = FileManager.default.fileExists(atPath: folder.appendingPathComponent("transfer-job.json").path)
                if hasOriginal || hasJob { await register(folder) }
            }
        } while rescanRequested
        recovering = false
        refreshQueue()
        await retry()
    }

    @discardableResult
    static func recoverAlignment(in folder: URL) throws -> (NativeAlignmentArchive, URL)? {
        func read(_ name: String) -> (NativeAlignmentArchive, URL)? {
            let file = folder.appendingPathComponent(name)
            guard let archive = try? JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: file)) else { return nil }
            return (archive, file)
        }
        if let saved = read("timy-alignment.json") ?? read("recovered-alignment.json") { return saved }
        guard FileManager.default.fileExists(atPath: folder.appendingPathComponent("recording.mp4").path) else { return nil }
        let checkpoint = read("alignment-checkpoint.json"), initial = read("alignment-initial.json")
        var archive = checkpoint?.0 ?? initial?.0 ?? NativeAlignmentArchive(session: "", heat: nil, maps: [], anchors: [])
        if checkpoint != nil {
            archive.interrupt(reason: "崩溃恢复：到最后一份已保存的同步证据为止")
            archive.evidenceCompleteness = archive.evidenceThroughClientUs == nil ? "checkpoint-without-prefix" : "checkpoint-prefix"
        } else {
            archive.evidenceThroughClientUs = nil
            archive.interrupt(reason: initial == nil ? "原片缺少历史同步证据" : "仅有开录前同步证据，无法核验原片帧时钟")
            archive.evidenceCompleteness = initial == nil ? "missing" : "initial-only"
        }
        let file = folder.appendingPathComponent("recovered-alignment.json")
        try JSONEncoder().encode(archive).write(to: file, options: .atomic)
        return (archive, file)
    }

    func retry() async {
        guard !busy, !paused, !recovering, connected() else { return }
        busy = true
        defer { busy = false; activeUpload = nil; refreshQueue() }
        guard let folders = folders() else { return }
        let pairing = link.pairingRevision
        for largePhase in [false, true] {
            if !largePhase { smallPending = false }
            for folder in folders where !isActiveTake(folder) {
                guard !paused, connected(), pairing == link.pairingRevision else { return }
                let jobFile = folder.appendingPathComponent("transfer-job.json")
                guard FileManager.default.fileExists(atPath: jobFile.path) else { continue }
                do {
                    var job = try load(jobFile)
                    guard matchesDestination(job), job.blocked == nil,
                          (job.retryAfter ?? .distantPast) <= Date() else { continue }
                    let files = job.files.filter { ($0.kind == "video") == largePhase && !job.acknowledged.contains($0.kind) }
                    guard !files.isEmpty else { continue }
                    activeUpload = job.manifest.recordingId; refreshQueue()
                    _ = try await request("/api/native/recordings", "POST", JSONEncoder().encode(job.manifest), "application/json")
                    for file in files {
                        guard !paused, connected(), pairing == link.pairingRevision else { return }
                        if file.kind == "video", smallPending { return }
                        guard try await upload(file, job: job, folder: folder, pairing: pairing) else { return }
                        job.acknowledged.insert(file.kind)
                        job.attempts = 0; job.retryAfter = nil; job.hashFailures = nil
                        try save(job, to: jobFile)
                    }
                    let latest = try load(jobFile)
                    if !paused, !latest.pending {
                        status = latest.requiredFilesConfirmed
                            ? "原片与必需记录已获电脑完整确认；手机原文件保留"
                            : "此原片缺少部分必需记录；现有文件已获电脑完整确认"
                    }
                } catch {
                    guard pairing == link.pairingRevision, connected(),
                          let job = try? load(jobFile), matchesDestination(job) else { return }
                    updateFailure(error, jobFile: jobFile)
                }
                activeUpload = nil; refreshQueue()
            }
        }
    }

    private func matchesDestination(_ job: NativeUploadJob) -> Bool {
        guard job.manifest.deviceId == link.deviceID, let destination = job.manifest.computerId else { return false }
        return destination == link.computerID
    }

    private func hasReceipt(_ value: [String: Any]) -> Bool {
        guard let complete = value["complete"] as? NSNumber else { return false }
        return CFGetTypeID(complete) == CFBooleanGetTypeID() && complete.boolValue
    }

    private func upload(_ file: NativeUploadFile, job: NativeUploadJob, folder: URL, pairing: Int) async throws -> Bool {
        let base = "/api/native/recordings/\(job.manifest.recordingId)/\(file.kind)"
        let checkpoint = try await request(base, "GET", nil, "application/json")
        guard pairing == link.pairingRevision, matchesDestination(job) else { return false }
        if let hash = checkpoint["sha256"] as? String, hash != file.sha256 {
            throw NativeHTTPError(status: 409, message: "原片校验版本冲突，双方文件保留")
        }
        guard let initialOffset = (checkpoint["offset"] as? NSNumber)?.int64Value,
              (0...file.length).contains(initialOffset) else { throw failure("电脑断点超出本机原片长度或无效") }
        if hasReceipt(checkpoint) {
            guard initialOffset == file.length else { throw failure("电脑确认长度与本机原片不一致") }
            return true
        }
        // Run A's GET can complete a full .part. A full offset without a receipt
        // still means verifying. Never send a zero-byte POST or infer a receipt.
        if initialOffset == file.length { throw failure("字节已收齐，等待电脑校验确认") }

        var offset = initialOffset
        let input = try FileHandle(forReadingFrom: folder.appendingPathComponent(file.name)); defer { try? input.close() }
        try input.seek(toOffset: UInt64(offset))
        while offset < file.length {
            guard !paused, connected(), matchesDestination(job), pairing == link.pairingRevision, file.kind != "video" || !smallPending else { return false }
            let count = Int(min(1_048_576, file.length - offset))
            guard let bytes = try input.read(upToCount: count), bytes.count == count else {
                throw failure("本机原片被截断，未删除任何文件")
            }
            let result = try await request(base + "?offset=\(offset)&length=\(file.length)&sha256=\(file.sha256)",
                                           "POST", bytes, "application/octet-stream")
            guard pairing == link.pairingRevision, matchesDestination(job) else { return false }
            let next = (result["offset"] as? NSNumber)?.int64Value
            // A concurrent verification can return the full receipt after GET.
            if hasReceipt(result), next == file.length { return true }
            guard next == offset + Int64(bytes.count) else { throw failure("电脑未确认本分片，稍后重新读取断点") }
            offset += Int64(bytes.count)
            if !paused {
                status = offset == file.length ? "字节已收齐，等待电脑校验确认" :
                    "同步\(file.kind == "video" ? "原片" : "时间记录") \(Int(Double(offset) * 100 / Double(file.length)))% · 本机原文件保留"
            }
        }
        throw failure("字节已收齐，等待电脑校验确认")
    }

    private func updateFailure(_ error: Error, jobFile: URL) {
        if var job = try? load(jobFile) {
            let attempts = min((job.attempts ?? 0) + 1, 6)
            job.attempts = attempts
            job.retryAfter = Date().addingTimeInterval(pow(2, Double(attempts)))
            if let http = error as? NativeHTTPError {
                if http.status == 422 { job.hashFailures = min((job.hashFailures ?? 0) + 1, 3) }
                if (http.status == 409 && !http.message.contains("分片偏移已改变")) || (job.hashFailures ?? 0) >= 3 {
                    job.blocked = "同步冲突：\(http.localizedDescription)；本机与电脑文件均保留"
                }
            }
            try? save(job, to: jobFile)
        }
        if !paused { status = "待补传：\(error.localizedDescription)；原片保留" }
    }

    private func folders() -> [URL]? {
        do {
            return try FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil)
                .sorted { $0.lastPathComponent < $1.lastPathComponent }
        } catch let error as NSError where error.domain == NSCocoaErrorDomain && [NSFileReadNoSuchFileError, NSFileNoSuchFileError].contains(error.code) {
            return []
        } catch { return nil }
    }
    @Published private(set) var reviewedReceipt = "等待电脑确认"
    var reviewedFolder: URL? { didSet { updateReceipt() } }

    private func updateReceipt() {
        guard let folder = reviewedFolder,
              let job = try? load(folder.appendingPathComponent("transfer-job.json")),
              job.manifest.recordingId == folder.lastPathComponent else {
            if reviewedReceipt != "等待电脑确认" { reviewedReceipt = "等待电脑确认" }
            return
        }
        let count = ["video", "frames", "alignment", "cadence", "session"].filter(job.acknowledged.contains).count
        let text = job.requiredFilesConfirmed ? "电脑已确认 5/5" :
            (job.blocked == nil && job.pending ? "电脑已确认 \(count)/5" : "待核查 \(count)/5")
        if text != reviewedReceipt { reviewedReceipt = text }
    }

    private func refreshQueue() {
        updateReceipt()
        guard let folders = folders() else { link.uploadQueue = nil; return }
        var entries: [NativeQueueEntry] = []
        var issue: String?
        for folder in folders {
            guard let job = try? load(folder.appendingPathComponent("transfer-job.json")), job.manifest.deviceId == link.deviceID else { continue }
            guard matchesDestination(job) else {
                if job.pending { issue = issue ?? "部分原片等待原电脑连接；手机文件保留" }
                continue
            }
            if let blocked = job.blocked { issue = issue ?? blocked; continue }
            guard job.pending, entries.count < 100 else { continue }
            let id = job.manifest.recordingId, session = job.manifest.sessionId
            guard [id, session].allSatisfy({ value in
                !value.isEmpty && value.utf8.count <= 100 && value.utf8.allSatisfy {
                    (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0) || $0 == 45 || $0 == 95
                }
            }), !entries.contains(where: { $0.captureId == id && $0.sessionId == session }) else { continue }
            let state = paused ? "paused" : id == activeUpload ? "uploading" : "queued"
            entries.append(NativeQueueEntry(captureId: id, sessionId: session, state: state))
        }
        if queueIssue != issue { queueIssue = issue }
        link.uploadQueue = entries
    }

    private func load(_ file: URL) throws -> NativeUploadJob {
        var job = try JSONDecoder().decode(NativeUploadJob.self, from: Data(contentsOf: file))
        if job.receiptVersion != NativeUploadJob.explicitReceiptVersion {
            job.acknowledged.removeAll()
            job.receiptVersion = NativeUploadJob.explicitReceiptVersion
            if job.blocked == nil { job.retryAfter = nil; job.attempts = nil }
            try JSONEncoder().encode(job).write(to: file, options: .atomic)
        }
        return job
    }

    private func save(_ value: NativeUploadJob, to file: URL) throws {
        var merged = value
        if FileManager.default.fileExists(atPath: file.path) {
            let current = try load(file)
            guard current.manifest == merged.manifest else { throw failure("本机上传任务身份冲突，原片保留") }
            for item in current.files {
                if !merged.files.contains(where: { $0.kind == item.kind }) { merged.files.append(item) }
                if merged.files.contains(item), current.acknowledged.contains(item.kind) { merged.acknowledged.insert(item.kind) }
            }
            merged.blocked = current.blocked ?? merged.blocked
        }
        try JSONEncoder().encode(merged).write(to: file, options: .atomic)
    }
}

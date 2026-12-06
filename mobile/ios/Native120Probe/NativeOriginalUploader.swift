import Foundation
import CryptoKit
import Combine

private struct NativeUploadManifest: Codable {
    let recordingId: String, deviceId: String, sessionId: String
    let heatId: String?
    let createdUtc: String
}
private struct NativeUploadFile: Codable {
    let kind: String, name: String, length: Int64, sha256: String
}
private struct NativeUploadJob: Codable {
    let manifest: NativeUploadManifest
    var files: [NativeUploadFile]
    var acknowledged: Set<String>
    var blocked: String?
    var attempts: Int?
    var retryAfter: Date?
}

@MainActor final class NativeOriginalUploader: ObservableObject {
    @Published private(set) var status = "停录后自动同步原片；电脑确认前本机文件保留"
    var paused = false
    private let link: NativeTimyLink
    private let root: URL
    private var timer: Task<Void, Never>?
    private var busy = false
    private var smallPending = false
    init(link: NativeTimyLink, root: URL? = nil) {
        self.link = link
        self.root = root ?? FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0].appendingPathComponent("Native120Runs")
        timer = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 3_000_000_000)
                guard let self, !Task.isCancelled else { return }
                if !self.paused && self.link.connected { await self.retry() }
            }
        }
    }
    func enqueue(_ folder: URL) async {
        do {
            let jobFile = folder.appendingPathComponent("transfer-job.json")
            var job: NativeUploadJob
            if FileManager.default.fileExists(atPath: jobFile.path) { job = try JSONDecoder().decode(NativeUploadJob.self, from: Data(contentsOf: jobFile)) }
            else {
                let archive = try JSONDecoder().decode(NativeAlignmentArchive.self, from: Data(contentsOf: folder.appendingPathComponent("timy-alignment.json")))
                guard !archive.sessionId.isEmpty else { status = "未配对录像保留本机；缺少电脑会话，不能冒认组次上传"; return }
                let date = (try? folder.resourceValues(forKeys: [.creationDateKey]).creationDate) ?? Date()
                job = NativeUploadJob(manifest: NativeUploadManifest(recordingId: folder.lastPathComponent,
                    deviceId: archive.clientDeviceId ?? link.deviceID, sessionId: archive.sessionId, heatId: archive.heatId,
                    createdUtc: ISO8601DateFormatter().string(from: date)), files: [], acknowledged: [])
            }
            guard job.manifest.deviceId == link.deviceID else { status = "原片属于另一客户端身份，本机文件保留"; return }
            let fixed = ["frames.json":"frames", "timy-alignment.json":"alignment", "cadence-report.json":"cadence", "capture-session.json":"session", "recording.mp4":"video"]
            let files = try FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)
            for file in files {
                let kind: String
                if let value = fixed[file.lastPathComponent] { kind = value }
                else if file.lastPathComponent.hasPrefix("manual-review-") && ["json","jpg"].contains(file.pathExtension) {
                    let id = file.deletingPathExtension().lastPathComponent.replacingOccurrences(of: "manual-review-", with: "")
                    kind = (file.pathExtension == "jpg" ? "image-" : "review-") + id
                } else { continue }
                if job.files.contains(where: { $0.kind == kind }) { continue }
                let measured = try await Task.detached(priority: .utility) { () -> (Int64, String) in
                    let input = try FileHandle(forReadingFrom: file); defer { try? input.close() }
                    var hash = SHA256(), length: Int64 = 0
                    while let bytes = try input.read(upToCount: 1_048_576), !bytes.isEmpty { hash.update(data: bytes); length += Int64(bytes.count) }
                    return (length, hash.finalize().map { String(format: "%02x", $0) }.joined())
                }.value
                if measured.0 > 0 { job.files.append(NativeUploadFile(kind: kind, name: file.lastPathComponent, length: measured.0, sha256: measured.1)) }
            }
            try save(job, to: jobFile)
            smallPending = true
            await retry()
        } catch { status = "同步登记待重试：\(error.localizedDescription)；原片保留" }
    }
    func recover() async {
        guard let folders = try? FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil) else { return }
        for folder in folders where FileManager.default.fileExists(atPath: folder.appendingPathComponent("timy-alignment.json").path) {
            await enqueue(folder)
        }
    }
    func retry() async {
        guard !busy, !paused, link.connected else { return }
        busy = true; defer { busy = false }
        guard let folders = try? FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: nil) else { return }
        for largePhase in [false, true] {
        if !largePhase { smallPending = false }
        for folder in folders.sorted(by: { $0.lastPathComponent < $1.lastPathComponent }) {
            let jobFile = folder.appendingPathComponent("transfer-job.json")
            guard FileManager.default.fileExists(atPath: jobFile.path) else { continue }
            do {
                var job = try JSONDecoder().decode(NativeUploadJob.self, from: Data(contentsOf: jobFile))
                if let blocked = job.blocked { status = blocked; continue }
                if let after = job.retryAfter, after > Date() { continue }
                if job.files.allSatisfy({ job.acknowledged.contains($0.kind) }) { continue }
                _ = try await link.request("/api/native/recordings", method: "POST", body: JSONEncoder().encode(job.manifest))
                // Small time/evidence records go first. Raw video never blocks a
                // newer recording; pause after the current 1MiB chunk.
                for file in job.files where (file.kind == "video") == largePhase && !job.acknowledged.contains(file.kind) {
                    guard !paused, link.connected else { status = "新录像优先，原片补传已暂停"; return }
                    let base = "/api/native/recordings/\(job.manifest.recordingId)/\(file.kind)"
                    let checkpoint = try await link.request(base)
                    if let hash = checkpoint["sha256"] as? String, hash != file.sha256 { throw NativeHTTPError(status: 409, message: "原片校验版本冲突，双方文件保留") }
                    var offset = int64(checkpoint["offset"])
                    if checkpoint["complete"] as? Bool != true {
                        guard offset >= 0, offset <= file.length else { throw failure("电脑断点超出本机原片长度") }
                        let input = try FileHandle(forReadingFrom: folder.appendingPathComponent(file.name)); defer { try? input.close() }
                        try input.seek(toOffset: UInt64(offset))
                        while offset < file.length {
                            guard !paused, link.connected else { status = "新录像优先，原片补传已暂停"; return }
                            if file.kind == "video", smallPending { return }
                            guard let bytes = try input.read(upToCount: 1_048_576), !bytes.isEmpty else { throw failure("本机原片被截断，未删除任何文件") }
                            let result = try await link.request(base + "?offset=\(offset)&length=\(file.length)&sha256=\(file.sha256)", method: "POST", body: bytes, contentType: "application/octet-stream")
                            let next = int64(result["offset"])
                            guard next == offset + Int64(bytes.count), next <= file.length else { throw failure("电脑未确认本分片，稍后重新读取断点") }
                            offset = next
                            status = "同步\(file.kind == "video" ? "原片" : "时间记录") \(Int(Double(offset) * 100 / Double(file.length)))% · 本机原文件保留"
                            if offset == file.length && result["complete"] as? Bool != true { throw failure("电脑尚未校验完整文件") }
                        }
                    }
                    job.acknowledged.insert(file.kind)
                    job.attempts = 0; job.retryAfter = nil
                    try save(job, to: jobFile)
                }
                if job.files.allSatisfy({ job.acknowledged.contains($0.kind) }) {
                    status = "本组原片与时间记录已获电脑完整确认；手机原文件继续保留"
                }
            } catch {
                if var job = try? JSONDecoder().decode(NativeUploadJob.self, from: Data(contentsOf: jobFile)) {
                    job.attempts = (job.attempts ?? 0) + 1
                    job.retryAfter = Date().addingTimeInterval(min(60, pow(2, Double(min(job.attempts!, 6)))))
                    if let error = error as? NativeHTTPError, error.status == 409 || error.status == 422 && job.attempts! >= 3 {
                        job.blocked = "同步冲突：\(error.localizedDescription)；本机与电脑文件均保留"
                    }
                    try? save(job, to: jobFile)
                }
                status = "待补传：\(error.localizedDescription)；原片保留"; return
            }
        }
        }
    }
    private func save(_ value: NativeUploadJob, to file: URL) throws {
        var merged = value
        if let current = try? JSONDecoder().decode(NativeUploadJob.self, from: Data(contentsOf: file)) {
            for item in current.files where !merged.files.contains(where: { $0.kind == item.kind }) { merged.files.append(item) }
            merged.acknowledged.formUnion(current.acknowledged)
            if merged.blocked == nil { merged.blocked = current.blocked }
        }
        try JSONEncoder().encode(merged).write(to: file, options: .atomic)
    }
}

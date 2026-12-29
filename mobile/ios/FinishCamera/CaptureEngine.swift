import AVFoundation
import Darwin
import UIKit
import Combine
import VideoToolbox

struct CaptureMode: Identifiable {
    let id: Int
    let device: AVCaptureDevice
    let format: AVCaptureDevice.Format
    let fps: Int
    var dimensions: CMVideoDimensions { CMVideoFormatDescriptionGetDimensions(format.formatDescription) }
    var label: String { "\(dimensions.width)×\(dimensions.height) / \(fps) fps" + (fps < 100 ? " · 低帧率" : "") }
}
struct CaptureRecord {
    let folder: URL, video: URL
    let pts: [Int64], clientTimes: [Int64]
    let verified: Bool, startUs: Int64, endUs: Int64
    let fps: Int, width: Int, height: Int, dropped: Int
    var rotations: [Int] = []
    var finishLines: [Double] = []
    var metadata: [String: Any] {
        ["platform": "ios", "model": UIDevice.current.model, "clockDomain": "coremedia-host-time-us", "framePtsUs": pts,
         "frameClientUs": clientTimes, "cameraMappingVerified": verified, "startClientUs": startUs, "endClientUs": endUs,
         "fps": fps, "width": width, "height": height, "dropped": dropped, "frameRotationDegrees": rotations, "frameFinishLinePositions": finishLines]
    }
    static func load(_ folder: URL) throws -> CaptureRecord {
        let data = try readJSON(folder.appendingPathComponent("frames.json"))
        guard let pts = data["framePtsUs"] as? [NSNumber], let times = data["frameClientUs"] as? [NSNumber], !pts.isEmpty, pts.count == times.count else { throw failure("帧索引无效") }
        return CaptureRecord(folder: folder, video: folder.appendingPathComponent("recording.mp4"), pts: pts.map(\.int64Value), clientTimes: times.map(\.int64Value),
            verified: data["cameraMappingVerified"] as? Bool ?? false, startUs: int64(data["startClientUs"]), endUs: int64(data["endClientUs"]),
            fps: Int(int64(data["fps"])), width: Int(int64(data["width"])), height: Int(int64(data["height"])), dropped: Int(int64(data["dropped"])), rotations: (data["frameRotationDegrees"] as? [NSNumber])?.map(\.intValue) ?? [], finishLines: (data["frameFinishLinePositions"] as? [NSNumber])?.map(\.doubleValue) ?? [])
    }
}

struct CaptureConfiguration {
    let dimensions: CMVideoDimensions
    let minDuration: CMTime, maxDuration: CMTime
    let matched: Bool

    private func rate(_ duration: CMTime) -> String {
        let seconds = CMTimeGetSeconds(duration)
        return seconds.isFinite && seconds > 0 ? String(format: "%.1f fps", 1 / seconds) : "未知"
    }
    var label: String {
        "相机配置回读 \(dimensions.width)×\(dimensions.height) · 帧时长对应 \(rate(maxDuration))–\(rate(minDuration))"
    }
    var metadata: [String: Any] {
        var result: [String: Any] = ["width": dimensions.width, "height": dimensions.height, "matchesRequest": matched]
        if let minUs = MediaFrameIndex.microseconds(minDuration) { result["minFrameDurationUs"] = minUs }
        if let maxUs = MediaFrameIndex.microseconds(maxDuration) { result["maxFrameDurationUs"] = maxUs }
        return result
    }
}

struct CaptureCadence {
    // Provisional windows and tolerance. Revisit with bench and iPhone data.
    static let windowUs: Int64 = 500_000
    static let minimumRateRatio = 0.90
    static let stallUs: Int64 = 1_000_000

    private var windowStart: Int64?
    private var previous: Int64?
    private var intervals = 0
    private(set) var fps: Double?
    private(set) var maximumGapUs: Int64 = 0
    private(set) var lastArrivalUs: Int64?

    mutating func observe(ptsUs: Int64, arrivalUs: Int64) {
        lastArrivalUs = arrivalUs
        if let previous, ptsUs > previous {
            maximumGapUs = max(maximumGapUs, ptsUs - previous)
        } else {
            windowStart = ptsUs; intervals = 0; fps = nil
        }
        previous = ptsUs
        guard let windowStart, ptsUs > windowStart else { return }
        intervals += 1
        let length = ptsUs - windowStart
        if length >= Self.windowUs {
            fps = Double(intervals) * 1_000_000 / Double(length)
            self.windowStart = ptsUs; intervals = 0
        }
    }

    func rate(at now: Int64, since start: Int64) -> Double? {
        now - (lastArrivalUs ?? start) >= Self.stallUs ? 0 : fps
    }

    var metadata: [String: Any] {
        var result: [String: Any] = ["maximumGapUs": maximumGapUs]
        if let fps { result["lastWindowFps"] = fps }
        return result
    }
}

final class CaptureEngine: NSObject, ObservableObject, AVCaptureVideoDataOutputSampleBufferDelegate {
    let session = AVCaptureSession()
    private let queue = DispatchQueue(label: "finish.camera.capture", qos: .userInitiated)
    private var previewEnabled = false
    // Own the sink on the capture queue. No network or encoder waits on this queue.
    typealias PreviewSink = (CVPixelBuffer, Int, Int64) -> Void
    private var previewSink: PreviewSink?
    private var lastPreviewUs: Int64 = 0
    private weak var standbyOutput: AVCaptureVideoDataOutput?
    func setPreviewSink(_ sink: PreviewSink?) {
        queue.async { self.previewSink = sink; self.lastPreviewUs = 0 }
    }
    private var captureGeneration = 0
    private var encoder: NativeVideoEncoder?
    private var pendingEncodes = 0
    private var streamID = "", streamSequence = 0
    private var captureOrientation: AVCaptureVideoOrientation = .portrait
    private var displayOrientation: AVCaptureVideoOrientation = .portrait
    private var rotations: [Int] = []
    private var finishLines: [Double] = []
    private var finishLine = 0.5
    func setFinishLine(_ value: Double) { guard value.isFinite && value >= 0 && value <= 1 else { return }; queue.async { self.finishLine = value } }
    func setDisplayOrientation(_ value: AVCaptureVideoOrientation) { queue.async { self.displayOrientation = value } }
    var onStream: ((Data, Bool) -> Void)?
    func setPreviewEnabled(_ enabled: Bool) { queue.async { self.previewEnabled = enabled } }
    @Published private(set) var recording = false
    private var writing = false, muxFailed = false, pendingStart = false
    private var writer: AVAssetWriter?
    private var input: AVAssetWriterInput?
    private var folder: URL?
    private var mode: CaptureMode?
    private var sourcePTS: [CMTime] = [], captureTimes: [Int64] = []
    private var firstPTS: CMTime?
    private var verified = true
    private var dropped = 0
    private var downstreamReasons: [String: Int] = [:]
    private var peakPending = 0
    private var previewBackoffUntil: Int64 = 0
    private var encoderDelayLimited = false
    private func noteDownstreamDrop(_ reason: String) {
        dropped += 1
        downstreamReasons[reason, default: 0] += 1
        previewBackoffUntil = monoUs() + 2_000_000
    }
    private var cameraDrops = 0
    private var dropReasons: [String: Int] = [:]
    private var firstSourceUs: [Int64] = []
    private var firstArrivalUs: [Int64] = []
    private var firstWriterSetupUs: Int64?
    private var formatIndex: Int?
    private var captureStart: Int64 = 0
    private var captureEnd: Int64 = 0
    private var configuration: CaptureConfiguration?
    private var fingerprint: [String: Any] = [:]
    private var requestedExposureUs: Int64?
    private var minExposureUs: Int64?, maxExposureUs: Int64?
    private var allExposureReadbacksLocked = true

    private static func phoneModelID() -> String? {
        var size = 0
        guard sysctlbyname("hw.machine", nil, &size, nil, 0) == 0, size > 1, size <= 128 else { return nil }
        var model = [CChar](repeating: 0, count: size)
        let result = model.withUnsafeMutableBytes { sysctlbyname("hw.machine", $0.baseAddress, &size, nil, 0) }
        guard result == 0 else { return nil }
        return String(cString: model)
    }

    private func observeCamera(_ mode: CaptureMode, connection: AVCaptureConnection) {
        let device = mode.device, active = device.activeFormat
        if let exposure = MediaFrameIndex.microseconds(device.exposureDuration), exposure > 0 {
            minExposureUs = min(minExposureUs ?? exposure, exposure)
            maxExposureUs = max(maxExposureUs ?? exposure, exposure)
            allExposureReadbacksLocked = allExposureReadbacksLocked && device.exposureMode == .custom &&
                (requestedExposureUs.map { abs(exposure - $0) <= 100 } ?? false)
        } else { allExposureReadbacksLocked = false }
        guard fingerprint["formatId"] == nil else { return }
        let dimensions = CMVideoFormatDescriptionGetDimensions(active.formatDescription)
        let formatIndex = active == mode.format ? self.formatIndex : device.formats.firstIndex { $0 == active }
        if let formatIndex {
            let subtype = CMFormatDescriptionGetMediaSubType(active.formatDescription)
            fingerprint["formatId"] = "\(device.deviceType.rawValue):\(formatIndex):\(subtype):\(dimensions.width)x\(dimensions.height)"
        }
        fingerprint["cameraMode"] = "\(device.deviceType.rawValue):\(device.position.rawValue):\(mode.fps)fps"
        fingerprint["orientation"] = connection.videoOrientation.rawValue
        fingerprint["cropScale"] = Double(connection.videoScaleAndCropFactor * device.videoZoomFactor)
        fingerprint["stabilization"] = String(connection.activeVideoStabilizationMode.rawValue)
        fingerprint["focusMode"] = String(device.focusMode.rawValue)
        fingerprint["lensPosition"] = Double(device.lensPosition)
    }
    private var acquisition = CaptureCadence(), written = CaptureCadence()
    var onConfiguration: ((CaptureConfiguration) -> Void)?
    var onCadence: ((CaptureCadence, CaptureCadence) -> Void)?
    var onStoppingWithError: ((String) -> Void)?
    private var lastCadenceReportUs: Int64 = 0
    private var videoWidth = 0, videoHeight = 0
    var onFirst: ((Int64, CaptureMode, Bool) -> Void)?
    var onStop: ((CaptureRecord) -> Void)?
    var onError: ((String) -> Void)?

    func modes() -> [CaptureMode] {
        let devices = AVCaptureDevice.DiscoverySession(deviceTypes: [.builtInWideAngleCamera], mediaType: .video, position: .back).devices
        var result: [CaptureMode] = []
        for device in devices {
            for format in device.formats {
                let dim = CMVideoFormatDescriptionGetDimensions(format.formatDescription)
                guard dim.width <= 1920 && dim.height <= 1080 && dim.width >= 640 else { continue }
                for fps in [240, 120, 100, 60, 30] where format.videoSupportedFrameRateRanges.contains(where: { $0.minFrameRate <= Double(fps) && $0.maxFrameRate >= Double(fps) }) {
                    if !result.contains(where: { $0.fps == fps && $0.dimensions.width == dim.width && $0.dimensions.height == dim.height }) {
                        result.append(CaptureMode(id: result.count, device: device, format: format, fps: fps))
                    }
                }
            }
        }
        return result.sorted { $0.fps == $1.fps ? $0.dimensions.width * $0.dimensions.height > $1.dimensions.width * $1.dimensions.height : $0.fps > $1.fps }
    }
    // The viewfinder has no file or sample-buffer output. Serialize all transitions
    // with recording so a delayed scene/rotation update cannot stop a take.
    private var standby = false
    func setViewfinder(_ device: AVCaptureDevice?, restart: Bool = false) {
        queue.async {
            guard !self.writing, !self.pendingStart else { return }
            if self.standby {
                if !restart, let input = self.session.inputs.first as? AVCaptureDeviceInput,
                   input.device.uniqueID == device?.uniqueID, self.session.isRunning { return }
                self.session.stopRunning()
                self.standby = false
            }
            guard let device, !self.session.isRunning else { return }
            self.session.beginConfiguration()
            self.session.outputs.forEach { self.session.removeOutput($0) }
            self.session.inputs.forEach { self.session.removeInput($0) }
            guard let input = try? AVCaptureDeviceInput(device: device), self.session.canAddInput(input) else {
                self.session.commitConfiguration()
                return
            }
            self.session.addInput(input)
            if self.session.canSetSessionPreset(.hd1280x720) { self.session.sessionPreset = .hd1280x720 }
            let output = AVCaptureVideoDataOutput()
            output.alwaysDiscardsLateVideoFrames = true
            output.videoSettings = [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange]
            if self.session.canAddOutput(output) {
                self.session.addOutput(output)
                self.standbyOutput = output
                output.setSampleBufferDelegate(self, queue: self.queue)
            }
            self.session.commitConfiguration()
            self.standby = true
            self.session.startRunning()
        }
    }
    func start(folder: URL, mode: CaptureMode, automaticExposure: Bool = false, orientation: AVCaptureVideoOrientation = .portrait,
               pcAppVersion: String? = nil, algorithmVersion: String? = nil,
               approveStart: (@MainActor () -> String?)? = nil) {
        guard !recording else { return }; recording = true
        setViewfinder(nil)
        let build = Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") as? String
        let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String
        let phone = Self.phoneModelID()
        let os = ProcessInfo.processInfo.operatingSystemVersion
        queue.async {
            var configuring = false
            do {
                self.folder = folder; self.mode = mode; self.captureStart = monoUs(); self.captureEnd = 0
                self.captureGeneration += 1; self.streamID = UUID().uuidString; self.streamSequence = 0; self.pendingEncodes = 0
                self.captureOrientation = orientation; self.displayOrientation = orientation; self.rotations = []
                self.finishLines = []
                self.fingerprint = ["iosVersion": "\(os.majorVersion).\(os.minorVersion).\(os.patchVersion)",
                    "encoderMode": "videotoolbox-h264-realtime-no-reordering-assetwriter-passthrough-v1"]
                self.fingerprint["phoneModelId"] = phone
                self.fingerprint["appBuild"] = build.map { "\(version ?? "")+\($0)" }
                self.fingerprint["pcAppVersion"] = pcAppVersion
                self.fingerprint["algorithmVersion"] = algorithmVersion
                self.requestedExposureUs = nil; self.minExposureUs = nil; self.maxExposureUs = nil
                self.allExposureReadbacksLocked = true
                self.configuration = nil; self.acquisition = CaptureCadence(); self.written = CaptureCadence()
                self.lastCadenceReportUs = 0
                self.cameraDrops = 0; self.dropReasons = [:]
                self.peakPending = 0; self.downstreamReasons = [:]
                self.previewBackoffUntil = 0; self.encoderDelayLimited = false
                self.firstSourceUs = []; self.firstArrivalUs = []; self.firstWriterSetupUs = nil
                self.formatIndex = mode.device.formats.firstIndex { $0 == mode.format }
                self.firstPTS = nil; self.input = nil; self.sourcePTS = []; self.captureTimes = []; self.dropped = 0; self.verified = true; self.muxFailed = false
                self.session.beginConfiguration()
                configuring = true
                self.session.inputs.forEach { self.session.removeInput($0) }; self.session.outputs.forEach { self.session.removeOutput($0) }
                self.session.sessionPreset = .inputPriority
                let deviceInput = try AVCaptureDeviceInput(device: mode.device)
                guard self.session.canAddInput(deviceInput) else { throw failure("无法打开后置相机") }
                self.session.addInput(deviceInput)
                try mode.device.lockForConfiguration()
                mode.device.activeFormat = mode.format
                mode.device.activeVideoMinFrameDuration = CMTime(value: 1, timescale: CMTimeScale(mode.fps))
                mode.device.activeVideoMaxFrameDuration = CMTime(value: 1, timescale: CMTimeScale(mode.fps))
                if automaticExposure && mode.device.isExposureModeSupported(.continuousAutoExposure) {
                    // Keep the requested frame period. Let the sensor adapt
                    // shutter duration and gain to the light in the scene.
                    mode.device.exposureMode = .continuousAutoExposure
                } else if mode.device.isExposureModeSupported(.custom) {
                    let target = CMTime(value: 1, timescale: 1_000)
                    let shortest = mode.device.activeFormat.minExposureDuration
                    let formatMaximum = mode.device.activeFormat.maxExposureDuration
                    let frameDuration = mode.device.activeVideoMaxFrameDuration
                    let longest = CMTimeCompare(formatMaximum, frameDuration) <= 0 ? formatMaximum : frameDuration
                    if let lower = MediaFrameIndex.microseconds(shortest),
                       let upper = MediaFrameIndex.microseconds(longest), lower > 0, upper >= lower {
                        let duration = CMTimeCompare(shortest, target) > 0 ? shortest :
                            CMTimeCompare(longest, target) < 0 ? longest : target
                        let iso = max(mode.device.activeFormat.minISO, min(mode.device.iso, mode.device.activeFormat.maxISO))
                        mode.device.setExposureModeCustom(duration: duration, iso: iso, completionHandler: nil)
                        self.requestedExposureUs = MediaFrameIndex.microseconds(duration)
                    }
                }
                mode.device.unlockForConfiguration()
                let output = AVCaptureVideoDataOutput()
                // This output records originals. The first MP4 writer setup may
                // occupy more than one 120 Hz period on this serial queue.
                // Let AVFoundation buffer late frames in its finite pool instead
                // of replacing them with the latest preview frame. Keep the
                // encoder backlog limit and surface any real pool exhaustion.
                output.alwaysDiscardsLateVideoFrames = false
                output.videoSettings = [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange]
                output.setSampleBufferDelegate(self, queue: self.queue)
                guard self.session.canAddOutput(output) else { throw failure("该模式无法输出视频帧") }
                self.session.addOutput(output)
                if let connection = output.connection(with: .video) {
                    if connection.isVideoOrientationSupported { connection.videoOrientation = orientation }
                    if connection.isVideoStabilizationSupported { connection.preferredVideoStabilizationMode = .off }
                }
                self.session.commitConfiguration()
                configuring = false
                self.pendingStart = true
                if let approveStart {
                    DispatchQueue.main.async {
                        let reason = approveStart()
                        self.queue.async { self.startConfiguredSession(folder: folder, mode: mode, blocked: reason) }
                    }
                } else {
                    self.startConfiguredSession(folder: folder, mode: mode, blocked: nil)
                }
            } catch {
                if configuring { self.session.commitConfiguration() }
                self.startFailed("相机启动失败：\(error.localizedDescription)")
            }
        }
    }
    private func startConfiguredSession(folder: URL, mode: CaptureMode, blocked: String?) {
        guard pendingStart else { return }
        pendingStart = false
        if let blocked { startFailed(blocked); return }
        do {
            writer = try AVAssetWriter(url: folder.appendingPathComponent("recording.mp4"), fileType: .mp4)
            // VT setup can exceed the 8.33 ms frame budget. Prepare before
            // capture starts, then verify the real buffer dimensions on delivery.
            let size = mode.dimensions
            let portrait = captureOrientation == .portrait || captureOrientation == .portraitUpsideDown
            videoWidth = Int(portrait ? size.height : size.width)
            videoHeight = Int(portrait ? size.width : size.height)
            encoder = try? NativeVideoEncoder(width: videoWidth, height: videoHeight, fps: mode.fps)
            writing = true; session.startRunning()
            guard session.isRunning else { throw failure("相机会话未能运行") }
            let active = mode.device.activeFormat
            let minimum = mode.device.activeVideoMinFrameDuration, maximum = mode.device.activeVideoMaxFrameDuration
            let requested = CMTime(value: 1, timescale: CMTimeScale(mode.fps))
            let configuration = CaptureConfiguration(dimensions: CMVideoFormatDescriptionGetDimensions(active.formatDescription),
                minDuration: minimum, maxDuration: maximum,
                matched: active == mode.format && CMTimeCompare(minimum, requested) == 0 && CMTimeCompare(maximum, requested) == 0)
            self.configuration = configuration
            DispatchQueue.main.async { self.onConfiguration?(configuration) }
        } catch {
            startFailed("相机启动失败：\(error.localizedDescription)")
        }
    }
    private func startFailed(_ reason: String) {
        writing = false; pendingStart = false; writer = nil; encoder = nil
        DispatchQueue.main.async { self.recording = false; self.onError?(reason) }
    }
    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard CMSampleBufferDataIsReady(sampleBuffer), let image = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        let arrivalUs = monoUs()
        if output === standbyOutput {
            if standby && !writing { offerPreview(image, connection, arrivalUs) }
            return
        }
        guard writing, let mode = mode, let writer = writer else { return }
        observeCamera(mode, connection: connection)
        let pts = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        guard let ptsUs = MediaFrameIndex.microseconds(pts) else { reportFailure("相机帧时间戳无效，已保留原片"); return }
        if firstSourceUs.count < 12 {
            firstSourceUs.append(ptsUs); firstArrivalUs.append(arrivalUs)
        }
        acquisition.observe(ptsUs: ptsUs, arrivalUs: arrivalUs)
        publishCadence(now: arrivalUs)
        var clientUs = arrivalUs
        if let captureClock = session.synchronizationClock {
            let converted = CMSyncConvertTime(pts, from: captureClock, to: CMClockGetHostTimeClock())
            if let convertedUs = MediaFrameIndex.microseconds(converted) {
                clientUs = convertedUs
                if abs(clientUs - monoUs()) > 5_000_000 { verified = false }
            } else { verified = false }
        } else { verified = false }
        if encoder != nil && (videoWidth != CVPixelBufferGetWidth(image) || videoHeight != CVPixelBufferGetHeight(image)) {
            guard pendingEncodes == 0 && firstPTS == nil else {
                reportFailure("录像尺寸发生变化"); return
            }
            encoder = nil
        }
        if encoder == nil {
            videoWidth = CVPixelBufferGetWidth(image); videoHeight = CVPixelBufferGetHeight(image)
            do { encoder = try NativeVideoEncoder(width: videoWidth, height: videoHeight, fps: mode.fps) }
            catch { reportFailure(error.localizedDescription); return }
        }
        guard let encoder else { noteDownstreamDrop("encoderMissing"); return }
        guard pendingEncodes < 24 else { noteDownstreamDrop("queueFull"); return }
        encoderDelayLimited = encoder.frameDelayLimited
        pendingEncodes += 1
        peakPending = max(peakPending, pendingEncodes)
        let generation = captureGeneration, frameTime = clientUs
        let rotation = NativeVideoEncoder.displayRotation(capture: captureOrientation.rawValue, display: displayOrientation.rawValue)
        let line = finishLine
        let code = encoder.encode(image, pts: pts) { [weak self] status, flags, encoded in
                // Never synchronously enter the capture queue: CompleteFrames may
                // wait for this callback during stop. The retained sample is queued
                // before the completion barrier and belongs to this generation only.
                guard let self else { return }
                self.queue.async {
                    guard generation == self.captureGeneration else { return }
                    self.pendingEncodes -= 1
                    guard status == noErr else { self.noteDownstreamDrop("callback:\(status)"); return }
                    guard !flags.contains(.frameDropped) else { self.noteDownstreamDrop("videoToolboxDropped"); return }
                    guard let encoded else { self.noteDownstreamDrop("emptySample"); return }
                    self.appendEncoded(encoded, clientUs: frameTime, mode: mode, writer: writer, rotation: rotation, line: line)
                }
            }
        if code != noErr { pendingEncodes -= 1; noteDownstreamDrop("submit:\(code)") }
        else if pendingEncodes <= 5 { offerPreview(image, connection, arrivalUs) }
    }
    private func offerPreview(_ image: CVPixelBuffer, _ connection: AVCaptureConnection, _ now: Int64) {
        // Leave headroom for the original encoder and USB sync during capture.
        // Only the secondary WebRTC preview is sampled at a lower rate.
        let interval: Int64 = writing ? (now < previewBackoffUntil ? 250_000 : 96_000) : 32_000
        guard let sink = previewSink, now - lastPreviewUs >= interval else { return }
        lastPreviewUs = now
        let degrees = NativeVideoEncoder.displayRotation(capture: connection.videoOrientation.rawValue, display: displayOrientation.rawValue)
        sink(image, degrees, now)
    }
    private func appendEncoded(_ sample: CMSampleBuffer, clientUs: Int64, mode: CaptureMode, writer: AVAssetWriter, rotation: Int, line: Double) {
        guard !muxFailed else { return }
        let pts = CMSampleBufferGetPresentationTimeStamp(sample)
        guard let format = CMSampleBufferGetFormatDescription(sample), CMSampleBufferDataIsReady(sample) else { noteDownstreamDrop("sampleNotReady"); return }
        if firstPTS == nil {
            let setupUs = monoUs()
            let input = AVAssetWriterInput(mediaType: .video, outputSettings: nil, sourceFormatHint: format)
            input.expectsMediaDataInRealTime = true; input.mediaTimeScale = 1_000_000
            guard writer.canAdd(input) else { reportFailure("无法保存压缩原片"); return }
            writer.add(input); self.input = input
            guard writer.startWriting() else { reportFailure(writer.error?.localizedDescription ?? "原片封装启动失败"); return }
            writer.startSession(atSourceTime: pts); firstPTS = pts
            firstWriterSetupUs = monoUs() - setupUs
        }
        guard let input, input.isReadyForMoreMediaData else { noteDownstreamDrop("writerBusy"); reportFailure("原片封装过载，已停止以保留完整帧链；请检查原片"); return }
        guard input.append(sample) else { noteDownstreamDrop("writerAppend"); reportFailure(writer.error?.localizedDescription ?? "原片保存失败"); return }
        if let ptsUs = MediaFrameIndex.microseconds(pts) {
            let now = monoUs()
            written.observe(ptsUs: ptsUs, arrivalUs: now)
            publishCadence(now: now)
        }
        sourcePTS.append(pts); captureTimes.append(clientUs); rotations.append(rotation); finishLines.append(line)
        if captureTimes.count == 1 {
            let valid = verified
            DispatchQueue.main.async { self.onFirst?(clientUs, mode, valid) }
        }
        streamSequence += 1
        guard previewEnabled else { return }
        do {
            let packet = try NativeVideoEncoder.packet(sample, streamID: streamID, sequence: streamSequence, clientUs: clientUs, fps: mode.fps, encoderMode: encoder?.lowLatency == true ? "low-latency-rate-control" : "realtime-compatible", frameClockVerified: verified, rotationDegrees: rotation, finishLine: line)
            onStream?(packet.0, packet.1)
        } catch { /* Local original remains authoritative; monitor reports timeout. */ }
    }
    private func publishCadence(now: Int64) {
        guard let onCadence, now - lastCadenceReportUs >= CaptureCadence.windowUs else { return }
        lastCadenceReportUs = now
        let acquisition = self.acquisition, written = self.written
        DispatchQueue.main.async { onCadence(acquisition, written) }
    }
    func captureOutput(_ output: AVCaptureOutput, didDrop sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        guard writing, output !== standbyOutput else { return }
        dropped += 1; cameraDrops += 1
        let reason = CMGetAttachment(sampleBuffer, key: kCMSampleBufferAttachmentKey_DroppedFrameReason,
                                     attachmentModeOut: nil) as? String ?? "unknown"
        dropReasons[reason, default: 0] += 1
    }
    private func reportFailure(_ text: String) {
        guard !muxFailed else { return }; muxFailed = true; verified = false
        DispatchQueue.main.async {
            if let onStoppingWithError = self.onStoppingWithError { onStoppingWithError(text) }
            else { self.onError?(text) }
        }
        stop()
    }
    func stop() {
        queue.async {
            if self.pendingStart {
                self.startFailed("已停止相机配置；已有文件保留")
                return
            }
            guard self.writing else { return }; self.writing = false; self.captureEnd = monoUs()
            self.session.stopRunning()
            if let encoder = self.encoder {
                encoder.finish(); self.encoder = nil
            }
            // All compression callbacks have enqueued their frames before this
            // barrier, including frames still pending when stop was requested.
            self.queue.async { self.finishOriginal() }
        }
    }
    private func finishOriginal() {
            guard let writer = self.writer, let input = self.input, let folder = self.folder, let mode = self.mode, !self.captureTimes.isEmpty else {
                DispatchQueue.main.async { self.recording = false; self.onError?("没有可判读视频帧，已有文件仍保留") }; return
            }
            input.markAsFinished()
            writer.finishWriting {
                self.queue.async {
                    do {
                        guard writer.status == .completed else { throw writer.error ?? failure("录像结束失败") }
                        let video = folder.appendingPathComponent("recording.mp4")
                        // Persist capture evidence before indexing so a failed index can
                        // be retried without losing the original or claiming zero drops.
                        var evidence: [String: Any] = [
                            "fps": mode.fps, "dropped": self.dropped,
                            "frameClientUs": self.captureTimes,
                            "sourcePtsUs": self.sourcePTS.compactMap { MediaFrameIndex.microseconds($0) },
                            "cameraMappingVerified": self.verified,
                            "startClientUs": self.captureStart, "endClientUs": self.captureEnd,
                            "acquisitionCadence": self.acquisition.metadata, "writtenCadence": self.written.metadata]
                        evidence["startupCapture"] = [
                            "sourcePtsUs": self.firstSourceUs, "arrivalUs": self.firstArrivalUs,
                            "writerSetupUs": self.firstWriterSetupUs ?? -1,
                            "cameraDrops": self.cameraDrops, "cameraDropReasons": self.dropReasons,
                            "downstreamDrops": self.dropped - self.cameraDrops,
                            "downstreamReasons": self.downstreamReasons,
                            "peakPendingEncodes": self.peakPending,
                            "encoderDelayLimited": self.encoderDelayLimited,
                            "thermalStateAtStop": ProcessInfo.processInfo.thermalState.rawValue
                        ] as [String: Any]
                        if let configuration = self.configuration { evidence["cameraConfigurationReadback"] = configuration.metadata }
                        self.fingerprint["exposureMode"] = self.allExposureReadbacksLocked && self.minExposureUs != nil ? "locked" : "measured-unlocked"
                        self.fingerprint["minimumExposureUs"] = self.minExposureUs
                        self.fingerprint["maximumExposureUs"] = self.maxExposureUs
                        evidence["captureFingerprint"] = self.fingerprint
                        try saveJSON(folder.appendingPathComponent("capture-session.json"), evidence)
                        let pts = try MediaFrameIndex.read(video)
                        guard pts.count == self.captureTimes.count, pts.count == self.sourcePTS.count else {
                            throw failure("原片帧数与采集索引不一致；未补造帧时钟，可恢复原片帧率报告")
                        }
                        var valid = self.verified
                        if let first = self.sourcePTS.first, pts.count == self.sourcePTS.count {
                            for (i, source) in self.sourcePTS.enumerated() {
                                guard let relative = MediaFrameIndex.microseconds(CMTimeSubtract(source, first)) else {
                                    throw failure("采集帧时间戳无效，原片已保留")
                                }
                                if abs((pts[i] - pts[0]) - relative) > 500 { valid = false }
                            }
                        }
                        let times = self.captureTimes
                        let record = CaptureRecord(folder: folder, video: video, pts: pts, clientTimes: times, verified: valid,
                            startUs: times[0], endUs: self.captureEnd, fps: mode.fps, width: self.videoWidth, height: self.videoHeight, dropped: self.dropped, rotations: self.rotations, finishLines: self.finishLines)
                        try saveJSON(folder.appendingPathComponent("frames.json"), record.metadata)
                        DispatchQueue.main.async { self.recording = false; self.onStop?(record) }
                    } catch { DispatchQueue.main.async { self.recording = false; self.onError?("原片保留，帧索引失败：\(error.localizedDescription)") } }
                }
            }
    }
}

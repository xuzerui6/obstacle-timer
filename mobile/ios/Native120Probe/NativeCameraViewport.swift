import SwiftUI
import AVFoundation
import UIKit

enum NativeCameraOrientation {
    private static var lastStable: AVCaptureVideoOrientation?
    static var current: AVCaptureVideoOrientation {
        // Physical orientation also works with the iOS portrait lock enabled.
        switch UIDevice.current.orientation {
        case .portrait: lastStable = .portrait
        case .portraitUpsideDown: lastStable = .portraitUpsideDown
        case .landscapeLeft: lastStable = .landscapeRight
        case .landscapeRight: lastStable = .landscapeLeft
        default: break
        }
        if let lastStable { return lastStable }
        let scene = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
            .first { $0.activationState == .foregroundActive }
        return capture(scene?.interfaceOrientation)
    }
    static func rotated(_ image: UIImage, degrees: Int) -> UIImage {
        guard [90,180,270].contains(degrees) else { return image }
        let size = degrees == 180 ? image.size : CGSize(width: image.size.height, height: image.size.width)
        return UIGraphicsImageRenderer(size: size).image { context in
            let cg = context.cgContext; cg.translateBy(x: size.width/2, y: size.height/2); cg.rotate(by: CGFloat(degrees) * .pi / 180)
            image.draw(in: CGRect(x: -image.size.width/2, y: -image.size.height/2, width: image.size.width, height: image.size.height))
        }
    }
    // Interface orientation, not UIDeviceOrientation (whose landscape names are reversed).
    static func capture(_ orientation: UIInterfaceOrientation?) -> AVCaptureVideoOrientation {
        switch orientation {
        case .landscapeLeft: return .landscapeLeft
        case .landscapeRight: return .landscapeRight
        case .portraitUpsideDown: return .portraitUpsideDown
        default: return .portrait
        }
    }
}

struct NativeCameraViewport: View {
    @ObservedObject var model: Native120Model
    @Binding var fullScreen: Bool
    var body: some View {
        ZStack {
            Color.black.accessibilityElement().accessibilityLabel("相机画面区域").accessibilityIdentifier("cameraViewport")
            if let image = model.frameImage, !model.recording {
                GeometryReader { geometry in
                    let scale = min(geometry.size.width / image.size.width, geometry.size.height / image.size.height)
                    let width = image.size.width * scale, height = image.size.height * scale
                    ZStack(alignment: .leading) {
                        Image(uiImage: image).resizable().frame(width: width, height: height)
                        Rectangle().fill(.green).frame(width: 2, height: height).offset(x: width * model.finishLine)
                    }.frame(width: geometry.size.width, height: geometry.size.height)
                }
            } else {
                Native120Preview(session: model.capture.session)
                if !model.recording && !model.preparing {
                    VStack(spacing: 12) {
                        Image(systemName: "camera").font(.largeTitle)
                        Text("相机尚未开启").font(.headline)
                        Text("点击下方“开启相机并录像”").font(.callout)
                    }.foregroundStyle(.white.opacity(0.8)).allowsHitTesting(false)
                }
            }
        }
        .clipShape(RoundedRectangle(cornerRadius: fullScreen ? 0 : 12))
        .overlay(alignment: .top) {
            HStack(alignment: .top) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(model.recording ? "● 录像中 · \(model.elapsed)秒" : model.frameImage == nil ? "相机预览" : "原片判读")
                        .font(.callout.bold()).monospacedDigit()
                    if fullScreen {
                        TimelineView(.animation(minimumInterval: 1.0 / 30, paused: model.layoutPreview)) { _ in
                            Text("Timy3估算 \(Native120Model.deviceText(model.frameImage != nil && !model.recording ? model.alignedTime?.deviceTimeUs : model.link.liveTime()?.deviceTimeUs))")
                                .font(.caption).monospacedDigit()
                        }
                    }
                }.padding(10).background(.black.opacity(0.65), in: RoundedRectangle(cornerRadius: 10))
                Spacer(minLength: 8)
                Button { fullScreen.toggle() } label: {
                    Label(fullScreen ? "退出全屏" : "全屏", systemImage: fullScreen ? "arrow.down.right.and.arrow.up.left" : "arrow.up.left.and.arrow.down.right")
                        .font(.callout.bold()).padding(12)
                }.background(.black.opacity(0.65), in: Capsule())
                    .accessibilityIdentifier("cameraFullscreenToggle")
            }.padding(12).foregroundStyle(.white)
        }
    }
}

private final class Native120PreviewView: UIView {
    override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
    var preview: AVCaptureVideoPreviewLayer { layer as! AVCaptureVideoPreviewLayer }
    private var observer: NSObjectProtocol?
    private var orientationObserver: NSObjectProtocol?
    override init(frame: CGRect) {
        super.init(frame: frame)
        orientationObserver = NotificationCenter.default.addObserver(forName: UIDevice.orientationDidChangeNotification, object: nil, queue: .main) { [weak self] _ in self?.setNeedsLayout() }
        observer = NotificationCenter.default.addObserver(forName: AVCaptureSession.didStartRunningNotification, object: nil, queue: .main) { [weak self] note in
            guard let self, let session = note.object as? AVCaptureSession, session === self.preview.session else { return }
            self.setNeedsLayout()
        }
    }
    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }
    deinit { if let observer { NotificationCenter.default.removeObserver(observer) }; if let orientationObserver { NotificationCenter.default.removeObserver(orientationObserver) } }
    override func didMoveToWindow() { super.didMoveToWindow(); setNeedsLayout() }
    override func layoutSubviews() {
        super.layoutSubviews()
        guard let connection = preview.connection, connection.isVideoOrientationSupported,
              window?.windowScene != nil else { return }
        let direction = NativeCameraOrientation.current
        if connection.videoOrientation != direction { connection.videoOrientation = direction }
    }
}
private struct Native120Preview: UIViewRepresentable {
    let session: AVCaptureSession
    func makeUIView(context: Context) -> Native120PreviewView {
        let view = Native120PreviewView(); view.preview.session = session
        view.preview.videoGravity = .resizeAspect
        return view
    }
    func updateUIView(_ view: Native120PreviewView, context: Context) { view.setNeedsLayout() }
}

#if DEBUG
enum NativeCameraLayoutFixture {
    static func image() -> UIImage {
        UIGraphicsImageRenderer(size: CGSize(width: 360, height: 640)).image { context in
            UIColor.darkGray.setFill(); context.fill(CGRect(x: 0, y: 0, width: 360, height: 640))
            for y in stride(from: 0, to: 640, by: 80) {
                (y % 160 == 0 ? UIColor.systemTeal : UIColor.systemIndigo).setFill()
                context.fill(CGRect(x: 20, y: y, width: 320, height: 60))
            }
            ("布局测试 · 非录像" as NSString).draw(at: CGPoint(x: 50, y: 310), withAttributes: [.foregroundColor: UIColor.white, .font: UIFont.boldSystemFont(ofSize: 22)])
        }
    }
}
#endif

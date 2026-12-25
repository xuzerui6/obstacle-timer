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
                        Rectangle().fill(Color.green.opacity(0.01)).frame(width: 24, height: height)
                            .overlay { Rectangle().fill(.green).frame(width: 2) }
                            .offset(x: width * model.finishLine - 12)
                            .gesture(DragGesture(minimumDistance: 0, coordinateSpace: .named("replayImage")).onChanged { value in
                                model.finishLine = min(1, max(0, value.location.x / width))
                            })
                            .accessibilityLabel("终点参考线").accessibilityIdentifier("replayFinishLine")
                    }.coordinateSpace(name: "replayImage").frame(width: geometry.size.width, height: geometry.size.height)
                }
            } else {
                Native120Preview(model: model, fill: fullScreen, finishLine: $model.finishLine)
                    .clipped()
                if !model.captureInProgress && model.selectedMode == nil && !model.layoutPreview {
                    Text(model.status).padding().foregroundStyle(.white)
                }
            }
        }
        .clipShape(RoundedRectangle(cornerRadius: fullScreen ? 0 : 12))
    }
}

private final class Native120PreviewView: UIView {
    override class var layerClass: AnyClass { AVCaptureVideoPreviewLayer.self }
    var preview: AVCaptureVideoPreviewLayer { layer as! AVCaptureVideoPreviewLayer }
    private var observer: NSObjectProtocol?
    private var orientationObserver: NSObjectProtocol?
    private let line = UIView()
    var linePosition = 0.5 { didSet { setNeedsLayout() } }
    var lineChanged: ((Double) -> Void)?
    override init(frame: CGRect) {
        super.init(frame: frame)
        line.backgroundColor = UIColor(red: 0.65, green: 0.94, blue: 0.18, alpha: 1); line.isUserInteractionEnabled = false; addSubview(line)
        addGestureRecognizer(UIPanGestureRecognizer(target: self, action: #selector(moveLine(_:))))
        orientationObserver = NotificationCenter.default.addObserver(forName: UIDevice.orientationDidChangeNotification, object: nil, queue: .main) { [weak self] _ in self?.setNeedsLayout() }
        observer = NotificationCenter.default.addObserver(forName: AVCaptureSession.didStartRunningNotification, object: nil, queue: .main) { [weak self] note in
            guard let self, let session = note.object as? AVCaptureSession, session === self.preview.session else { return }
            self.setNeedsLayout()
        }
    }
    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }
    deinit { if let observer { NotificationCenter.default.removeObserver(observer) }; if let orientationObserver { NotificationCenter.default.removeObserver(orientationObserver) } }
    override func didMoveToWindow() { super.didMoveToWindow(); setNeedsLayout() }
    @objc private func moveLine(_ gesture: UIPanGestureRecognizer) {
        let rect = preview.layerRectConverted(fromMetadataOutputRect: CGRect(x: 0, y: 0, width: 1, height: 1))
        guard rect.width.isFinite, rect.minX.isFinite, rect.width > 0 else { return }
        let value = min(1, max(0, (gesture.location(in: self).x - rect.minX) / rect.width))
        linePosition = Double(value); lineChanged?(Double(value))
    }
    override func layoutSubviews() {
        super.layoutSubviews()
        if let connection = preview.connection, connection.isVideoOrientationSupported, window?.windowScene != nil {
            let direction = NativeCameraOrientation.current
            if connection.videoOrientation != direction { connection.videoOrientation = direction }
        }
        var rect = preview.layerRectConverted(fromMetadataOutputRect: CGRect(x: 0, y: 0, width: 1, height: 1))
        if !rect.minX.isFinite || !rect.minY.isFinite || !rect.width.isFinite || !rect.height.isFinite || rect.width <= 0 || rect.height <= 0 { rect = bounds }
        line.frame = CGRect(x: rect.minX + rect.width * linePosition - 1, y: rect.minY, width: 2, height: rect.height)
    }
}
private struct Native120Preview: UIViewRepresentable {
    let model: Native120Model
    let fill: Bool
    @Binding var finishLine: Double
    func makeUIView(context: Context) -> Native120PreviewView {
        let view = Native120PreviewView(); view.preview.session = model.capture.session
        model.previewHost = view
        view.preview.videoGravity = fill ? .resizeAspectFill : .resizeAspect; view.linePosition = finishLine; view.lineChanged = { finishLine = $0 }
        return view
    }
    func updateUIView(_ view: Native120PreviewView, context: Context) { view.preview.videoGravity = fill ? .resizeAspectFill : .resizeAspect; view.linePosition = finishLine; view.lineChanged = { finishLine = $0 }; view.setNeedsLayout() }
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

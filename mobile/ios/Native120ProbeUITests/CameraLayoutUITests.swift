import XCTest

final class CameraLayoutUITests: XCTestCase {
    private func wait(_ condition: @escaping () -> Bool, _ description: String) {
        let expectation = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in condition() }, object: nil)
        XCTAssertEqual(XCTWaiter.wait(for: [expectation], timeout: 15), .completed, description)
    }
    private func launchPreview(_ app: XCUIApplication) {
        app.launch()
        // A busy simulator may return from launch before the initial scene has rendered.
        // Wait for the actual image overlay, not merely the app process or its black background.
        let line = app.descendants(matching: .any).matching(identifier: "replayFinishLine").firstMatch
        XCTAssertTrue(line.waitForExistence(timeout: 60), "camera layout fixture did not render")
    }

    private func tapFullscreen(_ button: XCUIElement, in app: XCUIApplication) {
        // During SwiftUI transitions XCTest can try to scroll this fixed overlay into view.
        // Require a real hit target, then tap its current center without an AX scroll action.
        wait({ button.exists && button.isHittable && app.frame.contains(button.frame) },
             "fullscreen control is visible and hittable")
        let target = button.frame
        let origin = app.frame.origin
        app.coordinate(withNormalizedOffset: CGVector(dx: 0, dy: 0))
            .withOffset(CGVector(dx: target.midX - origin.x, dy: target.midY - origin.y)).tap()
    }

    private func screenshot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name; attachment.lifetime = .keepAlways; add(attachment)
    }
    func testPortraitLandscapeAndFullscreenKeepTheSameCameraScreen() {
        continueAfterFailure = false
        XCUIDevice.shared.orientation = .portrait
        let app = XCUIApplication(); app.launchArguments = ["--layout-preview"]; launchPreview(app)
        let preview = app.descendants(matching: .any).matching(identifier: "cameraViewport").firstMatch
        let toggle = app.buttons["cameraFullscreenToggle"]
        let action = app.buttons["primaryCameraAction"]
        XCTAssertTrue(toggle.waitForExistence(timeout: 15)); XCTAssertTrue(preview.exists)
        XCTAssertTrue(action.exists); XCTAssertFalse(action.isEnabled, "layout fixture must not open a camera or claim a 120fps recording")
        XCTAssertTrue(toggle.label.contains("退出全屏"))
        XCTAssertGreaterThan(action.frame.midY, app.frame.midY)
        tapFullscreen(toggle, in: app)
        wait({ toggle.label == "全屏" }, "camera details open")
        let portraitHeight = preview.frame.height
        XCTAssertGreaterThan(portraitHeight, app.frame.height * 0.40)
        screenshot("portrait-adaptive")
        tapFullscreen(toggle, in: app)
        wait({ toggle.label.contains("退出全屏") }, "fullscreen exit remains available")
        wait({ preview.frame.height > portraitHeight + 50 }, "fullscreen expands actual rendered viewport")
        XCTAssertTrue(action.isHittable)
        app.buttons["cameraLineToggle"].tap()
        let deviceTime = app.staticTexts["fullscreenTimyTime"]
        let elapsedTime = app.staticTexts["fullscreenElapsedTime"]
        XCTAssertTrue(deviceTime.exists); XCTAssertTrue(elapsedTime.exists)
        XCTAssertGreaterThanOrEqual(elapsedTime.frame.minY, deviceTime.frame.maxY, "device time and group elapsed must occupy separate lines")
        let reference = app.descendants(matching: .any).matching(identifier: "replayFinishLine").firstMatch
        let lineSlider = app.sliders["fullscreenFinishLinePosition"]
        XCTAssertTrue(lineSlider.waitForExistence(timeout: 5)); XCTAssertTrue(reference.exists)
        let originalLineX = reference.frame.midX
        lineSlider.adjust(toNormalizedSliderPosition: 0.75)
        wait({ reference.frame.midX > originalLineX + 20 }, "finish line moves within fullscreen picture")
        screenshot("portrait-fullscreen")
        XCUIDevice.shared.orientation = .landscapeLeft
        wait({ app.frame.width > app.frame.height && preview.frame.width > preview.frame.height }, "fullscreen rotates into landscape")
        XCTAssertTrue(toggle.isHittable); XCTAssertTrue(action.isHittable)
        XCTAssertGreaterThanOrEqual(elapsedTime.frame.minY, deviceTime.frame.maxY, "landscape time labels remain separated")
        XCTAssertGreaterThan(action.frame.midX, app.frame.midX)
        screenshot("landscape-fullscreen")
        app.buttons["完成"].tap()
        tapFullscreen(toggle, in: app)
        wait({ toggle.label == "全屏" }, "return to regular layout without leaving camera screen")
        wait({ preview.frame.maxX < app.frame.maxX - 200 }, "landscape settings move beside the preview")
        screenshot("landscape-adaptive")
        XCUIDevice.shared.orientation = .landscapeRight
        wait({ toggle.isHittable && action.isHittable }, "opposite landscape direction keeps controls reachable")
        screenshot("landscape-opposite")
        XCUIDevice.shared.orientation = .portrait
        wait({ app.frame.height > app.frame.width && preview.frame.width > app.frame.width * 0.80 }, "portrait restores full-width preview")
        XCTAssertTrue(action.exists); XCTAssertTrue(toggle.exists)
        XCTAssertFalse(action.isEnabled)
        screenshot("portrait-restored")
    }
    func testRecordingGuardAndScanEntryMatchInRegularAndFullscreen() {
        continueAfterFailure = false
        XCUIDevice.shared.orientation = .portrait
        let app = XCUIApplication()
        for waiting in [false, true] {
            app.launchArguments = ["--layout-preview"] + (waiting ? ["--camera-state=waiting"] : [])
            launchPreview(app)
            let state = app.staticTexts["cameraFieldState"]
            let guardReason = app.staticTexts["cameraGuardReason"]
            let action = app.buttons["primaryCameraAction"]
            let scanner = app.buttons["cameraPairEntry"]
            let toggle = app.buttons["cameraFullscreenToggle"]
            XCTAssertTrue(state.waitForExistence(timeout: 15))
            tapFullscreen(toggle, in: app)
            wait({ toggle.label == "全屏" }, "open controls")
            for fullscreen in [false, true] {
                if fullscreen {
                    tapFullscreen(toggle, in: app)
                    wait({ toggle.label.contains("退出全屏") }, "fullscreen stays accessible with the guard active")
                }
                XCTAssertEqual(state.label, waiting ? "已配对，等待同步" : "未配对")
                XCTAssertEqual(guardReason.label, waiting ? "等待有效的Timy3 USB锚点" : "打开电脑0.7.13或更新版本，插入USB线后自动连接")
                XCTAssertTrue(action.exists); XCTAssertFalse(action.isEnabled)
                XCTAssertTrue(scanner.isHittable)
                scanner.tap()
                let scannerPreview = app.buttons["cameraPairScannerPreview"]
                XCTAssertTrue(scannerPreview.waitForExistence(timeout: 5))
                scannerPreview.tap()
                wait({ scanner.isHittable }, "return to the same camera controls")
            }
            app.terminate()
        }
    }

    func testReadyRecordingAndIntermediateStatesKeepOnePrimaryAction() {
        continueAfterFailure = false
        XCUIDevice.shared.orientation = .portrait
        let app = XCUIApplication()
        let fixtures = [
            ("ready", "可录像", "开启相机并录像", true),
            ("configuring", "配置中", "停止配置并保留原片", true),
            ("recording", "录像中 · 实际入片 119.8 fps", "停止录像并检查原片", true),
            ("recording-offline", "录像中 · 实际入片 119.8 fps", "停止录像并检查原片", true),
            ("finishing", "停止封装", "正在封装，请稍候", false)
        ]
        for (fixture, expected, actionLabel, enabled) in fixtures {
            app.launchArguments = ["--layout-preview", "--camera-state=" + fixture]
            launchPreview(app)
            let toggle = app.buttons["cameraFullscreenToggle"]
            let state = app.staticTexts["cameraFieldState"]
            let action = app.buttons["primaryCameraAction"]
            XCTAssertTrue(state.waitForExistence(timeout: 15))
            tapFullscreen(toggle, in: app)
            wait({ toggle.label == "全屏" }, "open controls")
            for fullscreen in [false, true] {
                if fullscreen {
                    tapFullscreen(toggle, in: app)
                    wait({ toggle.label.contains("退出全屏") }, "fullscreen exposes the shared controls")
                }
                XCTAssertEqual(state.label, expected)
                XCTAssertEqual(app.descendants(matching: .any)["cameraOfflineWarning"].exists, fixture == "recording-offline")
                XCTAssertTrue(action.label.contains(actionLabel))
                XCTAssertEqual(action.isEnabled, enabled)
                XCTAssertEqual(app.buttons["cameraPairEntry"].exists, fixture == "ready")
                XCTAssertFalse(app.staticTexts["cameraGuardReason"].exists)
            }
            app.terminate()
        }
    }


    func testSavedShowsReceiptAndNextWithoutShutter() {
        let app = XCUIApplication()
        app.launchArguments = ["--layout-preview", "--camera-state=saved"]
        launchPreview(app)
        for orientation in [UIDeviceOrientation.portrait, .landscapeRight] {
            XCUIDevice.shared.orientation = orientation
            wait({ app.buttons["cameraNext"].isHittable }, "next take reachable")
            XCTAssertTrue(app.staticTexts["cameraReceipt"].label.contains("5/5"))
            XCTAssertFalse(app.buttons["primaryCameraAction"].exists)
            screenshot(orientation == .portrait ? "portrait-saved" : "landscape-saved")
        }
    }

    func testColdStartWithoutFramesOffersRetryWithoutOpeningRecording() {
        let app = XCUIApplication()
        app.launchArguments = ["--layout-preview", "--camera-state=preview-stalled"]
        launchPreview(app)
        let retry = app.buttons["retryViewfinder"]
        XCTAssertTrue(retry.waitForExistence(timeout: 10))
        XCTAssertFalse(app.buttons["primaryCameraAction"].isEnabled)
        retry.tap()
        XCTAssertTrue(retry.waitForExistence(timeout: 10))
        XCTAssertFalse(app.buttons["primaryCameraAction"].isEnabled)
    }
}

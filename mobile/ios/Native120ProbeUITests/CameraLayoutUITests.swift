import XCTest

final class CameraLayoutUITests: XCTestCase {
    private func wait(_ condition: @escaping () -> Bool, _ description: String) {
        let expectation = XCTNSPredicateExpectation(predicate: NSPredicate { _, _ in condition() }, object: nil)
        XCTAssertEqual(XCTWaiter.wait(for: [expectation], timeout: 15), .completed, description)
    }
    private func screenshot(_ name: String) {
        let attachment = XCTAttachment(screenshot: XCUIScreen.main.screenshot())
        attachment.name = name; attachment.lifetime = .keepAlways; add(attachment)
    }
    func testPortraitLandscapeAndFullscreenKeepTheSameCameraScreen() {
        continueAfterFailure = false
        XCUIDevice.shared.orientation = .portrait
        let app = XCUIApplication(); app.launchArguments = ["--layout-preview"]; app.launch()
        let preview = app.descendants(matching: .any).matching(identifier: "cameraViewport").firstMatch
        let toggle = app.buttons["cameraFullscreenToggle"]
        let action = app.buttons["primaryCameraAction"]
        XCTAssertTrue(toggle.waitForExistence(timeout: 15)); XCTAssertTrue(preview.exists)
        XCTAssertTrue(action.exists); XCTAssertFalse(action.isEnabled, "layout fixture must not open a camera or claim a 120fps recording")
        let portraitHeight = preview.frame.height
        XCTAssertGreaterThan(portraitHeight, app.frame.height * 0.40)
        screenshot("portrait-adaptive")
        toggle.tap()
        wait({ toggle.label.contains("退出全屏") }, "fullscreen exit remains available")
        wait({ preview.frame.height > portraitHeight + 50 }, "fullscreen expands actual rendered viewport")
        XCTAssertTrue(action.isHittable)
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
        screenshot("landscape-fullscreen")
        toggle.tap()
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
}

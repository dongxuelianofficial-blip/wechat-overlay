import CoreGraphics
import XCTest
@testable import OverlayModel

final class AnchorsTests: XCTestCase {
    func testWidgetsTranslateWithWindow() {
        let oldWindow = CGRect(x: 90, y: 100, width: 760, height: 540)
        let newWindow = oldWindow.offsetBy(dx: -120, dy: 220)
        let center = CGPoint(x: 280, y: 156)
        for widget in Widget.allCases {
            let anchor = Anchor(widget: widget, center: center, window: oldWindow)
            XCTAssertEqual(anchor.center(in: newWindow), CGPoint(x: 160, y: 376))
        }
    }

    func testWindowResizeUsesEachWidgetsNearbyEdges() {
        let oldWindow = CGRect(x: 0, y: 0, width: 600, height: 400)
        let widerAndTaller = CGRect(x: 0, y: 0, width: 800, height: 500)
        let point = CGPoint(x: 555, y: 360)
        XCTAssertEqual(Anchor(widget: .leftMic, center: point, window: oldWindow).center(in: widerAndTaller), point)
        XCTAssertEqual(Anchor(widget: .rightMic, center: point, window: oldWindow).center(in: widerAndTaller),
                       CGPoint(x: 755, y: 360))
        XCTAssertEqual(Anchor(widget: .theme, center: point, window: oldWindow).center(in: widerAndTaller),
                       CGPoint(x: 755, y: 460))
    }

    func testUpperLeftAccessibilityCoordinatesCanCrossMonitors() {
        let bounds = CGRect(x: -400, y: -100, width: 350, height: 128)
        XCTAssertEqual(Coordinates.appKitRect(bounds, primaryTop: 950),
                       CGRect(x: -400, y: 922, width: 350, height: 128))
    }
}

import CoreGraphics
import Foundation

public enum Widget: Int, CaseIterable, Codable, Hashable {
    case leftMic, rightMic, theme
}

public struct Anchor: Codable, Equatable {
    public let right: Bool
    public let top: Bool
    public let x: CGFloat
    public let y: CGFloat

    public init(right: Bool, top: Bool, x: CGFloat, y: CGFloat) {
        self.right = right
        self.top = top
        self.x = x
        self.y = y
    }

    public init(widget: Widget, center: CGPoint, window: CGRect) {
        self.init(
            right: widget != .leftMic,
            top: widget == .theme,
            x: widget == .leftMic ? center.x - window.minX : window.maxX - center.x,
            y: widget == .theme ? window.maxY - center.y : center.y - window.minY
        )
    }

    public func center(in window: CGRect) -> CGPoint {
        CGPoint(x: right ? window.maxX - x : window.minX + x,
                y: top ? window.maxY - y : window.minY + y)
    }

    public func frame(in window: CGRect, size: CGSize) -> CGRect {
        let center = center(in: window)
        return CGRect(x: center.x - size.width / 2,
                      y: center.y - size.height / 2,
                      width: size.width, height: size.height)
    }
}

public enum Coordinates {
    /// AX uses a top-left origin at the primary screen. AppKit uses bottom-left.
    public static func appKitRect(_ bounds: CGRect, primaryTop: CGFloat) -> CGRect {
        CGRect(x: bounds.minX, y: primaryTop - bounds.maxY, width: bounds.width, height: bounds.height)
    }
}

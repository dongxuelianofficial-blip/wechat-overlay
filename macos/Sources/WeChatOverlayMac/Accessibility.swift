import AppKit
import ApplicationServices
import OverlayModel

enum AX {
    static let trusted = { AXIsProcessTrusted() }

    static func askForTrust() {
        let option = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true]
        _ = AXIsProcessTrustedWithOptions(option as CFDictionary)
    }

    static func attribute(_ node: AXUIElement, _ key: String) -> CFTypeRef? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(node, key as CFString, &value) == .success else { return nil }
        return value
    }

    static func element(_ value: CFTypeRef?) -> AXUIElement? {
        guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return unsafeBitCast(value, to: AXUIElement.self)
    }

    static func element(_ node: AXUIElement, _ key: String) -> AXUIElement? {
        element(attribute(node, key))
    }

    static func elements(_ node: AXUIElement, _ key: String) -> [AXUIElement] {
        guard let children = attribute(node, key) as? [AnyObject] else { return [] }
        return children.compactMap { element($0) }
    }

    static func string(_ node: AXUIElement, _ key: String) -> String? {
        attribute(node, key) as? String
    }

    static func bool(_ node: AXUIElement, _ key: String) -> Bool {
        (attribute(node, key) as? NSNumber)?.boolValue ?? false
    }

    static func press(_ node: AXUIElement) -> Bool {
        AXUIElementPerformAction(node, kAXPressAction as CFString) == .success
    }

    static func frame(_ node: AXUIElement, top: CGFloat, checkMinimized: Bool = false) -> CGRect? {
        var values: CFArray?
        let keys = [kAXPositionAttribute, kAXSizeAttribute, kAXMinimizedAttribute] as CFArray
        let error = AXUIElementCopyMultipleAttributeValues(node, keys, AXCopyMultipleAttributeOptions(rawValue: 0), &values)
        guard error == .success, let found = values as? [AnyObject], found.count >= 2 else { return nil }
        if checkMinimized && found.count > 2 && ((found[2] as? NSNumber)?.boolValue ?? false) { return nil }
        guard CFGetTypeID(found[0]) == AXValueGetTypeID(), CFGetTypeID(found[1]) == AXValueGetTypeID() else {
            return nil
        }
        let position = unsafeBitCast(found[0], to: AXValue.self)
        let dimension = unsafeBitCast(found[1], to: AXValue.self)
        var origin = CGPoint.zero, size = CGSize.zero
        guard AXValueGetValue(position, .cgPoint, &origin), AXValueGetValue(dimension, .cgSize, &size),
              origin.x.isFinite, origin.y.isFinite, size.width.isFinite, size.height.isFinite,
              size.width > 0, size.height > 0 else { return nil }
        return Coordinates.appKitRect(CGRect(origin: origin, size: size), primaryTop: top)
    }

    static func role(_ node: AXUIElement) -> String {
        string(node, kAXRoleAttribute) ?? ""
    }

    static func names(_ node: AXUIElement) -> Set<String> {
        Set([kAXTitleAttribute, kAXDescriptionAttribute, kAXHelpAttribute]
            .compactMap { string(node, $0) }.map(normalize))
    }

    static func normalize(_ string: String) -> String {
        string.trimmingCharacters(in: CharacterSet.whitespacesAndNewlines.union(CharacterSet(charactersIn: "…:：.")))
            .lowercased()
    }

    struct Node {
        let element: AXUIElement
        let role: String

        func named(_ candidates: Set<String>) -> Bool { !AX.names(element).isDisjoint(with: candidates) }
    }

    static func walk(_ root: AXUIElement, limit: Int = 160, seconds: TimeInterval = 0.09) -> [Node] {
        let deadline = ProcessInfo.processInfo.systemUptime + seconds
        let leafRoles: Set<String> = [kAXTextAreaRole, kAXTextFieldRole, kAXStaticTextRole, kAXTableRole, kAXOutlineRole, kAXListRole]
        var pending = [root]
        var index = 0
        var nodes: [Node] = []
        while index < pending.count && index < limit &&
                ProcessInfo.processInfo.systemUptime < deadline {
            let item = pending[index]
            index += 1
            let role = role(item)
            nodes.append(Node(element: item, role: role))
            if !leafRoles.contains(role) && pending.count < limit {
                pending.append(contentsOf: elements(item, kAXChildrenAttribute).prefix(limit - pending.count))
            }
        }
        return nodes
    }
}

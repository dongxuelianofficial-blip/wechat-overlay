import AppKit
import ApplicationServices

enum AppearanceMode: String {
    case light, dark, system

    private var names: Set<String> {
        switch self {
        case .light: return ["浅色", "浅色模式", "明亮", "light", "light mode"]
        case .dark: return ["深色", "深色模式", "黑暗", "dark", "dark mode"]
        case .system: return ["跟随系统", "跟随系统设置", "系统", "system", "follow system", "same as system"]
        }
    }

    static func read(_ names: Set<String>) -> Self? {
        let modes: [AppearanceMode] = [.light, .dark, .system]
        return modes.first { !$0.names.isDisjoint(with: names) }
    }

    @MainActor var actual: Self {
        guard self == .system else { return self }
        return NSApp.effectiveAppearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? .dark : .light
    }
}

@MainActor
final class NativeAppearance {
    private static let settingsNames: Set<String> = ["设置", "偏好设置", "settings", "preferences", "微信设置", "wechat settings"]
    private static let generalNames: Set<String> = ["通用", "通用设置", "general"]
    private static let appearanceNames: Set<String> = ["外观", "外观模式", "appearance", "appearance mode", "显示模式"]
    private static let appNames: Set<String> = ["微信", "wechat", "weixin"]

    private(set) var busy = false

    func openSettings(_ app: NSRunningApplication) -> Bool {
        guard AX.trusted(), !app.isTerminated else { return false }
        let root = AXUIElementCreateApplication(app.processIdentifier)
        if Self.settings(in: root) != nil { return true }

        app.activate(options: [.activateIgnoringOtherApps])
        guard let menuBar = AX.element(root, kAXMenuBarAttribute) else { return false }
        let appMenu = AX.elements(menuBar, kAXChildrenAttribute).first {
            !AX.names($0).isDisjoint(with: Self.appNames)
        }
        guard let appMenu else { return false }
        // Native menus may expose children only after being opened.
        if Self.pressSettings(in: appMenu) { return true }
        guard AX.press(appMenu) else { return false }
        if Self.pressSettings(in: appMenu) { return true }
        _ = AXUIElementPerformAction(appMenu, kAXCancelAction as CFString)
        return false
    }

    func toggle(_ app: NSRunningApplication, completion: @escaping (AppearanceMode?, String?) -> Void) {
        guard !busy else { return }
        guard AX.trusted(), !app.isTerminated else {
            completion(nil, "请先为浮层允许辅助功能，并打开微信。")
            return
        }

        busy = true
        let root = AXUIElementCreateApplication(app.processIdentifier)
        let previousSettings = Self.settings(in: root)
        if previousSettings == nil && !openSettings(app) {
            busy = false
            completion(nil, "无法从辅助功能识别微信设置。请在微信的“设置 → 通用 → 外观”中手动切换。")
            return
        }

        waitForSettings(root, tries: 9) { [weak self] settings in
            guard let self else { return }
            guard let settings else {
                self.finish(nil, "微信设置窗口未出现或未向辅助功能公开。", close: nil, completion)
                return
            }
            let close = previousSettings == nil ? settings : nil

            if Self.controls(in: settings) != nil {
                self.change(root: root, settings: settings, close: close, completion: completion)
                return
            }

            let choices = AX.walk(settings).filter {
                [kAXButtonRole, kAXRadioButtonRole, kAXCheckBoxRole, "AXTab"].contains($0.role)
                    && $0.named(Self.generalNames)
            }
            guard choices.count == 1, AX.press(choices[0].element) else {
                self.finish(nil, "微信未公开可识别的通用外观控件。", close: close, completion)
                return
            }
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.12) {
                self.change(root: root, settings: settings, close: close, completion: completion)
            }
        }
    }

    private struct ThemeControl {
        var current: AppearanceMode
        var choices: [AX.Node]
        var popUp: AXUIElement?
    }

    private static func controls(in settings: AXUIElement) -> ThemeControl? {
        let nodes = AX.walk(settings)
        let labels = nodes.filter { node in
            node.role == kAXStaticTextRole &&
            !words(node).isDisjoint(with: appearanceNames)
        }
        guard labels.count == 1, let screenTop = NSScreen.screens.first?.frame.maxY,
              let row = AX.frame(labels[0].element, top: screenTop) else { return nil }

        let nearby = nodes.filter { node in
            guard [kAXPopUpButtonRole, kAXComboBoxRole, kAXRadioButtonRole, kAXButtonRole].contains(node.role),
                  let position = AX.frame(node.element, top: screenTop) else { return false }
            return abs(position.midY - row.midY) < 31 && position.minX >= row.minX
        }
        let popUps = nearby.filter { [kAXPopUpButtonRole, kAXComboBoxRole].contains($0.role) }
        if popUps.count == 1, let mode = AppearanceMode.read(words(popUps[0])) {
            return ThemeControl(current: mode, choices: [], popUp: popUps[0].element)
        }

        let buttons = nearby.filter { node in
            [kAXButtonRole, kAXRadioButtonRole].contains(node.role) && AppearanceMode.read(words(node)) != nil
        }
        let selected = buttons.filter {
            AX.bool($0.element, kAXSelectedAttribute) || AX.bool($0.element, kAXValueAttribute)
        }
        if selected.count == 1, let mode = AppearanceMode.read(words(selected[0])) {
            return ThemeControl(current: mode, choices: buttons, popUp: nil)
        }
        return nil
    }

    private func change(root: AXUIElement, settings: AXUIElement, close: AXUIElement?,
                        completion: @escaping (AppearanceMode?, String?) -> Void) {
        guard let control = Self.controls(in: settings) else {
            finish(nil, "微信未公开可识别的外观控件。", close: close, completion)
            return
        }
        let target: AppearanceMode = control.current.actual == .dark ? .light : .dark
        if let popUp = control.popUp {
            guard AX.press(popUp) else {
                finish(nil, "微信的外观下拉未响应。", close: close, completion)
                return
            }
            pick(target, in: popUp, root: root, settings: settings, close: close, tries: 6, completion: completion)
            return
        }
        let choices = control.choices.filter { AppearanceMode.read(Self.words($0)) == target }
        guard choices.count == 1, AX.press(choices[0].element) else {
            finish(nil, "微信没有公开唯一的浅色或深色选项。", close: close, completion)
            return
        }
        verify(target, settings: settings, close: close, tries: 8, completion: completion)
    }

    private func pick(_ target: AppearanceMode, in popUp: AXUIElement, root: AXUIElement, settings: AXUIElement,
                      close: AXUIElement?, tries: Int, completion: @escaping (AppearanceMode?, String?) -> Void) {
        let menus = AX.elements(popUp, kAXChildrenAttribute).filter { AX.role($0) == kAXMenuRole }
        let nodes = (menus.isEmpty ? AX.walk(popUp, limit: 35) : menus.flatMap { AX.walk($0, limit: 35) })
        let options = nodes.filter { $0.role == kAXMenuItemRole && AppearanceMode.read(Self.words($0)) == target }
        if options.count == 1 && AX.press(options[0].element) {
            verify(target, settings: settings, close: close, tries: 8, completion: completion)
            return
        }
        if tries > 0, AX.role(root) == kAXApplicationRole {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) {
                self.pick(target, in: popUp, root: root, settings: settings,
                          close: close, tries: tries - 1, completion: completion)
            }
        } else {
            _ = AXUIElementPerformAction(popUp, kAXCancelAction as CFString)
            finish(nil, "微信的下拉菜单未公开可识别的目标选项。", close: close, completion)
        }
    }

    private func verify(_ target: AppearanceMode, settings: AXUIElement, close: AXUIElement?,
                        tries: Int, completion: @escaping (AppearanceMode?, String?) -> Void) {
        if Self.controls(in: settings)?.current == target {
            finish(target, nil, close: close, completion)
        } else if tries > 0 {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.12) {
                self.verify(target, settings: settings, close: close, tries: tries - 1, completion: completion)
            }
        } else {
            finish(nil, "微信没有回读新的外观。请在微信设置中确认。", close: close, completion)
        }
    }

    private func waitForSettings(_ root: AXUIElement, tries: Int, completion: @escaping (AXUIElement?) -> Void) {
        if let settings = Self.settings(in: root) {
            completion(settings)
        } else if tries > 0 {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.13) {
                self.waitForSettings(root, tries: tries - 1, completion: completion)
            }
        } else {
            completion(nil)
        }
    }

    private func finish(_ mode: AppearanceMode?, _ error: String?, close: AXUIElement?,
                        _ completion: (AppearanceMode?, String?) -> Void) {
        if let close, let button = AX.element(close, kAXCloseButtonAttribute) {
            _ = AX.press(button)
        }
        busy = false
        completion(mode, error)
    }

    private static func settings(in root: AXUIElement) -> AXUIElement? {
        AX.elements(root, kAXWindowsAttribute).first {
            AX.role($0) == kAXWindowRole && !AX.names($0).isDisjoint(with: settingsNames)
        }
    }

    private static func pressSettings(in menu: AXUIElement) -> Bool {
        let targets = AX.walk(menu, limit: 35).filter { $0.role == kAXMenuItemRole && $0.named(settingsNames) }
        return targets.count == 1 && AX.press(targets[0].element)
    }

    private static func words(_ node: AX.Node) -> Set<String> {
        var result = AX.names(node.element)
        if let value = AX.string(node.element, kAXValueAttribute) { result.insert(AX.normalize(value)) }
        return result
    }
}

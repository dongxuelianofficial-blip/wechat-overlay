import AppKit
import ApplicationServices
import CoreAudio
import OverlayModel

private let symbolSize = CGSize(width: 22, height: 23)

private extension Widget {
    var label: String {
        switch self {
        case .leftMic: return "左侧麦克风"
        case .rightMic: return "右侧麦克风"
        case .theme: return "日夜切换"
        }
    }
}

private final class FloatingButton: NSPanel {
    let button: NSButton
    private let widget: Widget
    private var darkStyle: Bool?

    init(widget: Widget, target: AnyObject, action: Selector) {
        self.widget = widget
        let image = NSImage(systemSymbolName: widget == .theme ? "sun.max" : "chevron.down",
                            accessibilityDescription: widget.label) ?? NSImage(size: symbolSize)
        button = NSButton(image: image, target: target, action: action)
        super.init(contentRect: CGRect(origin: .zero, size: symbolSize),
                   styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        isReleasedWhenClosed = false
        isOpaque = false
        backgroundColor = .clear
        hasShadow = false
        level = .floating
        hidesOnDeactivate = false
        collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
        isFloatingPanel = true
        becomesKeyOnlyIfNeeded = true
        isMovable = false
        animationBehavior = .none
        button.isBordered = false
        button.controlSize = .small
        button.setAccessibilityLabel(widget.label)
        button.toolTip = widget == .theme ? "切换微信日夜模式" : "选择 Mac 系统默认麦克风"
        button.wantsLayer = true
        button.layer?.cornerRadius = 6
        button.layer?.borderWidth = 1
        contentView = button
    }

    func appear(at frame: CGRect, mode: AppearanceMode) {
        if self.frame != frame { setFrame(frame, display: false, animate: false) }
        let dark = mode.actual == .dark
        if dark != darkStyle {
            darkStyle = dark
            button.layer?.backgroundColor = (dark ?
                NSColor(calibratedWhite: 0.18, alpha: 0.91) : NSColor(calibratedWhite: 0.97, alpha: 0.94)).cgColor
            button.layer?.borderColor = (dark ?
                NSColor(calibratedWhite: 0.36, alpha: 0.8) : NSColor(calibratedWhite: 0.80, alpha: 0.9)).cgColor
            button.contentTintColor = dark ? .white : .darkGray
            if widget == .theme {
                button.image = NSImage(systemSymbolName: dark ? "moon" : "sun.max",
                                       accessibilityDescription: "切换微信日夜模式")
            }
        }
        if !isVisible { orderFrontRegardless() }
    }
}

@MainActor
private final class FloatingInputMenuTracking: NSObject, NSMenuDelegate {
    private weak var trackedMenu: NSMenu?
    private var mouseMonitor: Any?

    func menuWillOpen(_ menu: NSMenu) {
        stopTracking()
        trackedMenu = menu
        let buttons: NSEvent.EventTypeMask = [.leftMouseDown, .rightMouseDown, .otherMouseDown]
        // AppKit handles events dispatched inside this process, including native item selection.
        // The global monitor receives only clicks delivered to other apps, on the main thread.
        mouseMonitor = NSEvent.addGlobalMonitorForEvents(matching: buttons) { [weak self, weak menu] _ in
            guard let self, let menu, self.trackedMenu === menu else { return }
            self.stopTracking()
            menu.cancelTrackingWithoutAnimation()
        }
    }

    func menuDidClose(_ menu: NSMenu) {
        if trackedMenu === menu { stopTracking() }
    }

    func stopTracking() {
        if let mouseMonitor { NSEvent.removeMonitor(mouseMonitor) }
        mouseMonitor = nil
        trackedMenu = nil
    }
}
private final class CalibrationView: NSView {
    var hint = "" { didSet { needsDisplay = true } }
    var clicked: ((CGPoint) -> Void)?

    override func draw(_ dirtyRect: NSRect) {
        super.draw(dirtyRect)
        NSColor.black.withAlphaComponent(0.09).setFill()
        NSBezierPath(rect: bounds).fill()
        NSColor.systemGreen.withAlphaComponent(0.9).setStroke()
        let outline = NSBezierPath(roundedRect: bounds.insetBy(dx: 2, dy: 2), xRadius: 8, yRadius: 8)
        outline.lineWidth = 2
        outline.stroke()
        let background = NSRect(x: bounds.minX + 12, y: bounds.maxY - 83, width: bounds.width - 24, height: 42)
        NSColor(calibratedWhite: 0.08, alpha: 0.89).setFill()
        NSBezierPath(roundedRect: background, xRadius: 8, yRadius: 8).fill()
        let text: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: 13, weight: .medium),
            .foregroundColor: NSColor.white
        ]
        hint.draw(in: background.insetBy(dx: 12, dy: 10), withAttributes: text)
    }

    override func mouseDown(with event: NSEvent) {
        guard let window else { return }
        clicked?(window.convertToScreen(CGRect(origin: event.locationInWindow, size: .zero)).origin)
    }
}

@MainActor
final class OverlayApp: NSObject, NSApplicationDelegate, NSMenuDelegate {
    private let defaults = UserDefaults.standard
    private let anchorKey = "widgetAnchors.v1"
    private let appearance = NativeAppearance()
    private let inputMenuTracking = FloatingInputMenuTracking()
    private var statusItem: NSStatusItem?
    private var tracker: WindowTracker?
    private var buttons: [Widget: FloatingButton] = [:]
    private var userAnchors: [Widget: Anchor] = [:]
    private var automaticAnchors: [Widget: Anchor] = [:]
    private var lastAnchorScan = Date.distantPast
    private var wechat: NSRunningApplication?
    private var wechatWindow: AXUIElement?
    private var usableWindow = false
    private var wechatFrame: CGRect?
    private var knownMode: AppearanceMode?
    private var calibrationPanel: NSPanel?
    private var calibration: [Widget: Anchor] = [:]
    private var calibrationTimeout: DispatchWorkItem?
    private var ignoreMouseMenu = false
    private var notificationLine = ""

    func applicationDidFinishLaunching(_ notification: Notification) {
        for widget in Widget.allCases {
            let action = widget == .theme ? #selector(toggleAppearance) : #selector(showInputOptions(_:))
            buttons[widget] = FloatingButton(widget: widget, target: self, action: action)
        }

        let status = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = status.button {
            button.image = NSImage(systemSymbolName: "rectangle.on.rectangle",
                                   accessibilityDescription: "微信浮层")
            button.toolTip = "微信浮层"
        }
        let menu = NSMenu()
        menu.delegate = self
        status.menu = menu
        statusItem = status
        if let data = defaults.data(forKey: anchorKey),
           let saved = try? JSONDecoder().decode([Widget: Anchor].self, from: data) {
            userAnchors = saved
        }

        let tracker = WindowTracker { [weak self] app, window, frame, changed in
            self?.windowChanged(app: app, window: window, frame: frame, changed: changed)
        }
        self.tracker = tracker
        tracker.start()
        if !AX.trusted() {
            // Apple displays its own permission dialog. Never change the permission programmatically.
            AX.askForTrust()
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        cancelCalibration()
        tracker?.stop()
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        if !AX.trusted() {
            menu.addItem(line("请先允许辅助功能"))
            menu.addItem(item("打开辅助功能授权", #selector(requestAccessibility)))
        } else if WindowTracker.runningWeChat() == nil {
            menu.addItem(line("等待微信启动"))
        }
        if !notificationLine.isEmpty { menu.addItem(line(notificationLine)) }

        let inputs = NSMenuItem(title: "Mac 系统默认麦克风", action: nil, keyEquivalent: "")
        inputs.submenu = makeInputMenu()
        menu.addItem(inputs)
        menu.addItem(item("切换微信日夜模式", #selector(toggleAppearance)))
        menu.addItem(item("打开微信设置", #selector(openWeChatSettings)))
        menu.addItem(.separator())

        if calibrationPanel != nil {
            menu.addItem(item("取消按钮定位", #selector(cancelCalibration)))
        } else {
            menu.addItem(item("校准三个按钮的位置…", #selector(beginCalibration)))
        }
        if !userAnchors.isEmpty { menu.addItem(item("恢复自动定位", #selector(resetCalibration))) }
        menu.addItem(.separator())
        menu.addItem(item("退出微信浮层", #selector(quit), key: "q"))
    }

    private func line(_ title: String) -> NSMenuItem {
        let row = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        row.isEnabled = false
        return row
    }

    private func item(_ title: String, _ action: Selector, key: String = "") -> NSMenuItem {
        let row = NSMenuItem(title: title, action: action, keyEquivalent: key)
        row.target = self
        return row
    }

    @objc private func quit() { NSApp.terminate(nil) }

    @objc private func requestAccessibility() {
        AX.askForTrust()
        if let location = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(location)
        }
    }

    private func windowChanged(app: NSRunningApplication?, window: AXUIElement?, frame: CGRect?, changed: Bool) {
        wechat = app
        wechatWindow = window
        if changed {
            automaticAnchors.removeAll()
            lastAnchorScan = .distantPast
            let title = window.map { AX.normalize(AX.string($0, kAXTitleAttribute) ?? "") } ?? ""
            let subrole = window.flatMap { AX.string($0, kAXSubroleAttribute) } ?? ""
            usableWindow = window != nil &&
                !["设置", "偏好设置", "微信设置", "preferences", "settings", "wechat settings"].contains(title) &&
                !["AXDialog", "AXFloatingWindow", "AXSystemDialog"].contains(subrole)
        }
        wechatFrame = usableWindow ? frame : nil
        guard let frame = wechatFrame, let window, let app, !appearance.busy, !ignoreMouseMenu,
              NSWorkspace.shared.frontmostApplication?.processIdentifier == app.processIdentifier else {
            if calibrationPanel != nil && (frame == nil || changed) { cancelCalibration() }
            hideButtons()
            return
        }

        if let calibrationPanel {
            if changed { cancelCalibration() }
            else { calibrationPanel.setFrame(frame, display: true, animate: false) }
            return
        }
        if userAnchors.isEmpty && automaticAnchors.isEmpty && Date().timeIntervalSince(lastAnchorScan) >= 1.2 {
            lastAnchorScan = Date()
            automaticAnchors = matchingAnchors(in: window, frame: frame)
        }
        displayButtons()
    }

    private func matchingAnchors(in window: AXUIElement, frame: CGRect) -> [Widget: Anchor] {
        guard let top = NSScreen.screens.first?.frame.maxY else { return [:] }
        let names: [Widget: Set<String>] = [
            .leftMic: ["语音输入", "语音转文字", "voice input", "speech to text", "麦克风", "microphone"],
            .rightMic: ["按住说话", "语音消息", "录制语音消息", "voice message", "record voice message"],
            .theme: ["置顶", "取消置顶", "保持置顶", "pin window", "unpin window", "always on top"]
        ]
        let buttons = AX.walk(window, limit: 105, seconds: 0.055).filter { $0.role == kAXButtonRole }
        var result: [Widget: Anchor] = [:]
        for widget in Widget.allCases {
            guard let options = names[widget] else { continue }
            let matches = buttons.compactMap { node -> CGRect? in
                guard node.named(options), let rect = AX.frame(node.element, top: top), frame.contains(rect) else { return nil }
                let rightSide = rect.midX > frame.midX
                let upperPart = rect.midY > frame.minY + frame.height * 0.65
                switch widget {
                case .leftMic: return !rightSide && !upperPart ? rect : nil
                case .rightMic: return rightSide && !upperPart ? rect : nil
                case .theme: return rightSide && upperPart ? rect : nil
                }
            }
            // Region and unique match matter more than a guessed client-specific position.
            if matches.count == 1 {
                let button = matches[0]
                let center = CGPoint(x: widget == .theme ? button.minX - 14 : button.maxX + 14, y: button.midY)
                let anchor = Anchor(widget: widget, center: center, window: frame)
                if frame.contains(anchor.frame(in: frame, size: symbolSize)) { result[widget] = anchor }
            }
        }
        return result
    }

    private func displayButtons() {
        guard let frame = wechatFrame, let app = wechat, calibrationPanel == nil, !appearance.busy,
              NSWorkspace.shared.frontmostApplication?.processIdentifier == app.processIdentifier else {
            hideButtons()
            return
        }
        let mode = knownMode ?? .system
        for widget in Widget.allCases {
            let safeOuter = Anchor(right: widget != .leftMic, top: widget == .theme, x: -15, y: 23)
            let anchor = userAnchors[widget] ?? automaticAnchors[widget] ?? safeOuter
            let placement = anchor.frame(in: frame, size: symbolSize)
            let canShow = NSScreen.screens.contains { $0.visibleFrame.contains(placement) }
            if canShow {
                buttons[widget]?.appear(at: placement, mode: mode)
            } else {
                buttons[widget]?.orderOut(nil)
            }
        }
    }

    private func hideButtons() {
        for panel in buttons.values { panel.orderOut(nil) }
    }

    @objc private func showInputOptions(_ sender: NSButton) {
        let menu = makeInputMenu()
        menu.delegate = inputMenuTracking
        defer { inputMenuTracking.stopTracking() }
        menu.popUp(positioning: nil, at: CGPoint(x: 0, y: sender.bounds.height), in: sender)
    }

    private func makeInputMenu() -> NSMenu {
        let menu = NSMenu(title: "Mac 系统默认麦克风")
        menu.addItem(line("更改 Mac 系统默认麦克风"))
        menu.addItem(.separator())
        let current = SystemAudio.currentInput()
        let inputs = SystemAudio.inputs()
        for input in inputs {
            let row = item(input.name, #selector(selectInput(_:)))
            row.representedObject = NSNumber(value: input.id)
            row.state = input.id == current ? .on : .off
            menu.addItem(row)
        }
        if inputs.isEmpty { menu.addItem(line("没有找到可用的系统输入设备")) }
        return menu
    }

    @objc private func selectInput(_ item: NSMenuItem) {
        guard let id = (item.representedObject as? NSNumber)?.uint32Value,
              let input = SystemAudio.inputs().first(where: { $0.id == id }),
              input.id != SystemAudio.currentInput() else { return }
        ignoreMouseMenu = true
        hideButtons()
        defer { ignoreMouseMenu = false; displayButtons() }
        let response = dialog(title: "更改 Mac 的系统默认麦克风？",
                              message: "将切换到「\(input.name)」。所有使用系统默认输入的应用都可能受到影响。如果微信固定了另一个设备，微信可能继续使用原设备。",
                              primary: "更改", secondary: "取消")
        guard response == .alertFirstButtonReturn else { return }
        do {
            try SystemAudio.setDefaultInput(input)
            notificationLine = "系统默认输入已切换"
        } catch {
            _ = dialog(title: "没有切换麦克风", message: error.localizedDescription, primary: "好")
        }
    }

    @objc private func openWeChatSettings() {
        guard let app = WindowTracker.runningWeChat(), appearance.openSettings(app) else {
            _ = dialog(title: "请在微信内打开设置", message: "打开微信后，使用微信菜单的“设置”，再进入“通用 → 外观”。", primary: "好")
            return
        }
    }

    @objc private func toggleAppearance() {
        guard let app = WindowTracker.runningWeChat(), !appearance.busy else { return }
        hideButtons()
        appearance.toggle(app) { [weak self] mode, error in
            guard let self else { return }
            if let mode {
                self.knownMode = mode
                self.notificationLine = mode == .dark ? "微信已回读为深色" : "微信已回读为浅色"
            } else if let error {
                self.notificationLine = "请在微信内确认外观设置"
                if self.dialog(title: "自动切换无法确认", message: error,
                               primary: "打开微信设置", secondary: "关闭") == .alertFirstButtonReturn {
                    self.openWeChatSettings()
                }
            }
            self.displayButtons()
        }
    }

    @objc private func beginCalibration() {
        guard AX.trusted() else { requestAccessibility(); return }
        guard let app = WindowTracker.runningWeChat() else {
            _ = dialog(title: "请先打开微信", message: "打开聊天主窗口后，再从菜单栏校准按钮。", primary: "好")
            return
        }
        app.activate(options: [.activateIgnoringOtherApps])
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.18) { [weak self] in self?.startCalibration() }
    }

    private func startCalibration() {
        guard calibrationPanel == nil, let frame = wechatFrame else {
            _ = dialog(title: "请打开微信聊天窗口", message: "窗口需要可见并处于前台，才能记录按钮位置。", primary: "好")
            return
        }
        hideButtons()
        let view = CalibrationView(frame: CGRect(origin: .zero, size: frame.size))
        view.autoresizingMask = [.width, .height]
        let panel = NSPanel(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isReleasedWhenClosed = false
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.level = .floating
        panel.hasShadow = false
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary, .transient, .ignoresCycle]
        calibration.removeAll()
        view.hint = "第 1 / 3 步　点击左侧麦克风旁的空白位置"
        view.clicked = { [weak self, weak view] point in
            guard let self, let view else { return }
            self.recordAnchor(at: point, view: view)
        }
        panel.contentView = view
        calibrationPanel = panel
        panel.orderFrontRegardless()
        let expiry = DispatchWorkItem { [weak self] in self?.cancelCalibration() }
        calibrationTimeout = expiry
        DispatchQueue.main.asyncAfter(deadline: .now() + 60, execute: expiry)
    }

    private func recordAnchor(at point: CGPoint, view: CalibrationView) {
        guard let frame = wechatFrame,
              let widget = Widget.allCases.first(where: { calibration[$0] == nil }),
              frame.contains(CGRect(x: point.x - symbolSize.width / 2, y: point.y - symbolSize.height / 2,
                                    width: symbolSize.width, height: symbolSize.height)) else { return }

        let anchor = Anchor(widget: widget, center: point, window: frame)
        if calibration.values.contains(where: { $0.frame(in: frame, size: symbolSize)
                .intersects(anchor.frame(in: frame, size: symbolSize)) }) {
            view.hint = "请换一个空白位置，三个按钮不能重叠"
            return
        }
        calibration[widget] = anchor
        if calibration.count == Widget.allCases.count {
            userAnchors = calibration
            if let data = try? JSONEncoder().encode(userAnchors) { defaults.set(data, forKey: anchorKey) }
            notificationLine = "已保存三个按钮的位置"
            cancelCalibration()
        } else {
            view.hint = calibration.count == 1 ?
                "第 2 / 3 步　点击右侧麦克风旁的空白位置" :
                "第 3 / 3 步　点击图钉左边或标题栏的空白位置"
        }
    }

    @objc private func cancelCalibration() {
        calibrationTimeout?.cancel()
        calibrationTimeout = nil
        if let view = calibrationPanel?.contentView as? CalibrationView { view.clicked = nil }
        calibrationPanel?.close()
        calibrationPanel = nil
        calibration.removeAll()
        displayButtons()
    }

    @objc private func resetCalibration() {
        userAnchors.removeAll()
        defaults.removeObject(forKey: anchorKey)
        if let window = wechatWindow, let frame = wechatFrame { automaticAnchors = matchingAnchors(in: window, frame: frame) }
        displayButtons()
    }

    private func dialog(title: String, message: String, primary: String,
                        secondary: String? = nil) -> NSApplication.ModalResponse {
        let previous = NSWorkspace.shared.frontmostApplication
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        alert.addButton(withTitle: primary)
        if let secondary { alert.addButton(withTitle: secondary) }
        let response = alert.runModal()
        if let previous, previous.processIdentifier != ProcessInfo.processInfo.processIdentifier, !previous.isTerminated {
            previous.activate(options: [.activateIgnoringOtherApps])
        }
        return response
    }
}

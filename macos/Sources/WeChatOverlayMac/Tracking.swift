import AppKit
import ApplicationServices

private let observerCallback: AXObserverCallback = { _, _, notification, context in
    guard let context else { return }
    let tracker = Unmanaged<WindowTracker>.fromOpaque(context).takeUnretainedValue()
    let name = notification as String
    DispatchQueue.main.async { tracker.notification(name) }
}

@MainActor
final class WindowTracker {
    typealias Observation = (_ app: NSRunningApplication?, _ window: AXUIElement?, _ frame: CGRect?, _ changed: Bool) -> Void
    let update: Observation

    private var app: NSRunningApplication?
    private var currentWindow: AXUIElement?
    private var observer: AXObserver?
    private var applicationElement: AXUIElement?
    private var timer: Timer?
    private var workspaceObserver: NSObjectProtocol?
    private var lastFocusCheck: TimeInterval = 0
    private var lastFrame: CGRect?
    private var needsNotification = true

    private let rootEvents: [String] = [kAXFocusedWindowChangedNotification, kAXWindowCreatedNotification]
    private let windowEvents: [String] = [kAXMovedNotification, kAXResizedNotification,
                                          kAXWindowMiniaturizedNotification, kAXUIElementDestroyedNotification]

    init(update: @escaping Observation) { self.update = update }

    private static func isWeChat(_ app: NSRunningApplication) -> Bool {
        let id = app.bundleIdentifier?.lowercased()
        return id == "com.tencent.xinwechat" || id == "com.tencent.wechat"
    }

    static func runningWeChat() -> NSRunningApplication? {
        let workspace = NSWorkspace.shared
        if let front = workspace.frontmostApplication, isWeChat(front) { return front }
        return workspace.runningApplications.first { isWeChat($0) && !$0.isTerminated }
    }

    func start() {
        guard timer == nil else { return }
        let timer = Timer(timeInterval: 0.032, repeats: true) { [weak self] _ in
            Task { @MainActor in self?.refresh() }
        }
        self.timer = timer
        RunLoop.main.add(timer, forMode: .common)
        workspaceObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification, object: nil, queue: .main
        ) { [weak self] _ in
            Task { @MainActor in self?.refresh(checkFocus: true) }
        }
        refresh(checkFocus: true)
    }

    func stop() {
        timer?.invalidate()
        timer = nil
        if let workspaceObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(workspaceObserver)
            self.workspaceObserver = nil
        }
        disposeAX()
    }

    fileprivate func notification(_ name: String) {
        let check = rootEvents.contains(name) || name == kAXUIElementDestroyedNotification ||
            name == kAXWindowMiniaturizedNotification
        refresh(checkFocus: check)
    }

    private func refresh(checkFocus: Bool = false) {
        guard let front = NSWorkspace.shared.frontmostApplication, Self.isWeChat(front), AX.trusted() else {
            if app != nil || needsNotification {
                disposeAX()
                app = nil
                lastFrame = nil
                needsNotification = false
                update(nil, nil, nil, true)
            }
            return
        }

        if app?.processIdentifier != front.processIdentifier {
            disposeAX()
            app = front
            let root = AXUIElementCreateApplication(front.processIdentifier)
            _ = AXUIElementSetMessagingTimeout(root, 0.05)
            applicationElement = root
            var source: AXObserver?
            if AXObserverCreate(front.processIdentifier, observerCallback, &source) == .success, let source {
                observer = source
                CFRunLoopAddSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(source), .commonModes)
                subscribe(source, to: root, events: rootEvents)
            }
            lastFocusCheck = 0
            needsNotification = true
        }

        let time = ProcessInfo.processInfo.systemUptime
        if checkFocus || time - lastFocusCheck >= 0.25 {
            lastFocusCheck = time
            let focused = applicationElement.flatMap { AX.element($0, kAXFocusedWindowAttribute) }
            if !sameWindow(focused, currentWindow) {
                if let currentWindow, let observer { unsubscribe(observer, from: currentWindow, events: windowEvents) }
                currentWindow = focused
                if let focused {
                    _ = AXUIElementSetMessagingTimeout(focused, 0.05)
                    if let observer { subscribe(observer, to: focused, events: windowEvents) }
                }
                lastFrame = nil
                needsNotification = true
            }
        }

        guard NSWorkspace.shared.frontmostApplication?.processIdentifier == front.processIdentifier else { return }
        var frame: CGRect?
        if let focused = currentWindow, let top = NSScreen.screens.first?.frame.maxY,
           let bounds = AX.frame(focused, top: top, checkMinimized: true),
           bounds.width >= 360, bounds.height >= 285 {
            frame = bounds
        }
        let changed = needsNotification
        if changed || frame != lastFrame {
            needsNotification = false
            lastFrame = frame
            update(front, currentWindow, frame, changed)
        }
    }

    private func sameWindow(_ lhs: AXUIElement?, _ rhs: AXUIElement?) -> Bool {
        if let lhs, let rhs { return CFEqual(lhs, rhs) }
        return lhs == nil && rhs == nil
    }

    private func subscribe(_ observer: AXObserver, to element: AXUIElement, events: [String]) {
        for event in events {
            _ = AXObserverAddNotification(observer, element, event as CFString,
                                           Unmanaged.passUnretained(self).toOpaque())
        }
    }

    private func unsubscribe(_ observer: AXObserver, from element: AXUIElement, events: [String]) {
        for event in events { _ = AXObserverRemoveNotification(observer, element, event as CFString) }
    }

    private func disposeAX() {
        if let observer {
            if let currentWindow { unsubscribe(observer, from: currentWindow, events: windowEvents) }
            if let applicationElement { unsubscribe(observer, from: applicationElement, events: rootEvents) }
            CFRunLoopRemoveSource(CFRunLoopGetMain(), AXObserverGetRunLoopSource(observer), .commonModes)
        }
        observer = nil
        currentWindow = nil
        applicationElement = nil
    }
}

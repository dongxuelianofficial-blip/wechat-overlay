import AppKit

@main
@MainActor
struct AppEntry {
    static func main() {
        if CommandLine.arguments.contains("--version") {
            let version = Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String
            print("WeChatOverlayMac \(version ?? "development")")
            return
        }
        let app = NSApplication.shared
        let delegate = OverlayApp()
        app.setActivationPolicy(.accessory)
        app.delegate = delegate
        withExtendedLifetime(delegate) { app.run() }
    }
}

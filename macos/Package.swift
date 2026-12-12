// swift-tools-version: 5.7
import PackageDescription

let package = Package(
    name: "WeChatOverlayMac",
    platforms: [.macOS(.v12)],
    products: [.executable(name: "WeChatOverlayMac", targets: ["WeChatOverlayMac"])],
    targets: [
        .target(name: "OverlayModel"),
        .executableTarget(name: "WeChatOverlayMac", dependencies: ["OverlayModel"]),
        .testTarget(name: "OverlayModelTests", dependencies: ["OverlayModel"])
    ]
)

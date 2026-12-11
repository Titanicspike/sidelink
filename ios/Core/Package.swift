// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "SidelinkCore",
    platforms: [.iOS(.v18), .macOS(.v14)],
    products: [.library(name: "SidelinkCore", targets: ["SidelinkCore"])],
    targets: [
        .target(name: "SidelinkCore"),
        // The same proxy as a macOS command, so CI can test it without a phone.
        .executableTarget(name: "sidelink-proxy", dependencies: ["SidelinkCore"]),
        .testTarget(name: "SidelinkCoreTests", dependencies: ["SidelinkCore"]),
    ],
    // State is confined to dispatch queues, which Swift 6 checking cannot see.
    swiftLanguageModes: [.v5]
)

// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "LanMessenger",
    platforms: [.macOS(.v13)],
    products: [
        .executable(name: "LanMessenger", targets: ["LanMessenger"]),
    ],
    dependencies: [],
    targets: [
        .executableTarget(
            name: "LanMessenger",
            path: "LanMessenger",
            // Assets.xcassets, Info.plist and entitlements are Xcode-only artefacts;
            // tell SPM to ignore them so it doesn't emit "unhandled file" warnings.
            exclude: [
                "Assets.xcassets",
                "Info.plist",
                "LanMessenger.entitlements",
            ],
            sources: [
                "App",
                "Core/Protocol",
                "Core/Crypto",
                "Core/Networking",
                "Core/Persistence",
                "Core/Services",
                "UI",
            ],
            resources: [],
            swiftSettings: [
                // Frameworks that SPM doesn't autolink for executable targets.
                // Security        — KeyManager (Keychain)
                // ServiceManagement — LoginItemService (SMAppService)
                .unsafeFlags([
                    "-framework", "Security",
                    "-framework", "ServiceManagement",
                ]),
            ],
            linkerSettings: [
                // The video preview. Asking is not enough to keep it linked;
                // see MoviePlayerView.
                .linkedFramework("AVKit"),
            ]
        ),
        .testTarget(
            name: "LanMessengerTests",
            dependencies: ["LanMessenger"],
            path: "LanMessengerTests",
            resources: [
                .copy("known_good_exchange.json"),
                .copy("remote_handshake_vector.json"),
                .copy("media_frame_vector.json"),
                .copy("windows_h264_sample.h264"),
                .copy("macos_h264_sample.h264"),
                .copy("media_control_vector.json"),
                .copy("avatar_palette_vector.json"),
                .copy("peer_id_vector.json"),
                .copy("inbound_packet_vector.json"),
            ]
        ),
    ]
)

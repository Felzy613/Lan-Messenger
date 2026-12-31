import XCTest
import ImageIO
import UniformTypeIdentifiers
@testable import LanMessenger

// A picture's size is whatever its sender wrote in the header, and decoding it
// costs memory for every pixel claimed. Mirrors ImageDecodeLimitTests.cs.
final class BoundedImageTests: XCTestCase {

    private var directory: URL!

    override func setUpWithError() throws {
        directory = FileManager.default.temporaryDirectory
            .appendingPathComponent("bounded-image-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
    }

    override func tearDown() { try? FileManager.default.removeItem(at: directory) }

    func testABigPictureIsDecodedSmall() throws {
        let path = try write(width: 3000, height: 1500, type: .png)
        let thumbnail = try XCTUnwrap(BoundedImage.thumbnail(at: path))
        XCTAssertEqual(pixels(thumbnail), CGSize(width: 640, height: 320))
        // The layout size is still the file's own, so the bubble keeps its shape.
        XCTAssertEqual(thumbnail.size, CGSize(width: 3000, height: 1500))

        let preview = try XCTUnwrap(BoundedImage.preview(at: path))
        XCTAssertEqual(pixels(preview), CGSize(width: 3000, height: 1500), "an ordinary picture opens at full detail")
    }

    func testThePreviewIsLimitedToo() throws {
        let path = try write(width: 10_000, height: 20, type: .png)
        let preview = try XCTUnwrap(BoundedImage.preview(at: path))
        XCTAssertEqual(pixels(preview).width, CGFloat(BoundedImage.previewMaxPixel))
    }

    func testAPictureThatClaimsAnAbsurdSizeIsNotDecoded() throws {
        let path = directory.appendingPathComponent("bomb.png").path
        let bomb = try blankPNG(side: 12_000)
        XCTAssertLessThan(bomb.count, 50_000, "the point is how little the claim costs to send")
        try bomb.write(to: URL(fileURLWithPath: path))

        XCTAssertEqual(BoundedImage.header(at: path)?.pixelSize, CGSize(width: 12_000, height: 12_000))
        XCTAssertNil(BoundedImage.thumbnail(at: path))
        XCTAssertNil(BoundedImage.preview(at: path))
    }

    func testTheLimitLetsRealCamerasThrough() {
        func header(_ w: CGFloat, _ h: CGFloat) -> BoundedImage.Header {
            .init(pixelSize: CGSize(width: w, height: h), pointSize: .zero, isAnimated: false)
        }
        XCTAssertTrue(header(8064, 6048).isAcceptable)     // 48 megapixels
        XCTAssertTrue(header(12_000, 9000).isAcceptable)   // 108 megapixels
        XCTAssertFalse(header(20_000, 20_000).isAcceptable)
        // Two edges as long as a PNG can state: the product must not overflow.
        XCTAssertFalse(header(2_147_483_647, 2_147_483_647).isAcceptable)
    }

    func testRotationAndDPIAreHonoured() throws {
        // A phone held upright stores the picture on its side and says so.
        let path = try write(width: 2000, height: 1000, type: .jpeg,
                             properties: [kCGImagePropertyOrientation: 6,
                                          kCGImagePropertyDPIWidth: 144, kCGImagePropertyDPIHeight: 144])
        XCTAssertEqual(BoundedImage.header(at: path)?.pixelSize, CGSize(width: 1000, height: 2000))
        let thumbnail = try XCTUnwrap(BoundedImage.thumbnail(at: path))
        XCTAssertEqual(pixels(thumbnail), CGSize(width: 320, height: 640))
        XCTAssertEqual(thumbnail.size, try XCTUnwrap(NSImage(contentsOfFile: path)).size)
    }

    func testAnAnimatedGIFStillMovesInThePreview() throws {
        let path = try write(width: 40, height: 30, type: .gif, frames: 3)
        let preview = try XCTUnwrap(BoundedImage.preview(at: path))
        let rep = try XCTUnwrap(preview.representations.first as? NSBitmapImageRep)
        XCTAssertEqual((rep.value(forProperty: .frameCount) as? NSNumber)?.intValue, 3)
    }

    func testAFileThatIsNotAPictureGivesNothing() throws {
        let path = directory.appendingPathComponent("notes.png").path
        try Data("not a picture".utf8).write(to: URL(fileURLWithPath: path))
        XCTAssertNil(BoundedImage.header(at: path))
        XCTAssertNil(BoundedImage.thumbnail(at: path))
        XCTAssertNil(BoundedImage.preview(at: path))
    }

    // MARK: - Helpers

    private func pixels(_ image: NSImage) -> CGSize {
        var rect = CGRect(origin: .zero, size: image.size)
        let cg = image.cgImage(forProposedRect: &rect, context: nil, hints: nil)
        return CGSize(width: cg?.width ?? 0, height: cg?.height ?? 0)
    }

    private func write(width: Int, height: Int, type: UTType, frames: Int = 1,
                       properties: [CFString: Any] = [:]) throws -> String {
        let context = try XCTUnwrap(CGContext(
            data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 0,
            space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue))
        let url = directory.appendingPathComponent("\(UUID().uuidString).\(type.preferredFilenameExtension ?? "img")")
        let destination = try XCTUnwrap(CGImageDestinationCreateWithURL(
            url as CFURL, type.identifier as CFString, frames, nil))
        for i in 0..<frames {
            context.setFillColor(CGColor(red: CGFloat(i + 1) / CGFloat(frames), green: 0.4, blue: 0.2, alpha: 1))
            context.fill(CGRect(x: 0, y: 0, width: width, height: height))
            CGImageDestinationAddImage(destination, try XCTUnwrap(context.makeImage()), properties as CFDictionary)
        }
        XCTAssertTrue(CGImageDestinationFinalize(destination))
        return url.path
    }

    /// A square, all-black PNG at 1 bit per pixel: valid, and almost free to
    /// store at any size.
    private func blankPNG(side: Int) throws -> Data {
        func bigEndian(_ value: UInt32) -> Data { withUnsafeBytes(of: value.bigEndian) { Data($0) } }
        func crc32(_ data: Data) -> UInt32 {
            // Plain loops: Swift 6.3, which CI uses, gives up on the closures.
            var crc = ~UInt32(0)
            for byte in data {
                crc ^= UInt32(byte)
                for _ in 0..<8 {
                    let carry = crc & 1
                    crc >>= 1
                    if carry == 1 { crc ^= 0xEDB8_8320 }
                }
            }
            return ~crc
        }
        func chunk(_ name: String, _ body: Data) -> Data {
            let named = Data(name.utf8) + body
            return bigEndian(UInt32(body.count)) + named + bigEndian(crc32(named))
        }
        // One filter byte per row, then the bits. Foundation's "zlib" is bare
        // deflate, so the wrapper is added here; the checksum of n zero bytes
        // is n in the upper half and 1 in the lower.
        let rows = Data(count: side * (1 + (side + 7) / 8))
        let deflated = try (rows as NSData).compressed(using: .zlib) as Data
        let checksum = UInt32(rows.count % 65_521) << 16 | 1
        let pixels = Data([0x78, 0x9C]) + deflated + bigEndian(checksum)
        let header = bigEndian(UInt32(side)) + bigEndian(UInt32(side)) + Data([1, 0, 0, 0, 0])
        return Data([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            + chunk("IHDR", header) + chunk("IDAT", pixels) + chunk("IEND", Data())
    }
}

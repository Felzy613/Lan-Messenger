import AppKit
import ImageIO

/// Decodes a received picture no larger than it will be shown, and refuses one
/// whose header claims an absurd size.
///
/// `NSImage(contentsOfFile:)` decodes every pixel a file claims to hold, and the
/// claim costs the sender nothing: a 50 KB PNG can say 20,000 × 20,000 and take
/// 1.5 GB to draw as a thumbnail. ImageIO's thumbnail call is not enough on its
/// own, because GIFs and interlaced PNGs are still unpacked whole before they
/// are scaled down. Hence the limit on the source as well as on the result.
///
/// Windows applies the same limits: see ImageDecodeLimit.cs.
enum BoundedImage {
    /// Twice the 320 pt a bubble may be tall, for Retina.
    static let thumbnailMaxPixel = 640
    /// Large enough that a 48-megapixel photo still opens at full detail.
    static let previewMaxPixel = 8192
    /// Above every real camera and screen in ordinary use (108 megapixels).
    static let maxSourcePixels = 120_000_000

    /// Pictures bigger than this are decoded one at a time, so that a run of
    /// them arriving together cannot multiply the cost of one.
    private static let largeSourcePixels = 16_000_000
    private static let largeDecodeLock = NSLock()

    /// What the file's header says, read without decoding any pixels.
    struct Header {
        /// As shown, with the camera's rotation applied.
        let pixelSize: CGSize
        /// The size `NSImage` would report: pixels scaled by the file's DPI.
        let pointSize: CGSize
        let isAnimated: Bool

        var pixelCount: Double { Double(pixelSize.width) * Double(pixelSize.height) }
        var isAcceptable: Bool { pixelCount > 0 && pixelCount <= Double(maxSourcePixels) }
    }

    static func header(at path: String) -> Header? {
        source(at: path).flatMap(header(of:))
    }

    /// For a bubble or a reply chip. Nil when the file is not a picture, or
    /// claims to be a bigger one than we are willing to open.
    static func thumbnail(at path: String) -> NSImage? {
        decode(path: path, maxPixel: thumbnailMaxPixel)
    }

    /// For the preview window.
    static func preview(at path: String) -> NSImage? {
        // ImageIO's thumbnail call gives one still frame. An animated GIF keeps
        // playing through NSImage, whose frames are no bigger than the canvas.
        if let header = header(at: path), header.isAnimated,
           header.pixelCount <= Double(largeSourcePixels) {
            return NSImage(contentsOfFile: path)
        }
        return decode(path: path, maxPixel: previewMaxPixel)
    }

    // MARK: - ImageIO

    private static func source(at path: String) -> CGImageSource? {
        CGImageSourceCreateWithURL(URL(fileURLWithPath: path) as CFURL,
                                   [kCGImageSourceShouldCache: false] as CFDictionary)
    }

    /// The property values are CFNumbers, so they are read through NSNumber:
    /// `as? CGFloat` on an integer one gives nil without a word.
    private static func header(of source: CGImageSource) -> Header? {
        guard let props = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let w = (props[kCGImagePropertyPixelWidth] as? NSNumber)?.doubleValue,
              let h = (props[kCGImagePropertyPixelHeight] as? NSNumber)?.doubleValue,
              w > 0, h > 0
        else { return nil }

        func points(_ pixels: Double, _ dpiKey: CFString) -> Double {
            let dpi = (props[dpiKey] as? NSNumber)?.doubleValue ?? 0
            return dpi > 0 ? pixels * 72 / dpi : pixels
        }
        let pixels = CGSize(width: w, height: h)
        let pts = CGSize(width: points(w, kCGImagePropertyDPIWidth),
                         height: points(h, kCGImagePropertyDPIHeight))
        // EXIF orientations 5 to 8 are the ones that lie on their side.
        let sideways = (5...8).contains((props[kCGImagePropertyOrientation] as? NSNumber)?.intValue ?? 1)
        return Header(
            pixelSize: sideways ? CGSize(width: pixels.height, height: pixels.width) : pixels,
            pointSize: sideways ? CGSize(width: pts.height, height: pts.width) : pts,
            isAnimated: props[kCGImagePropertyGIFDictionary] != nil && CGImageSourceGetCount(source) > 1)
    }

    private static func decode(path: String, maxPixel: Int) -> NSImage? {
        guard let source = source(at: path), let header = header(of: source) else { return nil }
        guard header.isAcceptable else {
            NetLogger.warn("BoundedImage",
                           "not decoding \(path): it claims \(Int(header.pixelSize.width))x\(Int(header.pixelSize.height))")
            return nil
        }
        let isLarge = header.pixelCount > Double(largeSourcePixels)
        if isLarge { largeDecodeLock.lock() }
        defer { if isLarge { largeDecodeLock.unlock() } }

        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceShouldCacheImmediately: true,
            kCGImageSourceThumbnailMaxPixelSize: maxPixel,
        ]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary) else { return nil }
        return NSImage(cgImage: image, size: header.pointSize)
    }
}

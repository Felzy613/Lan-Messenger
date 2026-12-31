import Foundation

/// A file opened for sending, and exactly how many bytes of it will be sent.
struct OutgoingFile {
    let handle: FileHandle
    let size: Int64

    /// The largest size `file_start` may announce. A receiver drops a larger
    /// one without a word, so it has to be refused here.
    static let maxSize: Int64 = 2 * 1024 * 1024 * 1024

    /// The file cannot be sent, now or on a retry. `reason` is what its
    /// bubble says.
    struct Unsendable: Error, Equatable {
        let reason: String
    }

    /// Opens `path` and measures what was opened. Measuring the open file
    /// rather than the path is what makes the announced size right for a
    /// symbolic link, whose own size is the length of the path it holds.
    static func open(_ path: String) -> Result<OutgoingFile, Unsendable> {
        // O_NONBLOCK so that a named pipe is refused below instead of
        // blocking here until something writes to it.
        let fd = Darwin.open(path, O_RDONLY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else {
            let missing = errno == ENOENT || errno == ENOTDIR
            return .failure(Unsendable(reason: missing ? FileFailure.missing : FileFailure.unreadable))
        }
        var info = stat()
        let reason = fstat(fd, &info) == 0 ? problem(with: info) : FileFailure.unreadable
        if let reason {
            Darwin.close(fd)
            return .failure(Unsendable(reason: reason))
        }
        _ = fcntl(fd, F_SETFL, 0)
        return .success(OutgoingFile(handle: FileHandle(fileDescriptor: fd, closeOnDealloc: true),
                                     size: info.st_size))
    }

    /// Why `path` can never be sent, or nil. Asked when a file is chosen, so a
    /// folder says so at once even if the peer is offline. Does not open the
    /// file: that can wait on a slow disk or a permission prompt, and this
    /// runs on the main thread.
    static func problem(atPath path: String) -> String? {
        var info = stat()
        guard stat(path, &info) == 0 else {
            return errno == ENOENT || errno == ENOTDIR ? FileFailure.missing : FileFailure.unreadable
        }
        return problem(with: info)
    }

    private static func problem(with info: stat) -> String? {
        switch info.st_mode & S_IFMT {
        case S_IFREG: return info.st_size > maxSize ? FileFailure.tooLarge : nil
        case S_IFDIR: return FileFailure.folder
        default:      return FileFailure.notAFile
        }
    }
}

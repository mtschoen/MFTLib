#include "platform.h"
#include "../internal.h"

#include <fcntl.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <unistd.h>
#include <cerrno>
#include <cstdlib>
#include <cstring>
#include <memory>

namespace mftlib::platform {

struct File {
    int fileDescriptor;
};

namespace {

// Hints that the file is read from start to end. Only advice: a failure changes speed, not results.
void AdviseSequentialRead(int fileDescriptor) {
#ifdef __APPLE__
    // macOS has no posix_fadvise; F_RDAHEAD is its per-descriptor read-ahead switch.
    ::fcntl(fileDescriptor, F_RDAHEAD, 1);
#else
    posix_fadvise(fileDescriptor, 0, 0, POSIX_FADV_SEQUENTIAL);
#endif
}

}  // namespace

File* open_read(const char* path_utf8) {
    if (path_utf8 == nullptr) {
        return nullptr;
    }
    int fileDescriptor = ::open(path_utf8, O_RDONLY | O_CLOEXEC);
    if (fileDescriptor < 0) {
        return nullptr;
    }
    AdviseSequentialRead(fileDescriptor);
    auto* file = ShouldFailFileAllocation() ? nullptr : new (std::nothrow) File{fileDescriptor};
    if (file == nullptr) {
        ::close(fileDescriptor);
    }
    return file;
}

File* reopen_read(const File* file) {
    const int fileDescriptor = ::dup(file->fileDescriptor);
    if (fileDescriptor < 0) {
        return nullptr;
    }
    auto* reopened = ShouldFailFileAllocation() ? nullptr : new (std::nothrow) File{fileDescriptor};
    if (reopened == nullptr) {
        ::close(fileDescriptor);
    }
    return reopened;
}

File* open_write(const char* path_utf8) {
    if (path_utf8 == nullptr) {
        return nullptr;
    }
    int fileDescriptor = ::open(path_utf8, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0644);
    if (fileDescriptor < 0) {
        return nullptr;
    }
    auto* file = ShouldFailFileAllocation() ? nullptr : new (std::nothrow) File{fileDescriptor};
    if (file == nullptr) {
        ::close(fileDescriptor);
    }
    return file;
}

int64_t size_of(const File* file) {
    struct stat fileStat{};
    if (ShouldFailFileSize() || ::fstat(file->fileDescriptor, &fileStat) != 0) {
        return -1;
    }
    return static_cast<int64_t>(fileStat.st_size);
}

int64_t pread_at(const File* file, void* buffer, size_t count, FileOffset offset) {
    if (ShouldFailPlatformRead()) {
        errno = EACCES;
        return -1;
    }
    const ssize_t bytesRead = RetryInterruptedSystemCall([&]() -> ssize_t {
        int64_t injected = 0;
        if (TryInjectInterruptedIo(injected)) {
            return static_cast<ssize_t>(injected);
        }
        return ::pread(file->fileDescriptor, buffer, LimitInjectedRead(count), offset.value);
    });
    return bytesRead < 0 ? -1 : static_cast<int64_t>(bytesRead);
}

int64_t pwrite_at(const File* file, const void* buffer, size_t count, FileOffset offset) {
    if (file == nullptr) {
        return -1;
    }
    if (ShouldFailPlatformWrite()) {
        return -1;
    }
    ssize_t totalBytes = 0;
    const auto* bytePointer = static_cast<const char*>(buffer);
    int64_t currentOffset = offset.value;
    while (count > 0) {
        ssize_t bytesWritten = RetryInterruptedSystemCall([&]() -> ssize_t {
            int64_t injected = 0;
            if (TryInjectInterruptedIo(injected)) {
                return static_cast<ssize_t>(injected);
            }
            return ::pwrite(file->fileDescriptor, bytePointer, count, currentOffset);
        });
        if (bytesWritten < 0) {
            return -1;
        }
        if (bytesWritten == 0) {
            break;
        }
        totalBytes += bytesWritten;
        bytePointer += bytesWritten;
        currentOffset += bytesWritten;
        count -= static_cast<size_t>(bytesWritten);
    }
    return totalBytes;
}

void close_file(File* file) {
    std::unique_ptr<File> owned(file);
    if (!owned) {
        return;
    }
    if (owned->fileDescriptor >= 0) {
        ::close(owned->fileDescriptor);
    }
}

void* big_allocate(size_t bytes) {
    void* allocatedPointer = nullptr;
    if (posix_memalign(&allocatedPointer, 4096, bytes) != 0) {
        return nullptr;
    }
    return allocatedPointer;
}

void big_free(void* pointer, size_t /*bytes*/) { std::free(pointer); }

uint32_t last_error() { return static_cast<uint32_t>(errno); }

}  // namespace mftlib::platform

#include "pch.h"

#include "platform.h"
#include "../internal.h"

#include <fileapi.h>
#include <handleapi.h>
#include <stringapiset.h>

#include <algorithm>
#include <string>

namespace mftlib::platform {
struct File {
    HANDLE handle;
};

namespace {
constexpr size_t MaximumTransferBytes = 1ULL << 30;

OVERLAPPED overlapped_at(uint64_t offset) {
    OVERLAPPED overlapped{};
    overlapped.Offset = static_cast<DWORD>(offset);
    overlapped.OffsetHigh = static_cast<DWORD>(offset >> 32);
    return overlapped;
}

std::wstring utf8_to_wide(const char* utf8) {
    if (utf8 == nullptr) {
        return {};
    }
    const int wideLength = MultiByteToWideChar(CP_UTF8, 0, utf8, -1, nullptr, 0);
    std::wstring wide(static_cast<size_t>((std::max)(wideLength - 1, 0)), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8, -1, wide.data(), wideLength);
    return wide;
}
}  // namespace

File* open_read(const char* path_utf8) {
    const auto wide = utf8_to_wide(path_utf8);
    const HANDLE handle =
        CreateFileW(wide.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                    OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (handle == INVALID_HANDLE_VALUE) {
        return nullptr;
    }
    auto* file = ShouldFailFileAllocation() ? nullptr : new (std::nothrow) File{handle};
    if (file == nullptr) {
        CloseHandle(handle);
    }
    return file;
}

File* reopen_read(const File* file) {
    const HANDLE handle = ReOpenFile(file->handle, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                     FILE_FLAG_SEQUENTIAL_SCAN);
    if (handle == INVALID_HANDLE_VALUE) {
        return nullptr;
    }
    auto* reopened = ShouldFailFileAllocation() ? nullptr : new (std::nothrow) File{handle};
    if (reopened == nullptr) {
        CloseHandle(handle);
    }
    return reopened;
}

File* open_write(const char* path_utf8) {
    const auto wide = utf8_to_wide(path_utf8);
    const HANDLE handle = CreateFileW(wide.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS,
                                      FILE_ATTRIBUTE_NORMAL, nullptr);
    if (handle == INVALID_HANDLE_VALUE) {
        return nullptr;
    }
    auto* file = ShouldFailFileAllocation() ? nullptr : new (std::nothrow) File{handle};
    if (file == nullptr) {
        CloseHandle(handle);
    }
    return file;
}

int64_t size_of(const File* file) {
    LARGE_INTEGER sizeInfo{};
    if (ShouldFailFileSize() || GetFileSizeEx(file->handle, &sizeInfo) == 0) {
        return -1;
    }
    return sizeInfo.QuadPart;
}

int64_t pread_at(const File* file, void* buffer, const size_t count, const FileOffset offset) {
    if (ShouldFailPlatformRead()) {
        SetLastError(ERROR_IO_DEVICE);
        return -1;
    }
    auto overlapped = overlapped_at(static_cast<uint64_t>(offset.value));
    const auto length = static_cast<DWORD>((std::min)(count, MaximumTransferBytes));
    DWORD bytesRead = 0;
    if (!ReadFile(file->handle, buffer, length, &bytesRead, &overlapped) && GetLastError() != ERROR_HANDLE_EOF) {
        return -1;
    }
    return bytesRead;
}

int64_t pwrite_at(const File* file, const void* buffer, const size_t count, const FileOffset offset) {
    if (file == nullptr || ShouldFailPlatformWrite()) {
        SetLastError(ERROR_IO_DEVICE);
        return -1;
    }
    const auto* bytes = static_cast<const char*>(buffer);
    size_t totalBytes = 0;
    while (totalBytes < count) {
        auto overlapped = overlapped_at(static_cast<uint64_t>(offset.value) + totalBytes);
        const auto length = static_cast<DWORD>((std::min)(count - totalBytes, MaximumTransferBytes));
        DWORD bytesWritten = 0;
        if (!WriteFile(file->handle, bytes + totalBytes, length, &bytesWritten, &overlapped)) {
            return -1;
        }
        if (bytesWritten == 0) {
            break;
        }
        totalBytes += bytesWritten;
    }
    return static_cast<int64_t>(totalBytes);
}

void close_file(File* file) {
    if (file == nullptr || file->handle == INVALID_HANDLE_VALUE) {
        return;
    }
    const std::unique_ptr<File> owned(file);
    CloseHandle(owned->handle);
}

void* big_allocate(const size_t bytes) {
    return VirtualAlloc(nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
}

void big_free(void* pointer, size_t /*bytes*/) {
    if (pointer != nullptr) {
        VirtualFree(pointer, 0, MEM_RELEASE);
    }
}

uint32_t last_error() { return static_cast<uint32_t>(GetLastError()); }

extern "C" EXPORT int64_t TransferPlatformBytesForTest(HANDLE handle, uint8_t* buffer, const size_t count,
                                                       const bool write) {
    const File file{handle};
    return write ? pwrite_at(&file, buffer, count, FileOffset{}) : pread_at(&file, buffer, count, FileOffset{});
}
}  // namespace mftlib::platform

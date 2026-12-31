// The test hooks a positioned volume read consults, and the in-memory test volume (SetVolumeMemorySource) that lets a
// test parse an image without writing it to a file. Ships in the Release DLL with the other hooks (test_hooks.cpp).
#include "pch.h"

#include <algorithm>
#include <atomic>
#include <cerrno>

#include "../internal.h"

namespace {
// The handle whose volume reads come from the image, null when disarmed. The handle is published after the image and
// size and cleared before them, so a read that matches it sees the image it was armed with.
std::atomic<void*> g_memoryVolumeHandle{nullptr};
const uint8_t* g_memoryVolumeImage = nullptr;
uint64_t g_memoryVolumeSize = 0;
std::atomic<MountedValidDataLengthSource> g_mountedValidDataLengthSource{nullptr};
#ifdef _WIN32
std::atomic<FileRecordControlSource> g_fileRecordControlSource{nullptr};
#endif

// Under SetVolumeAlignmentOverride, a read the armed alignment does not allow fails as a noncached handle's would.
bool BreaksArmedAlignment(const void* buffer, const uint64_t from, const uint32_t count) {
    const uint32_t sector = VolumeSectorAlignmentOverride();
    return sector != 0 && (reinterpret_cast<uintptr_t>(buffer) % VolumeMemoryAlignmentOverride() != 0 ||
                           from % sector != 0 || count % sector != 0);
}
}  // namespace

bool TryReadVolumeMemory(const void* handle, void* buffer, const uint64_t from, const uint32_t count,
                         uint32_t* served) {
    const void* const armed = g_memoryVolumeHandle.load(std::memory_order_acquire);
    if (armed == nullptr || armed != handle) {
        return false;
    }
    const uint64_t available = from < g_memoryVolumeSize ? g_memoryVolumeSize - from : 0;
    const auto copied = static_cast<uint32_t>((std::min)(available, static_cast<uint64_t>(count)));
    if (copied != 0) {
        std::copy_n(g_memoryVolumeImage + from, copied, static_cast<uint8_t*>(buffer));
    }
    *served = copied;
    return true;
}

bool TryInjectMountedValidDataLength(uint64_t* length) {
    const MountedValidDataLengthSource source = g_mountedValidDataLengthSource.load();
    if (source == nullptr) {
        return false;
    }
    *length = source();
    return true;
}

#ifdef _WIN32
FileRecordControlSource ArmedFileRecordControlSource() { return g_fileRecordControlSource.load(); }
#endif

VolumeReadHook ConsultVolumeReadHooks(const void* handle, void* buffer, const uint64_t from, const uint32_t count,
                                      uint32_t* served) {
    if (ShouldFailRead()) {
        return VolumeReadHook::Failed;
    }
    if (BreaksArmedAlignment(buffer, from, count)) {
#ifdef _WIN32
        SetLastError(ERROR_INVALID_PARAMETER);
#else
        errno = EINVAL;
#endif
        return VolumeReadHook::Failed;
    }
    return TryReadVolumeMemory(handle, buffer, from, count, served) ? VolumeReadHook::Served : VolumeReadHook::Proceed;
}

extern "C" {
// Serves every volume read of handle from the size bytes at image, which the caller keeps alive and unmoved until it
// disarms, and makes the volume parser take the record size from the image's boot sector unless
// SetVolumeRecordSizeOverride is armed: a test volume with no file behind it. A null handle disarms, as does
// ResetTestState.
EXPORT void SetVolumeMemorySource(void* handle, const uint8_t* image, const uint64_t size) {
    g_memoryVolumeHandle.store(nullptr, std::memory_order_release);
    g_memoryVolumeImage = handle == nullptr ? nullptr : image;
    g_memoryVolumeSize = handle == nullptr ? 0 : size;
    g_memoryVolumeHandle.store(handle, std::memory_order_release);
}
EXPORT void SetMountedValidDataLengthSource(const MountedValidDataLengthSource source) {
    g_mountedValidDataLengthSource = source;
}
#ifdef _WIN32
EXPORT void SetFileRecordControlSource(const FileRecordControlSource source) { g_fileRecordControlSource = source; }
#endif
}

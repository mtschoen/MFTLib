#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cassert>
#include <cstdio>
#include <cstdint>
// ReSharper disable once CppUnusedIncludeDirective
// aislop-ignore-next-line CppUnusedIncludeDirective -- std::swprintf below needs this on GCC/Clang
#include <cwchar>

#ifndef _WIN32
    #include <cerrno>
#endif

#include "mft_api.h"

using SteadyClock = std::chrono::steady_clock;
using TimePoint = SteadyClock::time_point;

inline double ElapsedMs(const TimePoint start, const TimePoint end) {
    return std::chrono::duration<double, std::milli>(end - start).count();
}

template <typename... Arguments>
void SetErrorMessageBuffer(wchar_t* buffer, const size_t bufferLength, const wchar_t* format, Arguments... arguments) {
#ifdef _WIN32
    [[maybe_unused]] int written = _snwprintf_s(buffer, bufferLength, _TRUNCATE, format, arguments...);
#else
    int written = std::swprintf(buffer, bufferLength, format, arguments...);
    if (written < 0 || static_cast<size_t>(written) >= bufferLength) {
        buffer[bufferLength - 1] = L'\0';
    }
#endif
    assert(written >= 0 && "error message truncated");
}

#ifndef _WIN32
// A parse message buffer holds UTF-16 units and wchar_t is wider here, so the text is formatted
// as wchar_t and narrowed unit by unit. Every message is ASCII text and numbers.
template <typename... Arguments>
void SetErrorMessageBuffer(char16_t* buffer, size_t bufferLength, const wchar_t* format, Arguments... arguments) {
    // Native ABI message buffers are at most 256 units. Formatting failure text must not allocate.
    std::array<wchar_t, 256> wide{};
    const size_t length = (std::min)(bufferLength, wide.size());
    SetErrorMessageBuffer(wide.data(), length, format, arguments...);
    std::transform(wide.begin(), wide.begin() + length, buffer,
                   [](wchar_t unit) { return static_cast<char16_t>(unit); });
}
#endif

template <typename Unit, size_t N, typename... Arguments>
// NOLINTNEXTLINE(modernize-avoid-c-arrays): array-reference parameter deduces the fixed C-ABI buffer size
void SetErrorMessage(Unit (&buffer)[N], const wchar_t* format, Arguments... arguments) {
    SetErrorMessageBuffer(buffer, N, format, arguments...);
}

// Reads a 32-bit field that another thread (the managed caller) may write while it is read.
// An aligned 32-bit load is single-copy atomic on every supported target; the acquire
// fence keeps later reads from moving ahead of it.
inline int32_t LoadSharedInt32(const int32_t* field) {
#ifdef _WIN32
    const int32_t value = *static_cast<const volatile int32_t*>(field);
    std::atomic_thread_fence(std::memory_order_acquire);
    return value;
#else
    return __atomic_load_n(field, __ATOMIC_ACQUIRE);
#endif
}

#ifndef _WIN32
// Retries an interrupted POSIX system call while it fails with EINTR.
template <typename Invocation>
inline auto RetryInterruptedSystemCall(Invocation invocation) {
    while (true) {
        const auto result = invocation();
        if (result >= 0 || errno != EINTR) {
            return result;
        }
    }
}
#endif

// The parse thread count for one chunk: every processor when control
// is null or its allowance is 0, otherwise the allowance clamped to [1, processors]. The
// SetMaxThreads test hook caps the result. Defined in core/test_hooks.cpp.
unsigned EffectiveThreadCount(const MftParseControl* control);
// Test hook recording (defined in core/test_hooks.cpp): what each chunk of the most recently
// finished parse used, read back through GetChunkThreadCounts. A parse collects its counts in its
// own instance, which only that parse touches; the destructor replaces the process-global
// observation under a mutex, so concurrent parses never interleave or clear each other's counts.
// Chunks past the capacity are not recorded.
class ParseThreadRecording {
   public:
    ParseThreadRecording() = default;
    ParseThreadRecording(const ParseThreadRecording&) = delete;
    ParseThreadRecording& operator=(const ParseThreadRecording&) = delete;
    ParseThreadRecording(ParseThreadRecording&&) = delete;
    ParseThreadRecording& operator=(ParseThreadRecording&&) = delete;
    ~ParseThreadRecording() noexcept;

    void Record(const unsigned threadCount) {
        if (length_ < counts_.size()) {
            counts_[length_++] = threadCount;
        }
    }

   private:
    std::array<unsigned, 1024> counts_ = {};
    unsigned length_ = 0;
};

// Test hook declarations (defined in core/test_hooks.cpp)
extern "C" {
EXPORT void SetAllocFailCountdown(int countdown);
EXPORT void SetReadFailCountdown(int countdown);
// Fails read N (counted from the call, 1-based, up to 64) when bit N-1 of mask is set; zero disarms.
EXPORT void SetReadFailMask(uint64_t mask);
EXPORT void SetMaxThreads(unsigned maximumThreads);
// Serves the volume reads of handle from image (core/test_hooks_volume_reads.cpp); a null handle disarms.
EXPORT void SetVolumeMemorySource(void* handle, const uint8_t* image, uint64_t size);
// Answers the $MFT valid data length a mounted volume reports (core/test_hooks_volume_reads.cpp), called once per
// layout read, so a test can change its image between two. Null disarms.
using MountedValidDataLengthSource = uint64_t (*)();
EXPORT void SetMountedValidDataLengthSource(MountedValidDataLengthSource source);
#ifdef _WIN32
// Answers each control code a file record reader (OpenMftFileRecordReader) issues in place of the volume
// (core/test_hooks_volume_reads.cpp): fills output, sets *returned and returns ERROR_SUCCESS, or returns the error the
// call fails with. Null disarms.
using FileRecordControlSource = unsigned long (*)(unsigned long controlCode, const void* input, unsigned long inputSize,
                                                  void* output, unsigned long outputSize, unsigned long* returned);
EXPORT void SetFileRecordControlSource(FileRecordControlSource source);
#endif
EXPORT void ResetTestState();
}
bool ShouldFailAllocation();
// Negative SetAllocFailCountdown modes select a native failure point.
enum class ExceptionTestPoint : int8_t {
    ParseAllocation = -1,
    ThreadStart = -2,
    UsnAllocation = -3,
    WorkerFailure = -4,
    ReadWorker = -5,
    UsnProcessing = -6,
    DumpSetup = -7,
    DumpInputOpen = -8,
    InlineReaderOpen = -9,
    InlineRead = -10
};
void ThrowInjectedException(ExceptionTestPoint point);
// Whether the point's injection is armed and not yet consumed; reading it consumes nothing.
bool IsInjectedExceptionArmed(ExceptionTestPoint point);
bool ShouldFailRead();
// The Nth parse cancellation check after SetCancelCheckCountdown(N), and every check after it,
// reports cancelled, so a test can cancel inside a chunk's workers.
bool ShouldForceCancel();
bool ShouldFailFileSize();
bool ShouldFailFileAllocation();
// Force the platform positioned read/write to take their failure branch, so
// pread_at/pwrite_at error handling is coverable without a real I/O failure.
bool ShouldFailPlatformRead();
bool ShouldFailPlatformWrite();
#ifndef _WIN32
// SetInterruptedIo controls positioned I/O outcomes or limits the first real read.
enum class InterruptedIoMode : int {
    Off = 0,
    // Fail with EINTR as many times as the interruption count, then run the real call.
    InterruptBeforeRealResult = 1,
    // Return 0 with errno left at EINTR: the stale errno must not be taken for an interruption.
    ZeroWithStaleInterrupt = 2,
    // Fail with EIO on every call: a genuine error is returned, never retried.
    GenuineError = 3,
    // Limit the first real read to the supplied byte count.
    FirstReadShort = 4
};
// Replaces the next system call's result when armed and returns true; sets errno as the real call would.
bool TryInjectInterruptedIo(int64_t& result);
size_t LimitInjectedRead(size_t count);
#endif
uint32_t VolumeRecordSizeOverride();
// Adds the $MFT runs one inline content run lookup examined to the count GetInlineSegmentProbes reads, when a test
// armed it through SetInlineSegmentProbeCounting, so a test can bound the run lookup by operation count. Unarmed it
// writes nothing.
void NoteInlineSegmentProbes(uint64_t probes);
// The offset and length alignment SetVolumeAlignmentOverride armed, or zero when it is not armed.
uint32_t VolumeSectorAlignmentOverride();
// The destination address alignment SetVolumeAlignmentOverride armed with it.
uint32_t VolumeMemoryAlignmentOverride();
// Counts a volume read that went through a bounce buffer, for GetBouncedVolumeReads.
void NoteBouncedVolumeRead();
// What the test hooks decide about one positioned volume read.
enum class VolumeReadHook : uint8_t {
    // No hook is armed for this read: the platform reads it.
    Proceed,
    // An injected failure (SetReadFailCountdown, SetReadFailMask) or a read the alignment SetVolumeAlignmentOverride
    // armed does not allow; the platform's last error says why when the alignment refused it.
    Failed,
    // The in-memory test volume answered it; *served is how many bytes arrived.
    Served
};
// Consulted once per positioned volume read, before the platform read, so an unarmed read pays one call. Checks the
// read-fail countdown and mask, then the armed alignment, then the in-memory test volume (TryReadVolumeMemory).
VolumeReadHook ConsultVolumeReadHooks(const void* handle, void* buffer, uint64_t from, uint32_t count,
                                      uint32_t* served);
// When handle is the in-memory test volume SetVolumeMemorySource armed, copies the at most count bytes of its image at
// from into buffer (none at or past its end, as a file read there succeeds with none), sets *served and returns true.
bool TryReadVolumeMemory(const void* handle, void* buffer, uint64_t from, uint32_t count, uint32_t* served);
// When SetMountedValidDataLengthSource armed a source, sets *length to its answer and returns true.
bool TryInjectMountedValidDataLength(uint64_t* length);

#ifdef _WIN32
// The source SetFileRecordControlSource armed, or null.
FileRecordControlSource ArmedFileRecordControlSource();
bool ShouldFailUsnIo(DWORD& outError);
// Test seam: inject a synthetic IOCTL success response (dequeues one buffer
// queued via SetUsnIoSuccess), so USN journal success + record-parsing paths
// can be covered without a real elevated volume handle.
bool UsnIoInjectSuccess(const READ_USN_JOURNAL_DATA_V1* request, void* outBuffer, unsigned long outBufferSize,
                        unsigned long* bytesReturned);
// Test seam: force the overlapped wait to report ERROR_OPERATION_ABORTED,
// exercising the watch cancel path without a real pending IOCTL.
bool UsnIoShouldAbortOverlapped();
bool TryUsnWatchPipeRead(HANDLE handle, void* buffer, DWORD size, DWORD* bytesReturned, OVERLAPPED* overlapped,
                         BOOL& success);
bool TryInjectUsnWatchWaitFailure(HANDLE handle, DWORD& waitResult);
DWORD InjectedUsnWatchCancellationError(HANDLE handle);
// Test seam: reports a CancelUsnJournalWatch on the test watch pipe and whether it found a request to cancel.
void NoteUsnWatchCancel(HANDLE handle, BOOL foundRequest);
// Test seam: reports a FreeUsnJournalResult while the test watch pipe is armed.
void NoteUsnResultFree();
constexpr int UsnCallCancel = 1;
constexpr int UsnCallFree = 2;
#endif

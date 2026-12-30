#include "pch.h"

#ifdef _WIN32

    #include <algorithm>
    #include <array>
    #include <cstddef>
    #include <iterator>

    #include "../framework.h"
    #include "../mft_api.h"
    #include "../internal.h"
    #include "../core/exception_barrier.h"
    #include "../core/platform.h"

namespace {
constexpr DWORD UsnReadBufferSize = 64 * 1024;

template <typename Operation>
UsnJournalResult* UsnResultBoundary(Operation operation, const int64_t startUsn) noexcept {
    UsnJournalResult* result = nullptr;
    return NativeBoundary(
        [&] {
            ThrowInjectedException(ExceptionTestPoint::UsnAllocation);
            result = new UsnJournalResult{};
            return operation(result);
        },
        [&](const wchar_t* message) {
            if (result != nullptr) {
                if (result->entries != nullptr) {
                    VirtualFree(result->entries, 0, MEM_RELEASE);
                }
                result->entries = nullptr;
                result->entryCount = 0;
                result->nextUsn = startUsn;
                SetErrorMessage(result->errorMessage, message);
            }
            return result;
        });
}

uint8_t* AllocatePages(const size_t byteCount) {
    return ShouldFailAllocation()
               ? nullptr
               : static_cast<uint8_t*>(VirtualAlloc(nullptr, byteCount, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
}

bool TryAllocateReadBuffer(mftlib::platform::AlignedBuffer& buffer, UsnJournalResult* result) {
    if (!ShouldFailAllocation() && buffer.TryReserve(UsnReadBufferSize)) {
        return true;
    }
    SetErrorMessage(result->errorMessage, L"Failed to allocate read buffer");
    return false;
}

READ_USN_JOURNAL_DATA_V1 MakeReadRequest(const int64_t startUsn, const uint64_t journalIdentifier,
                                         const DWORD bytesToWaitFor) {
    READ_USN_JOURNAL_DATA_V1 request{};
    request.StartUsn = startUsn;
    request.ReasonMask = 0xFFFFFFFF;
    request.BytesToWaitFor = bytesToWaitFor;
    request.UsnJournalID = journalIdentifier;
    request.MinMajorVersion = 2;
    request.MaxMajorVersion = 2;
    return request;
}

const wchar_t* DescribeJournalError(const DWORD error) {
    switch (error) {
        case ERROR_JOURNAL_NOT_ACTIVE:
            return L"USN journal is not active";
        case ERROR_JOURNAL_DELETE_IN_PROGRESS:
            return L"USN journal deletion is in progress";
        default:
            return nullptr;
    }
}

// A caller-owned buffer view (pointer + byte size) for the IOCTL wrapper, so the
// input and output buffers each travel as one argument instead of a loose
// pointer/size pair that could be transposed.
struct IoBuffer {
    LPVOID data;
    DWORD size;
};

// Wraps DeviceIoControl with test hook support.
// When the USN I/O fail countdown fires, returns FALSE with the configured error code.
BOOL UsnDeviceIoControl(const HANDLE handle, const DWORD ioControlCode, const IoBuffer input, const IoBuffer output,
                        const LPDWORD bytesReturned, const LPOVERLAPPED overlapped) {
    if (DWORD hookError; ShouldFailUsnIo(hookError)) {
        SetLastError(hookError);
        return FALSE;
    }
    const auto* request = ioControlCode == FSCTL_READ_USN_JOURNAL && input.size == sizeof(READ_USN_JOURNAL_DATA_V1)
                              ? static_cast<const READ_USN_JOURNAL_DATA_V1*>(input.data)
                              : nullptr;
    if (UsnIoInjectSuccess(request, output.data, output.size, bytesReturned)) {
        return TRUE;
    }
    if (BOOL pipeSuccess = FALSE;
        ioControlCode == FSCTL_READ_USN_JOURNAL &&
        TryUsnWatchPipeRead(handle, output.data, output.size, bytesReturned, overlapped, pipeSuccess)) {
        return pipeSuccess;
    }
    return DeviceIoControl(handle, ioControlCode, input.data, input.size, output.data, output.size, bytesReturned,
                           overlapped);
}

// Wraps GetOverlappedResult so tests can simulate a cancelled (aborted) wait
// without a real pending IOCTL - pairs with SetUsnIoFailError(ERROR_IO_PENDING).
BOOL UsnGetOverlappedResult(const HANDLE handle, const LPOVERLAPPED overlapped, const LPDWORD bytesReturned,
                            const BOOL wait) {
    if (UsnIoShouldAbortOverlapped()) {
        SetLastError(ERROR_OPERATION_ABORTED);
        return FALSE;
    }
    return GetOverlappedResult(handle, overlapped, bytesReturned, wait);
}

DWORD WaitForWatchRead(const HANDLE volumeHandle, const std::array<HANDLE, 2>& events) {
    DWORD injectedResult = 0;
    if (TryInjectUsnWatchWaitFailure(volumeHandle, injectedResult)) {
        return injectedResult;
    }
    return WaitForMultipleObjects(static_cast<DWORD>(events.size()), events.data(), FALSE, INFINITE);
}

DWORD CancelWatchRead(const HANDLE volumeHandle, OVERLAPPED* overlapped) {
    // Cancel the real pipe I/O even when the test reports a cancellation error.
    const BOOL cancelled = CancelIoEx(volumeHandle, overlapped);
    const DWORD error = cancelled != FALSE ? ERROR_SUCCESS : GetLastError();
    const DWORD injectedError = InjectedUsnWatchCancellationError(volumeHandle);
    return injectedError != ERROR_SUCCESS ? injectedError : error;
}

BOOL CompleteWatchRead(const HANDLE volumeHandle, OVERLAPPED* overlapped, DWORD* bytesReturned,
                       const HANDLE cancellationEvent) {
    if (cancellationEvent != nullptr) {
        const std::array<HANDLE, 2> events = {cancellationEvent, overlapped->hEvent};
        const DWORD waitResult = WaitForWatchRead(volumeHandle, events);
        if (waitResult == WAIT_OBJECT_0) {
            const DWORD cancellationError = CancelWatchRead(volumeHandle, overlapped);
            const BOOL completed = UsnGetOverlappedResult(volumeHandle, overlapped, bytesReturned, TRUE);
            const DWORD completionError = completed != FALSE ? ERROR_SUCCESS : GetLastError();
            if (cancellationError != ERROR_SUCCESS && cancellationError != ERROR_NOT_FOUND) {
                SetLastError(cancellationError);
                return FALSE;
            }
            SetLastError(completionError);
            return completed;
        }
        if (waitResult != WAIT_OBJECT_0 + 1) {
            const DWORD waitError = waitResult == WAIT_FAILED ? GetLastError() : ERROR_INVALID_FUNCTION;
            CancelIoEx(volumeHandle, overlapped);
            UsnGetOverlappedResult(volumeHandle, overlapped, bytesReturned, TRUE);
            SetLastError(waitError);
            return FALSE;
        }
    }
    return UsnGetOverlappedResult(volumeHandle, overlapped, bytesReturned, TRUE);
}

// Translates a USN read error into result->errorMessage. ERROR_HANDLE_EOF and
// ERROR_WRITE_PROTECT are benign end-of-journal conditions and carry no message.
void ApplyUsnReadError(UsnJournalResult* result, const DWORD error, const wchar_t* failContext) {
    if (error == ERROR_HANDLE_EOF || error == ERROR_WRITE_PROTECT) {
        return;
    }
    if (const wchar_t* message = DescribeJournalError(error)) {
        SetErrorMessage(result->errorMessage, message);
    } else if (error == ERROR_JOURNAL_ENTRY_DELETED) {
        SetErrorMessage(result->errorMessage, L"USN journal entries have been deleted; full rescan needed");
    } else {
        SetErrorMessage(result->errorMessage, L"%ls. Error: %lu", failContext, error);
    }
}

constexpr size_t kUsnRecordHeaderSize = offsetof(USN_RECORD_V2, FileName);

bool TryReadUsnRecord(const uint8_t* recordPointer, const uint8_t* endPointer, const USN_RECORD_V2** outRecord) {
    const auto remainingBytes = static_cast<size_t>(endPointer - recordPointer);
    if (remainingBytes < kUsnRecordHeaderSize) {
        return false;
    }
    const auto* usnRecord = reinterpret_cast<const USN_RECORD_V2*>(recordPointer);
    if (usnRecord->RecordLength < kUsnRecordHeaderSize || usnRecord->RecordLength > remainingBytes) {
        return false;
    }
    *outRecord = usnRecord;
    return true;
}

// Copies the fixed fields and (clamped) filename of a USN_RECORD_V2 into entry.
void CopyUsnRecordToEntry(UsnJournalEntry& entry, const USN_RECORD_V2* usnRecord) {
    constexpr uint64_t fileReferenceMask = 0x0000FFFFFFFFFFFF;
    memset(&entry, 0, sizeof(UsnJournalEntry));
    entry.recordNumber = usnRecord->FileReferenceNumber & fileReferenceMask;
    entry.parentRecordNumber = usnRecord->ParentFileReferenceNumber & fileReferenceMask;
    entry.sequenceNumber = static_cast<uint16_t>(usnRecord->FileReferenceNumber >> 48);
    entry.usn = usnRecord->Usn;
    entry.timestamp = usnRecord->TimeStamp.QuadPart;
    entry.reason = usnRecord->Reason;
    entry.fileAttributes = usnRecord->FileAttributes;
    const auto recordLength = static_cast<size_t>(usnRecord->RecordLength);
    const auto fileNameOffset = static_cast<size_t>(usnRecord->FileNameOffset);
    if (fileNameOffset < kUsnRecordHeaderSize || fileNameOffset >= recordLength) {
        return;
    }
    const size_t availableCharacterCount = (recordLength - fileNameOffset) / sizeof(WCHAR);
    const size_t requestedCharacterCount = static_cast<size_t>(usnRecord->FileNameLength) / sizeof(WCHAR);
    entry.fileNameLength = static_cast<uint16_t>(
        (std::min)({requestedCharacterCount, availableCharacterCount, std::size(entry.fileName) - 1}));
    wmemcpy_s(entry.fileName, std::size(entry.fileName),
              reinterpret_cast<const wchar_t*>(reinterpret_cast<const uint8_t*>(usnRecord) + fileNameOffset),
              entry.fileNameLength);
}

// Doubles result's entry array (copying existing entries). On allocation failure sets
// errorMessage and returns false; the caller must stop reading.
bool GrowUsnEntries(UsnJournalResult* result, uint64_t& capacity) {
    const uint64_t newCapacity = capacity * 2;
    auto* grown = reinterpret_cast<UsnJournalEntry*>(AllocatePages(newCapacity * sizeof(UsnJournalEntry)));
    if (grown == nullptr) {
        SetErrorMessage(result->errorMessage, L"Failed to grow entry array");
        return false;
    }
    memcpy(grown, result->entries, result->entryCount * sizeof(UsnJournalEntry));
    VirtualFree(result->entries, 0, MEM_RELEASE);
    result->entries = grown;
    capacity = newCapacity;
    return true;
}

// Calls visit on each USN record packed in [readBuffer + 8, readBuffer + bytesReturned), in order,
// until a record fails to parse or visit returns false. Returns where the walk ended.
template <typename Visit>
const uint8_t* ForEachUsnRecord(const uint8_t* readBuffer, const DWORD bytesReturned, const Visit& visit) {
    const uint8_t* recordPointer = readBuffer + sizeof(int64_t);
    const uint8_t* endPointer = readBuffer + bytesReturned;
    const USN_RECORD_V2* usnRecord = nullptr;
    while (TryReadUsnRecord(recordPointer, endPointer, &usnRecord) && visit(usnRecord)) {
        recordPointer += usnRecord->RecordLength;
    }
    return recordPointer;
}

// Counts the records of a whole read buffer before any of them is taken. A well-formed buffer is the
// next USN followed by whole records; zero bytes after the last record hold none. Anything else is a
// malformed record: the result gets an error and the caller must not move its cursor past this buffer.
bool TryCountUsnRecords(UsnJournalResult* result, const uint8_t* readBuffer, const DWORD bytesReturned,
                        const int64_t bufferStartUsn, uint64_t& count) {
    count = 0;
    const uint8_t* walkEnd = ForEachUsnRecord(readBuffer, bytesReturned, [&](const USN_RECORD_V2*) {
        count++;
        return true;
    });
    if (std::all_of(walkEnd, readBuffer + bytesReturned, [](const uint8_t value) { return value == 0; })) {
        return true;
    }
    SetErrorMessage(result->errorMessage, L"Malformed USN record in the journal read from USN %lld; full rescan needed",
                    static_cast<long long>(bufferStartUsn));
    return false;
}

// Reads the next-USN cursor and copies the batch's records into result->entries. A buffer holding no
// records only moves the cursor. A malformed record or a failed entry allocation leaves the result
// with an error and its starting cursor, so the caller does not step past records it never received.
void PopulateWatchEntries(UsnJournalResult* result, const uint8_t* readBuffer, const DWORD bytesReturned) {
    if (bytesReturned < sizeof(int64_t)) {
        return;
    }
    int64_t bufferNextUsn;
    memcpy(&bufferNextUsn, readBuffer, sizeof(int64_t));

    uint64_t count = 0;
    if (!TryCountUsnRecords(result, readBuffer, bytesReturned, result->nextUsn, count)) {
        return;
    }
    if (count == 0) {
        result->nextUsn = bufferNextUsn;
        return;
    }
    result->entries = reinterpret_cast<UsnJournalEntry*>(AllocatePages(count * sizeof(UsnJournalEntry)));
    if (result->entries == nullptr) {
        SetErrorMessage(result->errorMessage, L"Failed to allocate entry array");
        return;
    }
    result->nextUsn = bufferNextUsn;

    ForEachUsnRecord(readBuffer, bytesReturned, [&](const USN_RECORD_V2* usnRecord) {
        CopyUsnRecordToEntry(result->entries[result->entryCount], usnRecord);
        result->entryCount++;
        return true;
    });
}
}  // namespace

extern "C" {
// NOLINTNEXTLINE(bugprone-easily-swappable-parameters): C-ABI export, fixed C# P/Invoke signature
EXPORT UsnJournalResult* ReadUsnJournal(const HANDLE volumeHandle, const int64_t startUsn,
                                        const uint64_t journalIdentifier, const uint32_t maximumBufferReads) {
    return UsnResultBoundary(
        [&](UsnJournalResult* result) {
            result->journalIdentifier = journalIdentifier;

            mftlib::platform::AlignedBuffer readBuffer;
            if (!TryAllocateReadBuffer(readBuffer, result)) {
                return result;
            }

            constexpr uint64_t initialCapacity = 1024;
            uint64_t capacity = initialCapacity;
            result->entries = reinterpret_cast<UsnJournalEntry*>(AllocatePages(capacity * sizeof(UsnJournalEntry)));
            if (result->entries == nullptr) {
                SetErrorMessage(result->errorMessage, L"Failed to allocate entry array");
                return result;
            }

            auto readData = MakeReadRequest(startUsn, journalIdentifier, 0);
            ThrowInjectedException(ExceptionTestPoint::UsnProcessing);

            int64_t nextUsn = startUsn;

            // maximumBufferReads == 0 reads to the journal tip; otherwise at most that many 64 KB buffers.
            for (uint32_t reads = 0; maximumBufferReads == 0 || reads < maximumBufferReads; reads++) {
                readData.StartUsn = nextUsn;

                DWORD bytesReturned = 0;
                const BOOL success = UsnDeviceIoControl(
                    volumeHandle, FSCTL_READ_USN_JOURNAL, IoBuffer{&readData, static_cast<DWORD>(sizeof(readData))},
                    IoBuffer{readBuffer.data(), UsnReadBufferSize}, &bytesReturned, nullptr);
                if (success == 0) {
                    ApplyUsnReadError(result, GetLastError(), L"FSCTL_READ_USN_JOURNAL failed");
                    break;
                }

                if (bytesReturned < sizeof(int64_t)) {
                    break;
                }

                int64_t bufferNextUsn;
                memcpy(&bufferNextUsn, readBuffer.data(), sizeof(int64_t));

                uint64_t bufferRecordCount = 0;
                if (!TryCountUsnRecords(result, readBuffer.data(), bytesReturned, nextUsn, bufferRecordCount)) {
                    break;
                }

                if (bufferNextUsn == nextUsn) {
                    break;
                }

                bool grown = true;
                ForEachUsnRecord(readBuffer.data(), bytesReturned, [&](const USN_RECORD_V2* usnRecord) {
                    grown = result->entryCount < capacity || GrowUsnEntries(result, capacity);
                    if (grown) {
                        CopyUsnRecordToEntry(result->entries[result->entryCount], usnRecord);
                        result->entryCount++;
                    }
                    return grown;
                });
                if (!grown) {
                    result->nextUsn = nextUsn;
                    return result;
                }
                nextUsn = bufferNextUsn;
            }

            result->nextUsn = nextUsn;
            return result;
        },
        startUsn);
}

EXPORT void FreeUsnJournalResult(const UsnJournalResult* result) {
    NoteUsnResultFree();
    if (const std::unique_ptr<const UsnJournalResult> owned(result); owned != nullptr && owned->entries != nullptr) {
        VirtualFree(owned->entries, 0, MEM_RELEASE);
    }
}

// NOLINTNEXTLINE(bugprone-easily-swappable-parameters): C-ABI export, fixed C# P/Invoke signature
EXPORT UsnJournalResult* WatchUsnJournalBatchCancelable(const HANDLE volumeHandle, const int64_t startUsn,
                                                        const uint64_t journalIdentifier,
                                                        const HANDLE cancellationEvent) {
    return UsnResultBoundary(
        [&](UsnJournalResult* result) {
            result->journalIdentifier = journalIdentifier;
            result->nextUsn = startUsn;

            mftlib::platform::AlignedBuffer readBuffer;
            if (!TryAllocateReadBuffer(readBuffer, result)) {
                return result;
            }

            auto readData = MakeReadRequest(startUsn, journalIdentifier, 1);

            OVERLAPPED overlapped{};
            overlapped.hEvent = ShouldFailAllocation() ? nullptr : CreateEventW(nullptr, TRUE, FALSE, nullptr);
            const NativeScopeExit event([&] {
                if (overlapped.hEvent != nullptr) {
                    CloseHandle(overlapped.hEvent);
                }
            });
            if (overlapped.hEvent == nullptr) {
                SetErrorMessage(result->errorMessage, L"Failed to create event. Error: %lu", GetLastError());
                return result;
            }
            ThrowInjectedException(ExceptionTestPoint::UsnProcessing);

            DWORD bytesReturned = 0;
            BOOL success = UsnDeviceIoControl(
                volumeHandle, FSCTL_READ_USN_JOURNAL, IoBuffer{&readData, static_cast<DWORD>(sizeof(readData))},
                IoBuffer{readBuffer.data(), UsnReadBufferSize}, &bytesReturned, &overlapped);

            DWORD error = success != FALSE ? ERROR_SUCCESS : GetLastError();
            if (success == FALSE && error == ERROR_IO_PENDING) {
                success = CompleteWatchRead(volumeHandle, &overlapped, &bytesReturned, cancellationEvent);
                error = success != FALSE ? ERROR_SUCCESS : GetLastError();
            }
            if (success == FALSE) {
                // ERROR_OPERATION_ABORTED is the CancelIoEx-driven stop and returns an empty result so the managed
                // iterator can end the stream normally.
                if (error != ERROR_OPERATION_ABORTED) {
                    ApplyUsnReadError(result, error, L"FSCTL_READ_USN_JOURNAL watch failed");
                }
                return result;
            }

            PopulateWatchEntries(result, readBuffer.data(), bytesReturned);
            return result;
        },
        startUsn);
}

EXPORT BOOL CancelUsnJournalWatch(const HANDLE volumeHandle) {
    const BOOL foundRequest = CancelIoEx(volumeHandle, nullptr);
    NoteUsnWatchCancel(volumeHandle, foundRequest);
    return foundRequest;
}
}

#endif  // _WIN32

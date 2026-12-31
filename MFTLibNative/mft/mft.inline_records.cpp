// Part of the mft component. Included by mft.cpp; do not compile directly.
#ifndef AISLOP_TU_FRAGMENT
    #error "mft.inline_records.cpp is a fragment included by mft.cpp; do not compile it directly"
#endif

#ifdef _WIN32

    #include <algorithm>
    #include <cstddef>
    #include <cstring>
    #include <memory>
    #include <new>
    #include <optional>

    #include "../framework.h"
    #include "../ntfs.h"
    #include "../mft_api.h"
    #include "../internal.h"
    #include "mft.internal.h"
    #include "mft.inline_content.h"

namespace {

constexpr size_t kFileRecordOutputHeaderBytes = offsetof(NTFS_FILE_RECORD_OUTPUT_BUFFER, FileRecordBuffer);

struct ControlBuffer {
    void* data = nullptr;
    DWORD size = 0;
};

// One control code of a file record reader: answered by the test source when one is armed, otherwise by the volume.
// Returns ERROR_SUCCESS or why it failed.
DWORD QueryVolumeControl(HANDLE volumeHandle, DWORD controlCode, ControlBuffer input, ControlBuffer output,
                         DWORD* returned) {
    *returned = 0;
    if (const FileRecordControlSource source = ArmedFileRecordControlSource(); source != nullptr) {
        return source(controlCode, input.data, input.size, output.data, output.size, returned);
    }
    return DeviceIoControl(volumeHandle, controlCode, input.data, input.size, output.data, output.size, returned,
                           nullptr) != 0
               ? ERROR_SUCCESS
               : GetLastError();
}

// Asks the mounted file system for one record and writes its bytes to target. The call answers with the nearest lower
// record in use when the one asked for is free, so another record's number means free: target is then zero-filled, as a
// slot that was never written reads. False when the call fails or answers with anything but one whole record.
bool QueryFileRecord(const MftInlineReader& reader, uint64_t recordNumber, uint8_t* target) {
    NTFS_FILE_RECORD_INPUT_BUFFER input{};
    input.FileReferenceNumber.QuadPart = static_cast<LONGLONG>(recordNumber);
    const auto outputSize = static_cast<DWORD>(kFileRecordOutputHeaderBytes + reader.recordSize);
    DWORD returned = 0;
    if (QueryVolumeControl(reader.volume.handle, FSCTL_GET_NTFS_FILE_RECORD, {&input, sizeof(input)},
                           {reader.controlOutput.data(), outputSize}, &returned) != ERROR_SUCCESS ||
        returned < kFileRecordOutputHeaderBytes) {
        return false;
    }
    const auto* output = reinterpret_cast<const NTFS_FILE_RECORD_OUTPUT_BUFFER*>(reader.controlOutput.data());
    MFT_SEGMENT_REFERENCE reference{};
    memcpy(&reference, &output->FileReferenceNumber, sizeof(reference));
    if (SegmentNumber(reference) != recordNumber) {
        memset(target, 0, reader.recordSize);
        return true;
    }
    if (output->FileRecordLength != reader.recordSize || returned < outputSize) {
        return false;
    }
    memcpy(target, output->FileRecordBuffer, reader.recordSize);
    return true;
}

// Reads whole records one call each. Stops at the first that fails, so what arrived is the records before it.
size_t ReadFileRecords(const MftInlineReader& reader, uint64_t sourceOffset, uint8_t* target, size_t byteCount) {
    size_t arrived = 0;
    while (arrived < byteCount &&
           QueryFileRecord(reader, (sourceOffset + arrived) / reader.recordSize, target + arrived)) {
        arrived += reader.recordSize;
    }
    return arrived;
}

MftInlineReader* OpenFileRecordReader(HANDLE volumeHandle, MftInlineReaderInfo* info) {
    NTFS_VOLUME_DATA_BUFFER volumeData{};
    DWORD returned = 0;
    const DWORD error = QueryVolumeControl(volumeHandle, FSCTL_GET_NTFS_VOLUME_DATA, {nullptr, 0},
                                           {&volumeData, sizeof(volumeData)}, &returned);
    if (error != ERROR_SUCCESS || returned < sizeof(volumeData)) {
        SetErrorMessage(info->errorMessage, L"Failed to query the NTFS volume data. Error: %lu", error);
        return nullptr;
    }
    if (!IsSupportedRecordSize(volumeData.BytesPerFileRecordSegment)) {
        SetErrorMessage(info->errorMessage, L"The NTFS volume reports an unsupported MFT record size: %lu",
                        volumeData.BytesPerFileRecordSegment);
        return nullptr;
    }
    std::unique_ptr<MftInlineReader> reader(ShouldFailAllocation() ? nullptr : new (std::nothrow) MftInlineReader());
    if (reader == nullptr) {
        SetErrorMessage(info->errorMessage, L"Failed to allocate file record reader");
        return nullptr;
    }
    reader->recordSize = volumeData.BytesPerFileRecordSegment;
    reader->totalRecords =
        static_cast<uint64_t>((std::max)(volumeData.MftValidDataLength.QuadPart, LONGLONG{0})) / reader->recordSize;
    // The call addresses records by number, so the MFT is one segment wherever its runs lie.
    reader->segments.push_back({0, reader->totalRecords * reader->recordSize, 0});
    reader->coalesceGapBytes = 0;
    reader->fixupsApplied = true;
    reader->controlOutput.Reserve(kFileRecordOutputHeaderBytes + reader->recordSize);
    reader->read = ReadFileRecords;
    reader->volume.handle = volumeHandle;
    info->totalRecords = reader->totalRecords;
    return reader.release();
}

}  // namespace

extern "C" {
// Opens a reader that asks the mounted file system for its current copy of each record, so an answer includes changes
// NTFS has not written to disk, and no raw volume read flushes them. Returns null, with info->errorMessage saying why,
// when the handle is not a mounted NTFS volume. The reader borrows the handle, which must stay open until
// CloseMftInlineReader.
EXPORT MftInlineReader* OpenMftFileRecordReader(HANDLE volumeHandle, MftInlineReaderInfo* info) {
    if (info == nullptr) {
        return nullptr;
    }
    *info = MftInlineReaderInfo{};
    return NativeBoundary(
        [&] {
            ThrowInjectedException(ExceptionTestPoint::InlineReaderOpen);
            return OpenFileRecordReader(volumeHandle, info);
        },
        [&](const wchar_t* message) -> MftInlineReader* {
            SetErrorMessage(info->errorMessage, message);
            return nullptr;
        });
}
}

#endif  // _WIN32

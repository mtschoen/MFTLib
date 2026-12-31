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
    #include <vector>

    #include "../framework.h"
    #include "../ntfs.h"
    #include "../mft_api.h"
    #include "../internal.h"
    #include "mft.internal.h"
    #include "mft.inline_content.h"

namespace {

constexpr size_t kMaximumNameUnits = 255;
constexpr size_t kFileRecordOutputHeaderBytes = offsetof(NTFS_FILE_RECORD_OUTPUT_BUFFER, FileRecordBuffer);

// The first and the largest buffer one file's links are asked into. NTFS allows a file 1,024 links of at most 255
// UTF-16 units, which with their entry headers fit well inside the largest.
constexpr DWORD kFirstLinkBufferBytes = 64 * 1024;
constexpr DWORD kMaximumLinkBufferBytes = 1024 * 1024;

using mftlib::inline_content::LinkQueryOutcome;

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

// Copies the structure at offset out of an answer of size bytes. False when it does not lie inside the answer.
template <typename Structure>
bool CopyAt(const uint8_t* answer, size_t size, size_t offset, size_t structureBytes, Structure* structure) {
    if (offset > size || structureBytes > size - offset) {
        return false;
    }
    memcpy(structure, answer + offset, structureBytes);
    return true;
}

// Collects the links of the one file entry at entryOffset. False when an entry does not lie inside the answer.
bool CollectLinks(const uint8_t* answer, size_t size, size_t entryOffset, const FILE_LAYOUT_ENTRY& entry,
                  std::vector<LinkName>* links) {
    constexpr size_t kNameHeaderBytes = offsetof(FILE_LAYOUT_NAME_ENTRY, FileName);
    size_t offset = entryOffset;
    size_t step = entry.FirstNameOffset;
    while (step != 0) {
        offset += step;
        FILE_LAYOUT_NAME_ENTRY name{};
        if (!CopyAt(answer, size, offset, kNameHeaderBytes, &name) || name.FileNameLength % sizeof(WCHAR) != 0 ||
            name.FileNameLength > kMaximumNameUnits * sizeof(WCHAR) ||
            name.FileNameLength > size - offset - kNameHeaderBytes) {
            return false;
        }
        if (name.Flags != kDosOnlyNamespace) {
            links->push_back({name.ParentFileReferenceNumber,
                              reinterpret_cast<const WCHAR*>(answer + offset + kNameHeaderBytes),
                              static_cast<uint16_t>(name.FileNameLength / sizeof(WCHAR))});
        }
        step = name.NextNameOffset;
    }
    return true;
}

// Whether the record a file reference names is free or carries another sequence number by now.
bool IsFileGone(MftInlineReader& reader, uint64_t fileReference) {
    reader.extensionScratch.Reserve(reader.recordSize);
    MFT_SEGMENT_REFERENCE reference{};
    memcpy(&reference, &fileReference, sizeof(reference));
    if (!QueryFileRecord(reader, SegmentNumber(reference), reader.extensionScratch.data())) {
        return false;
    }
    const auto* header = reinterpret_cast<const FILE_RECORD_SEGMENT_HEADER*>(reader.extensionScratch.data());
    return (header->Flags & kRecordInUse) == 0 || header->SequenceNumber != reference.SequenceNumber;
}

// Asks the mounted file system for the links of one file (FSCTL_QUERY_FILE_LAYOUT limited to its file reference), which
// it answers from its current state without opening the file. An answer about no file, or about another one, is Gone
// only when the record itself confirms it.
LinkQueryOutcome QueryLinks(MftInlineReader& reader, uint64_t fileReference, std::vector<LinkName>* links) {
    QUERY_FILE_LAYOUT_INPUT input{};
    input.FilterEntryCount = 1;
    input.Flags = QUERY_FILE_LAYOUT_RESTART | QUERY_FILE_LAYOUT_INCLUDE_NAMES;
    input.FilterType = QUERY_FILE_LAYOUT_FILTER_TYPE_FILEID;
    input.Filter.FileReferenceRanges[0] = {fileReference, fileReference};
    DWORD error = ERROR_INSUFFICIENT_BUFFER;
    DWORD returned = 0;
    for (DWORD size = kFirstLinkBufferBytes; error == ERROR_INSUFFICIENT_BUFFER && size <= kMaximumLinkBufferBytes;
         size *= 2) {
        reader.linkOutput.Reserve(size);
        error = QueryVolumeControl(reader.volume.handle, FSCTL_QUERY_FILE_LAYOUT, {&input, sizeof(input)},
                                   {reader.linkOutput.data(), size}, &returned);
    }
    const uint8_t* answer = reader.linkOutput.data();
    QUERY_FILE_LAYOUT_OUTPUT output{};
    if (error != ERROR_SUCCESS && error != ERROR_HANDLE_EOF) {
        return LinkQueryOutcome::Failed;
    }
    if (error == ERROR_SUCCESS && !CopyAt(answer, returned, 0, sizeof(output), &output)) {
        return LinkQueryOutcome::Failed;
    }
    FILE_LAYOUT_ENTRY entry{};
    if (output.FileEntryCount != 0 && !CopyAt(answer, returned, output.FirstFileOffset, sizeof(entry), &entry)) {
        return LinkQueryOutcome::Failed;
    }
    if (output.FileEntryCount == 0 || entry.FileReferenceNumber != fileReference) {
        return IsFileGone(reader, fileReference) ? LinkQueryOutcome::Gone : LinkQueryOutcome::Failed;
    }
    return CollectLinks(answer, returned, output.FirstFileOffset, entry, links) ? LinkQueryOutcome::Listed
                                                                                : LinkQueryOutcome::Failed;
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
    reader->queryLinks = QueryLinks;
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

// Part of the mft component. Included by mft.cpp; do not compile directly.
#ifndef AISLOP_TU_FRAGMENT
    #error "mft.file_layout.cpp is a fragment included by mft.cpp; do not compile it directly"
#endif

#ifdef _WIN32
// Offsets read by MftFileLayout in the caller-owned buffer.
static_assert(sizeof(QUERY_FILE_LAYOUT_OUTPUT) == 16);
static_assert(offsetof(FILE_LAYOUT_ENTRY, FileAttributes) == 12);
static_assert(offsetof(FILE_LAYOUT_ENTRY, FileReferenceNumber) == 16);
static_assert(offsetof(FILE_LAYOUT_ENTRY, FirstNameOffset) == 24);
static_assert(offsetof(FILE_LAYOUT_ENTRY, FirstStreamOffset) == 28);
static_assert(offsetof(FILE_LAYOUT_ENTRY, ExtraInfoOffset) == 32);
static_assert(offsetof(FILE_LAYOUT_INFO_ENTRY, Usn) == 48);
static_assert(offsetof(FILE_LAYOUT_NAME_ENTRY, FileName) == 24);
static_assert(offsetof(STREAM_LAYOUT_ENTRY, NextStreamOffset) == 4);
static_assert(offsetof(STREAM_LAYOUT_ENTRY, EndOfFile) == 24);
static_assert(offsetof(STREAM_LAYOUT_ENTRY, AttributeTypeCode) == 36);
static_assert(offsetof(STREAM_LAYOUT_ENTRY, StreamIdentifierLength) == 44);
static_assert(offsetof(STREAM_LAYOUT_ENTRY, StreamIdentifier) == 48);

extern "C" EXPORT uint32_t QueryMftFileLayout(HANDLE volumeHandle, uint64_t fileReference, void* buffer, uint32_t size,
                                              uint32_t* bytesReturned) {
    QUERY_FILE_LAYOUT_INPUT input{};
    input.FilterEntryCount = 1;
    // EOF is in the stream header; omitting extents keeps fragmented files cheap to query.
    input.Flags = QUERY_FILE_LAYOUT_RESTART | QUERY_FILE_LAYOUT_INCLUDE_NAMES | QUERY_FILE_LAYOUT_INCLUDE_EXTRA_INFO |
                  QUERY_FILE_LAYOUT_INCLUDE_STREAMS | QUERY_FILE_LAYOUT_INCLUDE_STREAMS_WITH_NO_CLUSTERS_ALLOCATED;
    input.FilterType = QUERY_FILE_LAYOUT_FILTER_TYPE_FILEID;
    input.Filter.FileReferenceRanges[0] = {fileReference, fileReference};
    DWORD returned = 0;
    DWORD error = ERROR_SUCCESS;
    if (const auto source = ArmedFileRecordControlSource(); source != nullptr) {
        error = source(FSCTL_QUERY_FILE_LAYOUT, &input, sizeof(input), buffer, size, &returned);
    } else if (!DeviceIoControl(volumeHandle, FSCTL_QUERY_FILE_LAYOUT, &input, sizeof(input), buffer, size, &returned,
                                nullptr)) {
        error = GetLastError();
    }
    *bytesReturned = returned;
    return error;
}
#endif

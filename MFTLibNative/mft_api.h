#pragma once
#include <cstddef>
#include <cstdint>

#ifndef EXPORT
    #ifdef _WIN32
        #define EXPORT __declspec(dllexport)
    #else
        #define EXPORT __attribute__((visibility("default")))
    #endif
#endif

constexpr uint32_t MFT_NATIVE_ABI_VERSION = 19;

// One UTF-16 code unit of a native error message. wchar_t is 16 bits on Windows and 32 bits
// elsewhere, so the result structs declare their message buffers in this type and keep one
// layout on every platform.
#ifdef _WIN32
using MftMessageChar = wchar_t;
#else
using MftMessageChar = char16_t;
#endif

// Units in every native error message buffer.
constexpr size_t MFT_ERROR_MESSAGE_UNITS = 256;

// Parser-synthesized, not an on-disk NTFS record flag. The flags field carries the
// raw FILE_RECORD_SEGMENT_HEADER flags in the low bits; the parser sets this top
// bit when a non-directory record has
// no unnamed $DATA attribute in its base segment, so the size column holds zero
// because the size is unknown rather than because the file is empty.
constexpr uint16_t MFT_ENTRY_FLAG_SIZE_UNKNOWN = 0x8000;

// Receives the callbackContext the caller passed beside it, unchanged, so the caller can route the
// report without a closure.
using MftProgressCallback = void (*)(void* context, uint64_t recordsScanned, uint64_t totalRecords, double elapsedMs);

// Caller-owned, kept in place for the whole parse call. The caller may write either field while
// the parse runs; the parser only reads them, atomically. cancelRequested nonzero asks the parse
// to stop. parseThreadAllowance is the thread count for each chunk, read at the start of the
// chunk: 0 means every processor, any other value is clamped to [1, processors].
struct MftParseControl {
    int32_t cancelRequested;
    int32_t parseThreadAllowance;
};

static_assert(sizeof(MftParseControl) == 8, "MftParseControl is two 32-bit fields");
static_assert(offsetof(MftParseControl, cancelRequested) == 0, "cancelRequested leads MftParseControl");
static_assert(offsetof(MftParseControl, parseThreadAllowance) == 4, "parseThreadAllowance follows cancelRequested");
static_assert(alignof(MftParseControl) == alignof(int32_t),
              "MftParseControl fields are shared 32-bit loads and need natural alignment");

#pragma pack(push, 1)

struct MftCompactEntry {
    uint64_t recordNumber;
    uint64_t parentRecordNumber;
    uint64_t stringOffset;  // UTF-16 code units from the selected pool base
    uint32_t fileAttributes;
    uint16_t flags;
    uint16_t stringLength;    // UTF-16 code units; zero is valid
    int64_t size;             // bytes; zero for a directory or a size-unknown record
    int64_t modifiedTime;     // FILETIME, 100-nanosecond intervals since 1601-01-01 UTC
    uint16_t sequenceNumber;  // NTFS record sequence; combined with recordNumber it is the file reference
    // Sequence the record's chosen name attribute stores in its parent reference; the parent record
    // number is parentRecordNumber. Emitted for every entry, whatever the scan flags.
    uint16_t parentSequenceNumber;
};

static_assert(sizeof(MftCompactEntry) == 52, "MftCompactEntry is the 52-byte packed row the managed side reads");
static_assert(offsetof(MftCompactEntry, parentSequenceNumber) == 50,
              "parentSequenceNumber is the last field of MftCompactEntry");

// One more name of a file whose first name an MftCompactEntry carries. Only a streaming parse whose sink
// takes links emits these: one per further non-DOS $FILE_NAME, so a file with one name emits none.
struct MftCompactLink {
    uint64_t recordNumber;  // the base record the name belongs to
    uint64_t parentRecordNumber;
    uint64_t stringOffset;  // UTF-16 code units from the selected pool base
    uint16_t stringLength;
    // The base record's sequence number, or for a name from an extension record the sequence that record's
    // base reference carries: a consumer drops a link whose file has another sequence.
    uint16_t sequenceNumber;
    uint16_t parentSequenceNumber;
};

static_assert(sizeof(MftCompactLink) == 30, "MftCompactLink is the 30-byte packed row the managed side reads");
static_assert(offsetof(MftCompactLink, parentSequenceNumber) == 28,
              "parentSequenceNumber is the last field of MftCompactLink");

struct MftParseResult {
    uint64_t totalRecords;
    uint64_t usedRecords;
    MftCompactEntry* entries;
    // NOLINTNEXTLINE(modernize-avoid-c-arrays)
    MftMessageChar errorMessage[MFT_ERROR_MESSAGE_UNITS];
    // Performance counters (milliseconds)
    double ioTimeMs;
    double fixupTimeMs;
    double parseTimeMs;
    double totalTimeMs;
    uint16_t* entryStrings;
    uint64_t entryStringUnits;
    uint32_t entryStride;
    uint32_t cancelled;  // 1 when the parse stopped because MftParseControl::cancelRequested was set
    // 1 when the content of a file input was rejected and errorMessage says why: an empty file, an
    // unsupported record size, a partial final record, an invalid fixup on an allocated record, or
    // input that could not be read completely.
    uint32_t invalidInput;
    // Allocated record slots a volume scan passed over because it could not decode them: a signature other
    // than FILE, an invalid fixup, or a malformed attribute or attribute chain. They have no row in the
    // result. Always 0 for a file input, where an invalid fixup fails the parse and the rest are not counted.
    uint64_t omittedRecords;
};

// The $DATA size an allocated extension record carries for its base record. A streaming parse
// delivers these after its last slice; the consumer applies one to the base row only when the
// row exists, its sequence number matches, it is not a directory and its size is still unknown.
struct MftExtensionDataSize {
    uint64_t baseRecordNumber;
    int64_t size;
    uint16_t baseSequenceNumber;
};

static_assert(sizeof(MftExtensionDataSize) == 18, "MftExtensionDataSize is the 18-byte packed size record");

// A streaming parse hands each parsed slice to slice, in record order, instead of collecting it
// into the result. entries and strings are valid only for the duration of the call; a string
// offset counts UTF-16 units from strings. Once every chunk is parsed, one last slice carries the
// bases whose only non-DOS name lives in an extension record, then extensions receives the
// extension data sizes. A function that returns nonzero stops the parse, which then reports
// cancelled. Every function runs on the thread that called the parse.
//
// A non-null links asks for every name of each file instead of one. A file's entry keeps the name the
// parse would give it anyway, and each other non-DOS name is one link, delivered once per (record,
// sequence, parent reference, name): the further names of a base record follow the slice that carries
// its entry, and the names extension records hold follow the extension data sizes, in batches. A link
// from an extension record may name a record that has no entry, is not in use or carries another
// sequence, so the consumer keeps a link only for an in-use entry of that sequence. linkStride is
// sizeof(MftCompactLink); links and strings are valid only for the duration of the call.
using MftSliceSinkFunction = int32_t (*)(void* context, const MftCompactEntry* entries, uint64_t entryCount,
                                         const uint16_t* strings, uint64_t stringUnits);
using MftExtensionSinkFunction = int32_t (*)(void* context, const MftExtensionDataSize* sizes, uint64_t count);
using MftLinkSinkFunction = int32_t (*)(void* context, const MftCompactLink* links, uint64_t linkCount,
                                        uint32_t linkStride, const uint16_t* strings, uint64_t stringUnits);

struct MftParseSink {
    MftSliceSinkFunction slice;
    MftExtensionSinkFunction extensions;
    MftLinkSinkFunction links;  // null: one name per file
    void* context;
};

// An opened MFT dump file: created by OpenMftDumpInput, read by ParseMftDumpInput, released by
// CloseMftDumpInput. Opaque to the caller.
struct MftDumpInput;

// What OpenMftDumpInput found. errorMessage is empty exactly when the open returned an input;
// invalidInput is 1 when the file opened but its content was rejected.
struct MftDumpInputInfo {
    uint64_t lengthBytes;
    uint32_t recordSize;
    uint32_t invalidInput;
    // NOLINTNEXTLINE(modernize-avoid-c-arrays)
    MftMessageChar errorMessage[MFT_ERROR_MESSAGE_UNITS];
};

// What a read of one MFT record's resident content found. The values are the managed
// InlineContentOutcome order.
enum MftInlineOutcome : uint8_t {
    // The complete unnamed resident $DATA of the base record, possibly empty.
    MftInlineReturned = 0,
    // Nonresident, compressed, encrypted or sparse data, a directory, a reparse point, an extension
    // record, an $ATTRIBUTE_LIST, or no unnamed $DATA or more than one in the base record.
    MftInlineNotInline = 1,
    // The record is free, past the end of the MFT, or carries another sequence number.
    MftInlineSuperseded = 2,
    // The record failed its fixup or structure checks, its own read failed or came up short, or it
    // does not lie inside one run of the $MFT and so cannot be read as one piece.
    MftInlineUnreadable = 3
};

// What a request asks of its record.
enum MftInlineKind : uint8_t {
    // The unnamed resident $DATA, judged as MftInlineOutcome describes.
    MftInlineKindContent = 0,
    // The name and parent a scan gives the file: the first non-DOS $FILE_NAME of the in-use base record or, when
    // the base holds none, the one with the lowest parent file reference, then the lowest name by UTF-16 unit, of
    // those in its extension records. The extension records come from a resident $ATTRIBUTE_LIST; for a nonresident
    // one a mounted volume's reader asks NTFS for the file's links. MftInlineReturned content is the 8-byte parent
    // file reference followed by the name's UTF-16 units; MftInlineSuperseded is as for content; every other shape,
    // including an extension record read or link query that fails, and a nonresident $ATTRIBUTE_LIST met by any other
    // reader, is MftInlineUnreadable.
    MftInlineKindFileName = 1
};

// One wanted record. The caller fills recordNumber, expectedSequenceNumber and kind; the read fills
// outcome and, for MftInlineReturned, the content's place in the caller's buffer.
struct MftInlineRequest {
    uint64_t recordNumber;
    uint32_t expectedSequenceNumber;
    uint32_t outcome;
    uint64_t contentOffset;
    uint32_t contentLength;
    uint32_t kind;
};

static_assert(sizeof(MftInlineRequest) == 32, "MftInlineRequest is the 32-byte request the managed side fills");
static_assert(offsetof(MftInlineRequest, outcome) == 12, "outcome follows expectedSequenceNumber");
static_assert(offsetof(MftInlineRequest, contentOffset) == 16, "contentOffset follows outcome");

// An opened reader of specific MFT records: built by OpenMftInlineReader for a volume or image
// handle, by OpenMftFileRecordReader for a mounted volume the file system answers for (Windows only), or by
// OpenMftDumpInlineReader for an opened dump, used by one thread at a time, and
// released by CloseMftInlineReader. It borrows the handle or the dump input, which must outlive it.
struct MftInlineReader;

// What opening a reader found. errorMessage is empty exactly when the open returned a reader.
struct MftInlineReaderInfo {
    uint64_t totalRecords;
    // NOLINTNEXTLINE(modernize-avoid-c-arrays)
    MftMessageChar errorMessage[MFT_ERROR_MESSAGE_UNITS];
};

// What one ReadMftInlineContent call is asked: answer requests[startIndex, requestCount) in ascending
// record order, placing returned content in buffer (at least MFT_INLINE_MINIMUM_BUFFER_BYTES). control
// may be null; its cancelRequested ends the call between reads. salvageEnd is the salvageEnd the previous call's
// result reported, or zero for none: requests below it belong to a group read that failed or came up short, so this
// call skips the group read and rereads each record on its own. It is trusted like startIndex apart from a range
// check (zero, or above startIndex and at most requestCount, else the call fails as invalid arguments): a wrong
// value changes how many reads a call makes, never what a record answers.
struct MftInlineReadCall {
    MftInlineRequest* requests;
    uint64_t requestCount;
    uint64_t startIndex;
    uint8_t* buffer;
    uint64_t bufferLength;
    const MftParseControl* control;
    uint64_t salvageEnd;
};

// What one ReadMftInlineContent call did. nextRequest is the exclusive end of the answered prefix, equal to
// requestCount when the whole array is answered. salvageEnd is zero, or the exclusive end to reuse whenever a short
// or failed group still has unanswered requests, including a buffer-limited return; the caller hands it back in the
// next call, which rereads single records below it.
struct MftInlineReadResult {
    uint64_t nextRequest;
    uint64_t bytesUsed;
    uint64_t readCalls;
    uint64_t bytesRead;
    uint64_t salvageEnd;
    uint32_t cancelled;
    // 1 when the call failed (invalid arguments, unordered requests or a native fault); errorMessage says why.
    uint32_t failed;
    // NOLINTNEXTLINE(modernize-avoid-c-arrays)
    MftMessageChar errorMessage[MFT_ERROR_MESSAGE_UNITS];
};

// The smallest content buffer a read accepts: no resident value is larger than one record.
constexpr uint64_t MFT_INLINE_MINIMUM_BUFFER_BYTES = 65536;

static_assert(sizeof(MftInlineReadCall) == 4 * sizeof(uint64_t) + 3 * sizeof(void*),
              "MftInlineReadCall is three pointers and four 64-bit fields, packed");
static_assert(sizeof(MftInlineReaderInfo) == 8 + 2 * MFT_ERROR_MESSAGE_UNITS,
              "MftInlineReaderInfo is a 64-bit count and 256 UTF-16 message units");
static_assert(sizeof(MftInlineReadResult) == 48 + 2 * MFT_ERROR_MESSAGE_UNITS,
              "MftInlineReadResult is five 64-bit counters, two 32-bit fields and 256 UTF-16 message units");

struct UsnJournalEntry {
    uint64_t recordNumber;        // file reference number (lower 48 bits)
    uint64_t parentRecordNumber;  // parent file reference number (lower 48 bits)
    int64_t usn;                  // USN of this record
    int64_t timestamp;            // FILETIME as int64
    uint32_t reason;              // USN_REASON_* flags
    uint32_t fileAttributes;      // Win32 FILE_ATTRIBUTE_* flags
    uint16_t fileNameLength;      // wchar_t count
    // NOLINTNEXTLINE(modernize-avoid-c-arrays)
    wchar_t fileName[260];  // MAX_PATH, null-terminated
    uint16_t sequenceNumber;
};

struct UsnJournalResult {
    uint64_t entryCount;
    UsnJournalEntry* entries;    // array, owned by native side
    int64_t nextUsn;             // cursor for next read
    uint64_t journalIdentifier;  // journal identifier for staleness detection
    // NOLINTNEXTLINE(modernize-avoid-c-arrays)
    MftMessageChar errorMessage[MFT_ERROR_MESSAGE_UNITS];
};

static_assert(sizeof(MftParseResult) == 588 + 2 * sizeof(void*),
              "MftParseResult is the 588 bytes of counters and 256 UTF-16 message units around two pointers");
static_assert(sizeof(MftDumpInputInfo) == 528,
              "MftDumpInputInfo is a 64-bit length, two 32-bit fields and 256 UTF-16 message units");
#ifdef _WIN32
static_assert(sizeof(UsnJournalEntry) == 564,
              "UsnJournalEntry is 42 bytes of fields, 260 UTF-16 units and a sequence number");
#endif
static_assert(sizeof(UsnJournalResult) == 536 + sizeof(UsnJournalEntry*),
              "UsnJournalResult is three 64-bit fields, a pointer and 256 UTF-16 message units");

#pragma pack(pop)

extern "C" {
EXPORT uint32_t GetMftNativeAbiVersion();
EXPORT MftParseResult* ParseMftRecordsWithProgress(void* volumeHandle, uint32_t includeFreed,
                                                   uint32_t bufferSizeRecords, const MftParseControl* control,
                                                   MftProgressCallback callback, void* callbackContext);
EXPORT MftParseResult* ParseMftRecordsStreaming(void* volumeHandle, uint32_t includeFreed, uint32_t bufferSizeRecords,
                                                const MftParseControl* control, MftProgressCallback callback,
                                                void* callbackContext, const MftParseSink* sink);
EXPORT void FreeMftResult(MftParseResult* result);
EXPORT MftDumpInput* OpenMftDumpInput(const char* filePathUtf8, MftDumpInputInfo* info);
EXPORT MftParseResult* ParseMftDumpInput(const MftDumpInput* input, uint32_t bufferSizeRecords,
                                         const MftParseControl* control, MftProgressCallback callback,
                                         void* callbackContext);
EXPORT MftParseResult* ParseMftDumpInputStreaming(const MftDumpInput* input, uint32_t bufferSizeRecords,
                                                  const MftParseControl* control, MftProgressCallback callback,
                                                  void* callbackContext, const MftParseSink* sink);
EXPORT void CloseMftDumpInput(MftDumpInput* input);
EXPORT MftInlineReader* OpenMftInlineReader(void* volumeHandle, MftInlineReaderInfo* info);
#ifdef _WIN32
EXPORT MftInlineReader* OpenMftFileRecordReader(void* volumeHandle, MftInlineReaderInfo* info);
#endif
EXPORT MftInlineReader* OpenMftDumpInlineReader(const MftDumpInput* input, MftInlineReaderInfo* info);
EXPORT void ReadMftInlineContent(MftInlineReader* reader, const MftInlineReadCall* request,
                                 MftInlineReadResult* result);
EXPORT void CloseMftInlineReader(MftInlineReader* reader);
EXPORT bool GenerateSyntheticMftSizedUtf8(const char* filePath, uint64_t recordCount, uint32_t bufferSizeRecords,
                                          uint32_t recordSize);
EXPORT bool GenerateFixtureMftUtf8(const char* filePath);

#ifdef _WIN32
EXPORT UsnJournalResult* ReadUsnJournal(void* volumeHandle, int64_t startUsn, uint64_t journalIdentifier,
                                        uint32_t maximumBufferReads);
EXPORT void FreeUsnJournalResult(const UsnJournalResult* result);
EXPORT UsnJournalResult* WatchUsnJournalBatchCancelable(void* volumeHandle, int64_t startUsn,
                                                        uint64_t journalIdentifier, void* cancellationEvent);
EXPORT int CancelUsnJournalWatch(void* volumeHandle);
#endif
}

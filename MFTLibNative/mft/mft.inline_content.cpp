// Reads the resident $DATA of selected records from a raw volume, image or dump.
#include "pch.h"

#include <algorithm>
// ReSharper disable once CppUnusedIncludeDirective
// aislop-ignore-next-line CppUnusedIncludeDirective -- memcpy below needs this on GCC/Clang
#include <cstring>
#include <limits>
#include <memory>
#include <vector>

#include "../framework.h"
#include "../ntfs.h"
#include "../mft_api.h"
#include "../internal.h"
#include "../core/exception_barrier.h"
#include "mft.internal.h"
#include "mft.inline_content.h"

using namespace mftlib::ntfs::detail;
using namespace mftlib::inline_content;

namespace {

// The most single-record rereads one call makes after a short or failed group read, so a call on failing media
// returns, and lets its answers be published, after a bounded number of reads however large the group was.
constexpr uint64_t kMaximumRereadsPerCall = 256;

#define AISLOP_TU_FRAGMENT_INLINE_CLASSIFY
// NOLINTNEXTLINE(bugprone-suspicious-include) -- component-as-TU pattern, see mft.cpp
#include "mft.inline_classify.cpp"
#undef AISLOP_TU_FRAGMENT_INLINE_CLASSIFY

// The requests [first, end) that one read serves, and the bytes it covers: records in one segment
// whose gaps stay within kCoalesceGapBytes and whose span stays within kMaximumReadBytes.
struct Group {
    uint64_t first = 0;
    uint64_t end = 0;
    uint64_t firstByte = 0;
    uint64_t lastByte = 0;  // exclusive
    const Segment* segment = nullptr;
    // True when no group read was made because an earlier call's group read already failed over these records:
    // every record then takes a single-record read, a one-record group included.
    bool salvage = false;
};

// One ReadMftInlineContent call in progress.
struct Call {
    MftInlineReader* reader = nullptr;
    MftInlineRequest* requests = nullptr;
    uint64_t requestCount = 0;
    uint8_t* buffer = nullptr;
    uint64_t bufferLength = 0;
    const MftParseControl* control = nullptr;
    MftInlineReadResult* result = nullptr;
    uint64_t next = 0;
    uint64_t bytesUsed = 0;
    uint64_t salvageEnd = 0;  // the cursor the caller handed in: requests below it need single-record reads
    uint64_t rereads = 0;     // single-record rereads this call has made

    uint64_t RecordSize() const { return reader->recordSize; }
    uint64_t BufferRemaining() const { return bufferLength - bytesUsed; }
};

// The segment holding bytes [offset, offset + length), or null when they straddle segments or lie
// outside them. The segments ascend and are gap free, so this is a binary search for the last one
// starting at or before offset: every call reads a single group, and a scan from the first run on
// each call would cost every earlier run again.
const Segment* FindSegment(const Call* call, uint64_t offset, uint64_t length) {
    const auto& segments = call->reader->segments;
    uint64_t probes = 0;  // counted locally; only an armed test hook publishes it
    const auto after =
        std::upper_bound(segments.begin(), segments.end(), offset, [&probes](uint64_t value, const Segment& segment) {
            probes++;
            return value < segment.mftOffset;
        });
    NoteInlineSegmentProbes(probes);
    const Segment& segment = *(after - 1);
    return offset + length <= segment.mftOffset + segment.byteCount ? &segment : nullptr;
}

// The group that starts at the call's next request, which is below the end of the MFT, and takes no request at or
// past endLimit.
Group BuildGroup(const Call* call, uint64_t endLimit) {
    const uint64_t recordSize = call->RecordSize();
    Group group;
    group.first = call->next;
    group.end = call->next + 1;
    group.firstByte = call->requests[group.first].recordNumber * recordSize;
    group.lastByte = group.firstByte + recordSize;
    group.segment = FindSegment(call, group.firstByte, recordSize);
    if (group.segment == nullptr) {
        return group;
    }
    const uint64_t segmentEnd = group.segment->mftOffset + group.segment->byteCount;
    while (group.end < endLimit) {
        const uint64_t number = call->requests[group.end].recordNumber;
        // A descending record ends the group, so every record answered from the scratch bytes lies inside them
        // even when a resumed call's requests were reordered after its first call checked them.
        if (number >= call->reader->totalRecords || number < call->requests[group.end - 1].recordNumber) {
            break;
        }
        const uint64_t start = number * recordSize;
        const uint64_t end = start + recordSize;
        const uint64_t gap = start > group.lastByte ? start - group.lastByte : 0;
        if (end > segmentEnd || gap > kCoalesceGapBytes || end - group.firstByte > kMaximumReadBytes) {
            break;
        }
        group.lastByte = (std::max)(group.lastByte, end);
        group.end++;
    }
    return group;
}

// Reads MFT bytes [firstByte, firstByte + byteCount) of the group's segment into the scratch buffer at their place in
// the group, and returns how many valid bytes arrived.
uint64_t ReadGroupBytes(const Call* call, const Group& group, uint64_t firstByte, uint64_t byteCount) {
    MftInlineReader& reader = *call->reader;
    const uint64_t arrived =
        reader.read(reader, group.segment->sourceOffset + (firstByte - group.segment->mftOffset),
                    reader.scratch.data() + (firstByte - group.firstByte), static_cast<size_t>(byteCount));
    call->result->readCalls++;
    call->result->bytesRead += arrived;
    return arrived;
}

// Reads the group's bytes into the reader's scratch buffer as one read and returns the MFT offset where its valid bytes
// end: group.lastByte for a complete read, less for a short or failed one.
uint64_t ReadGroup(const Call* call, const Group& group) {
    call->reader->scratch.Reserve(static_cast<size_t>(group.lastByte - group.firstByte));
    return group.firstByte + ReadGroupBytes(call, group, group.firstByte, group.lastByte - group.firstByte);
}

enum class RecordBytes : uint8_t {
    Present,    // the group read covered the record, or its own reread delivered it
    Absent,     // its own read failed or came up short: the record is Unreadable
    Cancelled,  // cancellation stopped the reread
    Deferred    // the call has made its rereads: the record is left for the next call
};

// Whether the bytes of one record are in the scratch buffer. A record the group read covered is. One it did not is read
// again on its own, a bounded read observed by cancellation, unless the group was that one record and its read was the
// group read, which has then already failed. A call makes at most kMaximumRereadsPerCall rereads.
RecordBytes HaveRecordBytes(Call* call, const Group& group, uint64_t validEnd, uint64_t recordStart) {
    const uint64_t recordSize = call->RecordSize();
    if (recordStart + recordSize <= validEnd) {
        return RecordBytes::Present;
    }
    if (!group.salvage && group.lastByte - group.firstByte == recordSize) {
        return RecordBytes::Absent;
    }
    if (IsCancelRequested(call->control)) {
        return RecordBytes::Cancelled;
    }
    if (call->rereads >= kMaximumRereadsPerCall) {
        return RecordBytes::Deferred;
    }
    call->rereads++;
    return ReadGroupBytes(call, group, recordStart, recordSize) == recordSize ? RecordBytes::Present
                                                                              : RecordBytes::Absent;
}

// Answers the group's requests from its scratch bytes, whose valid bytes end at validEnd. Stops, leaving call->next at
// the first request it did not answer, when the next content would not fit the remaining buffer, the call has made its
// rereads or cancellation stops one. Each record is judged on its own bytes alone, so its answer never depends on which
// records share its group.
void AnswerGroup(Call* call, const Group& group, uint64_t validEnd) {
    uint64_t evaluatedNumber = (std::numeric_limits<uint64_t>::max)();
    RecordEvaluation evaluation;
    for (uint64_t index = group.first; index < group.end; index++) {
        MftInlineRequest& request = call->requests[index];
        if (request.recordNumber != evaluatedNumber) {
            const uint64_t recordStart = request.recordNumber * call->RecordSize();
            const RecordBytes bytes = HaveRecordBytes(call, group, validEnd, recordStart);
            if (bytes == RecordBytes::Present) {
                uint8_t* record = call->reader->scratch.data() + (recordStart - group.firstByte);
                evaluation = EvaluateRecord(*call->reader, record);
            } else if (bytes == RecordBytes::Cancelled) {
                call->result->cancelled = 1;
                return;
            } else if (bytes == RecordBytes::Deferred) {
                return;
            } else {
                evaluation = RecordEvaluation{};  // its own read failed or came up short: Unreadable
            }
            evaluatedNumber = request.recordNumber;
        }
        const MftInlineOutcome outcome = OutcomeFor(evaluation, request.expectedSequenceNumber);
        if (outcome == MftInlineReturned) {
            if (evaluation.contentLength > call->BufferRemaining()) {
                return;
            }
            request.outcome = outcome;
            request.contentOffset = call->bytesUsed;
            request.contentLength = evaluation.contentLength;
            if (evaluation.contentLength != 0) {
                memcpy(call->buffer + call->bytesUsed, evaluation.content, evaluation.contentLength);
            }
            call->bytesUsed += evaluation.contentLength;
        } else {
            request.outcome = outcome;
        }
        call->next = index + 1;
    }
}

// Starts a request's answer as Unreadable with no content, so a request the call never reaches reads as unanswered.
void ResetAnswer(MftInlineRequest* request) {
    request->outcome = MftInlineUnreadable;
    request->contentOffset = 0;
    request->contentLength = 0;
}

bool IsAscending(const MftInlineRequest* requests, uint64_t count) {
    for (uint64_t index = 1; index < count; index++) {
        if (requests[index].recordNumber < requests[index - 1].recordNumber) {
            return false;
        }
    }
    return true;
}

// Answers requests from startIndex until one group has been read, so a caller sees the answers of every read as soon
// as it completes. Requests that need no read (past the end of the MFT, or straddling two runs) are answered on the
// way, without I/O: a call makes one run lookup per distinct record it meets before its one group read, and a request
// for the record just found straddling is answered without searching again. A short or failed group read adds one
// bounded read per record it did not deliver, inside the same call, up to kMaximumRereadsPerCall; the call then
// returns and reports a salvage cursor, the end of the group's requests, which the caller hands back so the next call
// skips the group read and rereads the remaining records. The first call of a request array (startIndex 0) checks
// the order of the whole array once.
void ReadRequests(Call* call, uint64_t startIndex) {
    MftInlineReadResult* result = call->result;
    if (startIndex == 0 && !IsAscending(call->requests, call->requestCount)) {
        result->failed = 1;
        SetErrorMessage(result->errorMessage, L"The requests are not in ascending record order");
        return;
    }
    uint64_t straddlingRecord = (std::numeric_limits<uint64_t>::max)();
    uint64_t salvageEnd = call->salvageEnd;
    while (call->next < call->requestCount) {
        if (IsCancelRequested(call->control)) {
            result->cancelled = 1;
            break;
        }
        MftInlineRequest& request = call->requests[call->next];
        ResetAnswer(&request);
        if (request.recordNumber >= call->reader->totalRecords) {
            request.outcome = MftInlineSuperseded;
            call->next++;
            continue;
        }
        if (request.recordNumber == straddlingRecord) {
            call->next++;  // stays Unreadable, as its first request did
            continue;
        }
        const bool salvage = call->next < salvageEnd;
        Group group = BuildGroup(call, salvage ? salvageEnd : call->requestCount);
        if (group.segment == nullptr) {
            // A record straddling two runs or outside every run cannot be read as one piece.
            straddlingRecord = request.recordNumber;
            call->next++;
            continue;
        }
        for (uint64_t index = group.first + 1; index < group.end; index++) {
            ResetAnswer(&call->requests[index]);
        }
        group.salvage = salvage;
        uint64_t validEnd = group.firstByte;  // a salvaged group has no bytes yet: every record is read on its own
        if (salvage) {
            call->reader->scratch.Reserve(static_cast<size_t>(group.lastByte - group.firstByte));
        } else {
            validEnd = ReadGroup(call, group);
            if (validEnd < group.lastByte) {
                salvageEnd = group.end;
            }
        }
        AnswerGroup(call, group, validEnd);
        break;
    }
    result->nextRequest = call->next;
    result->salvageEnd = call->next < salvageEnd ? salvageEnd : 0;
    result->bytesUsed = call->bytesUsed;
}

}  // namespace

extern "C" {
// Answers the requests of one call from its startIndex on, in ascending record order, filling each
// request's outcome and placing each returned content in the call's buffer. The buffer is at least
// MFT_INLINE_MINIMUM_BUFFER_BYTES, so every call answers at least one request unless it is cancelled or fails.
// Neighbouring wanted records are read together as one group, and a call makes at most one group read
// (plus at most kMaximumRereadsPerCall single-record rereads of records a short or failed group read did not
// deliver) before it returns, so the caller can report each completed call. result->nextRequest tells where the
// next call starts; a call that reaches requestCount is the last. When rereads remain, result->salvageEnd is the
// index below which the next call must reread single records instead of repeating the group read; the caller
// passes it as call->salvageEnd, and zero when none. A salvageEnd the previous result did not report is trusted like
// startIndex, apart from a range check: it changes how many reads a call makes, never what a record answers.
EXPORT void ReadMftInlineContent(MftInlineReader* reader, const MftInlineReadCall* request,
                                 MftInlineReadResult* result) {
    if (result == nullptr) {
        return;
    }
    *result = MftInlineReadResult{};
    if (reader == nullptr || request == nullptr || request->requests == nullptr || request->buffer == nullptr ||
        request->startIndex > request->requestCount || request->bufferLength < MFT_INLINE_MINIMUM_BUFFER_BYTES ||
        (request->salvageEnd != 0 &&
         (request->salvageEnd <= request->startIndex || request->salvageEnd > request->requestCount))) {
        result->failed = 1;
        SetErrorMessage(result->errorMessage, L"The inline content read arguments are invalid");
        return;
    }
    result->nextRequest = request->startIndex;
    NativeBoundary(
        [&] {
            ThrowInjectedException(ExceptionTestPoint::InlineRead);
            Call call;
            call.reader = reader;
            call.requests = request->requests;
            call.requestCount = request->requestCount;
            call.buffer = request->buffer;
            call.bufferLength = request->bufferLength;
            call.control = request->control;
            call.result = result;
            call.next = request->startIndex;
            call.salvageEnd = request->salvageEnd;
            ReadRequests(&call, request->startIndex);
            return 0;
        },
        [&](const wchar_t* message) {
            result->failed = 1;
            SetErrorMessage(result->errorMessage, message);
            return 0;
        });
}

// Frees a reader. Safe with null. Never closes the handle or dump input the reader borrowed.
EXPORT void CloseMftInlineReader(MftInlineReader* reader) { const std::unique_ptr<MftInlineReader> owned(reader); }
}

// Part of the mft component. Included by mft.cpp; do not compile directly.
#ifndef AISLOP_TU_FRAGMENT
    #error "mft.parse.cpp is a fragment included by mft.cpp; do not compile it directly"
#endif

#include <algorithm>
#include <cstdlib>
#include <vector>

#include "../framework.h"
#include "../ntfs.h"
#include "../mft_api.h"
#include "../internal.h"
#include "mft.internal.h"

using namespace mftlib::ntfs;
using namespace mftlib::ntfs::detail;

namespace {

// A chunk is at least one record, no more records than the MFT holds, and small enough that its
// byte count fits the DWORD a read takes.
uint32_t ClampChunkRecords(uint32_t requested, uint64_t totalRecords, uint32_t recordSize) {
    const uint64_t largest = (std::max)(uint64_t{1}, (std::min)(totalRecords, uint64_t{0xFFFFFFFF} / recordSize));
    return static_cast<uint32_t>(std::clamp<uint64_t>(requested, 1, largest));
}

struct VolumeReadContext {
    RawVolume volume{};
    std::vector<DataRun>* mftRuns = nullptr;
    uint32_t bytesPerCluster = 0;
    uint64_t logicalPosition = 0;
    uint64_t recordsRemaining = 0;
    uint32_t bufferSizeRecords = 0;
    uint32_t recordSize = 0;
    bool readFailed = false;
};

// Loads the next batch of whole records from one logical position, across as many runs as it spans.
// A failed or short read ends the input and is remembered, so the parse reports it instead of taking
// it for the end of the MFT.
uint64_t VolumeReadChunk(void* context, uint8_t* targetBuffer, double& ioMs) {
    auto* readContext = static_cast<VolumeReadContext*>(context);
    if (readContext->recordsRemaining == 0) {
        return 0;
    }
    const uint64_t recordsToLoad =
        (std::min)(readContext->recordsRemaining, static_cast<uint64_t>(readContext->bufferSizeRecords));
    const uint64_t requestedBytes = recordsToLoad * readContext->recordSize;
    auto ioStart = SteadyClock::now();
    if (!ReadRunList(readContext->volume, *readContext->mftRuns, readContext->bytesPerCluster,
                     readContext->logicalPosition, targetBuffer, requestedBytes)) {
        readContext->readFailed = true;
        return 0;
    }
    ioMs += ElapsedMs(ioStart, SteadyClock::now());
    readContext->logicalPosition += requestedBytes;
    readContext->recordsRemaining -= recordsToLoad;
    return recordsToLoad;
}

bool VolumeReadIncomplete(const void* context) { return static_cast<const VolumeReadContext*>(context)->readFailed; }

// Parses every allocated base record of a volume; request.includeFreed also emits freed base records,
// and request.sink streams the slices instead of collecting them into the result.
MftParseResult* ParseVolume(HANDLE volumeHandle, ParseRequest request, MftParseResult* result) {
    VolumeLayout layout;
    layout.control = request.control;
    if (!LoadVolumeLayout(volumeHandle, &layout, result->errorMessage)) {
        result->cancelled = layout.cancelled ? 1 : 0;
        return result;
    }

    VolumeReadContext readContext;
    readContext.volume = layout.volume;
    readContext.mftRuns = &layout.mftRuns;
    readContext.bytesPerCluster = layout.bytesPerCluster;
    readContext.recordsRemaining = layout.totalRecords;
    readContext.bufferSizeRecords =
        ClampChunkRecords(request.bufferSizeRecords, layout.totalRecords, layout.recordSize);
    readContext.recordSize = layout.recordSize;

    const ParseSource source{VolumeReadChunk,      &readContext, layout.totalRecords,         layout.recordSize,
                             VolumeReadIncomplete, false,        kIncompleteVolumeReadMessage};
    request.bufferSizeRecords = readContext.bufferSizeRecords;
    return ParseMftImpl(source, request, result);
}

}  // namespace

extern "C" {
EXPORT uint32_t GetMftNativeAbiVersion() { return MFT_NATIVE_ABI_VERSION; }

EXPORT void FreeMftResult(MftParseResult* result) {
    if (result != nullptr) {
        free(result->entries);
        free(result->entryStrings);
        free(result);
    }
}

EXPORT MftParseResult* ParseMftRecordsWithProgress(HANDLE volumeHandle, uint32_t includeFreed,
                                                   uint32_t bufferSizeRecords, const MftParseControl* control,
                                                   MftProgressCallback callback, void* callbackContext) {
    return ParseAtBoundary([&](MftParseResult* result) {
        return ParseVolume(volumeHandle,
                           ParseRequest{includeFreed != 0, bufferSizeRecords, control, callback, callbackContext},
                           result);
    });
}

// As ParseMftRecordsWithProgress, but hands each parsed slice to sink as soon as its chunk is parsed
// and returns a result with no entries.
EXPORT MftParseResult* ParseMftRecordsStreaming(HANDLE volumeHandle, uint32_t includeFreed, uint32_t bufferSizeRecords,
                                                const MftParseControl* control, MftProgressCallback callback,
                                                void* callbackContext, const MftParseSink* sink) {
    return ParseAtBoundary([&](MftParseResult* result) {
        if (sink == nullptr || sink->slice == nullptr || sink->extensions == nullptr || sink->links == nullptr) {
            SetErrorMessage(result->errorMessage, L"Parse sink is invalid");
            return result;
        }
        return ParseVolume(volumeHandle,
                           ParseRequest{includeFreed != 0, bufferSizeRecords, control, callback, callbackContext, sink},
                           result);
    });
}
}

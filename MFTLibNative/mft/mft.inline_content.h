#pragma once

// ReSharper disable once CppUnusedIncludeDirective
// aislop-ignore-next-line CppUnusedIncludeDirective -- size_t below needs this on GCC/Clang
#include <cstddef>
#include <cstdint>
#include <vector>

#include "../framework.h"
#include "../core/platform.h"
#include "mft.internal.h"

namespace mftlib::inline_content {
// What asking the mounted file system for the links of one file found.
enum class LinkQueryOutcome : uint8_t {
    Listed,  // every link the file has
    Gone,    // the record is free or belongs to another file by now
    Failed   // the call failed, or its answer is malformed
};

// A stretch of the $MFT's data: byteCount bytes of MFT address space starting at mftOffset, stored
// at sourceOffset in whatever the reader reads (a volume, an image or a dump file).
struct Segment {
    uint64_t mftOffset;
    uint64_t byteCount;
    uint64_t sourceOffset;
};

// The largest distance between two wanted records that one raw read still spans. Records further apart
// start a new read. Measurement showed that a 1 MiB gap made a sparse request read most of the MFT.
constexpr uint64_t kCoalesceGapBytes = uint64_t{64} << 10;

// The largest single read, so a request covering the whole MFT is read in bounded pieces.
constexpr uint64_t kMaximumReadBytes = uint64_t{8} << 20;
}  // namespace mftlib::inline_content

// Declared opaque in mft_api.h. The segments are validated by the code that builds them: ascending in
// mftOffset, gap free, and every end inside a signed 64-bit offset.
struct MftInlineReader {
    // Reads up to byteCount bytes at sourceOffset into target from what the reader borrowed and returns how many
    // valid bytes arrived: byteCount for a complete read, fewer for a short one, zero for a failed one.
    using ReadBytesFunction = size_t (*)(const MftInlineReader& reader, uint64_t sourceOffset, uint8_t* target,
                                         size_t byteCount);

    // Asks for every link of the file at one file reference that is not its DOS-only name. The names point into the
    // reader's linkOutput, until the next query.
    using QueryLinksFunction = mftlib::inline_content::LinkQueryOutcome (*)(
        MftInlineReader& reader, uint64_t fileReference, std::vector<mftlib::ntfs::detail::LinkName>* links);

    std::vector<mftlib::inline_content::Segment> segments;
    uint64_t totalRecords = 0;
    uint32_t recordSize = 0;
    ReadBytesFunction read = nullptr;
    // Null where no mounted file system can say what links a file has.
    QueryLinksFunction queryLinks = nullptr;
    // The largest distance between two wanted records one read spans. Zero where each record costs its own call.
    uint64_t coalesceGapBytes = mftlib::inline_content::kCoalesceGapBytes;
    // Whether read delivers records with their update sequence array already applied. Applying it again would reject a
    // good record, or overwrite its sector ends when they happen to match.
    bool fixupsApplied = false;
    // What read reads: the handle of a volume or image, or the open file of a dump. A reader sets the one
    // its read function uses and borrows it, so it must outlive the reader.
    mftlib::ntfs::detail::RawVolume volume{};
    const mftlib::platform::File* dumpFile = nullptr;
    // The bytes of the group being evaluated, page-aligned so a volume group read lands in them directly. Kept
    // between calls so a long request reuses one allocation.
    mftlib::platform::AlignedBuffer scratch;
    // What one FSCTL_GET_NTFS_FILE_RECORD call answers, before its record is copied out.
    mftlib::platform::AlignedBuffer controlOutput;
    // What one FSCTL_QUERY_FILE_LAYOUT call answers.
    mftlib::platform::AlignedBuffer linkOutput;
    // One extension record a file name request reads while the group's bytes stay in scratch.
    mftlib::platform::AlignedBuffer extensionScratch;
};

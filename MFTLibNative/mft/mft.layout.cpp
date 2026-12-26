// Part of the mft component. Included by mft.cpp; do not compile directly.
#ifndef AISLOP_TU_FRAGMENT
    #error "mft.layout.cpp is a fragment included by mft.cpp; do not compile it directly"
#endif

#include <algorithm>
#include <cstring>
#include <limits>
#include <optional>
#include <tuple>
#include <vector>

#include "../framework.h"
#include "../ntfs.h"
#include "../mft_api.h"
#include "../internal.h"
#include "../core/platform.h"
#include "mft.internal.h"

#ifndef _WIN32
    #include <unistd.h>
#endif

using namespace mftlib::ntfs;
using namespace mftlib::ntfs::detail;

namespace {

#ifndef _WIN32
const HANDLE INVALID_HANDLE_VALUE = reinterpret_cast<HANDLE>(static_cast<intptr_t>(-1));
#endif

// The cluster size a boot sector declares: sectorsPerCluster counts up to 128 sectors, and from 0xF4 up it is the
// negative base-2 logarithm of a larger count, which reaches 2 MiB clusters on 512-byte sectors. Nothing when the byte
// or the resulting size is not one NTFS defines.
std::optional<uint32_t> BootSectorBytesPerCluster(const NTFS_BPB& bpb) {
    constexpr uint32_t kLargestPlainCount = 0x80;
    constexpr uint32_t kSmallestEncodedCount = 0xF4;
    constexpr uint32_t kEncodedBias = 0x100;
    uint32_t sectors = bpb.sectorsPerCluster;
    if (sectors > kLargestPlainCount) {
        if (sectors < kSmallestEncodedCount) {
            return std::nullopt;
        }
        sectors = uint32_t{1} << (kEncodedBias - sectors);
    }
    const uint32_t bytesPerCluster = sectors * bpb.bytesPerSector;
    return IsPowerOfTwo(bytesPerCluster) ? std::optional<uint32_t>(bytesPerCluster) : std::nullopt;
}

// The record size a boot sector declares: a positive clustersPerFileRecord counts clusters, a
// negative one is the base-2 logarithm of the size in bytes.
std::optional<uint32_t> BootSectorRecordSize(const NTFS_BPB& bpb) {
    const auto encoded = static_cast<int8_t>(bpb.clustersPerFileRecord & 0xFFU);
    constexpr int kLargestShift = 31;
    uint64_t recordSize = 0;
    if (encoded < 0 && -encoded <= kLargestShift) {
        recordSize = uint64_t{1} << -encoded;
    } else if (encoded > 0) {
        recordSize = static_cast<uint64_t>(encoded) * BootSectorBytesPerCluster(bpb).value_or(0);
    }
    if (recordSize > UINT32_MAX || !IsSupportedRecordSize(static_cast<uint32_t>(recordSize))) {
        return std::nullopt;
    }
    return static_cast<uint32_t>(recordSize);
}

#ifndef _WIN32
std::optional<uint32_t> ReadBootSectorRecordSize(HANDLE volumeHandle) {
    NTFS_BPB bpb{};
    const auto fileDescriptor = static_cast<int>(reinterpret_cast<intptr_t>(volumeHandle));
    const ssize_t bytesRead =
        RetryInterruptedSystemCall([&]() { return ::pread(fileDescriptor, &bpb, sizeof(bpb), 0); });
    if (bytesRead != static_cast<ssize_t>(sizeof(bpb))) {
        return std::nullopt;
    }
    return BootSectorRecordSize(bpb);
}
#endif

#ifdef _WIN32
std::optional<NTFS_VOLUME_DATA_BUFFER> QueryNtfsVolumeData(HANDLE volumeHandle) {
    NTFS_VOLUME_DATA_BUFFER data{};
    DWORD returned = 0;
    if (DeviceIoControl(volumeHandle, FSCTL_GET_NTFS_VOLUME_DATA, nullptr, 0, &data, sizeof(data), &returned,
                        nullptr) == 0) {
        return std::nullopt;
    }
    return data;
}

// Whether the handle is a volume rather than a file on one. Only a volume says which disks hold it; a volume on several
// disks does not fit the one-extent buffer.
bool IsVolumeDevice(HANDLE handle) {
    VOLUME_DISK_EXTENTS extents{};
    DWORD returned = 0;
    return DeviceIoControl(handle, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, nullptr, 0, &extents, sizeof(extents),
                           &returned, nullptr) != 0 ||
           GetLastError() == ERROR_MORE_DATA;
}
#endif

// The $MFT valid data length a mounted file system reports for the volume being read, zero when none does. An image
// file's handle answers for the volume holding the file, which can even carry the image's serial number, so only a
// volume's own handle is asked.
uint64_t QueryMountedValidDataLength([[maybe_unused]] HANDLE volumeHandle) {
    uint64_t injected = 0;
    if (TryInjectMountedValidDataLength(&injected)) {
        return injected;
    }
#ifdef _WIN32
    const auto data = IsVolumeDevice(volumeHandle) ? QueryNtfsVolumeData(volumeHandle) : std::nullopt;
    if (data.has_value()) {
        return static_cast<uint64_t>((std::max)(data->MftValidDataLength.QuadPart, LONGLONG{0}));
    }
#endif
    return 0;
}

// The record size override wins. A test's in-memory volume (SetVolumeMemorySource) has no file
// system to ask, so its boot sector says. Otherwise Windows asks the file system and, off Windows,
// where the handle is a file descriptor on an NTFS image or device, the boot sector says.
std::optional<uint32_t> QueryVolumeRecordSize(HANDLE volumeHandle) {
    uint32_t overrideSize = VolumeRecordSizeOverride();
    if (overrideSize != 0) {
        return IsSupportedRecordSize(overrideSize) ? std::optional<uint32_t>(overrideSize) : std::nullopt;
    }
    NTFS_BPB memoryBootSector{};
    uint32_t served = 0;
    if (TryReadVolumeMemory(volumeHandle, &memoryBootSector, 0, sizeof(memoryBootSector), &served)) {
        return served == sizeof(memoryBootSector) ? BootSectorRecordSize(memoryBootSector) : std::nullopt;
    }
#ifdef _WIN32
    const auto data = QueryNtfsVolumeData(volumeHandle);
    return data.has_value() && IsSupportedRecordSize(data->BytesPerFileRecordSegment)
               ? std::optional<uint32_t>(data->BytesPerFileRecordSegment)
               : std::nullopt;
#else
    return ReadBootSectorRecordSize(volumeHandle);
#endif
}

constexpr wchar_t kMalformedRecordZeroMessage[] = L"MFT record 0 has a malformed attribute";
constexpr wchar_t kNotTheMftStartMessage[] = L"The first data attribute of MFT record 0 is not the start of the MFT";
constexpr wchar_t kMftGrewMessage[] = L"The MFT extents on disk do not yet cover its valid data. Retry the scan";
constexpr wchar_t kRunsOutsideVolumeMessage[] = L"The MFT data runs lie outside the volume";
constexpr wchar_t kMalformedExtensionMessage[] = L"MFT extension record has a malformed attribute";
constexpr wchar_t kForeignExtensionMessage[] = L"MFT extension record is not in use as an extension of MFT record 0";
constexpr wchar_t kExtensionSequenceMessage[] =
    L"MFT extension record does not have the sequence number the attribute list names";
constexpr wchar_t kMissingExtentMessage[] =
    L"MFT extension record does not hold the data extent the attribute list names";
constexpr wchar_t kExtentsNotContiguousMessage[] = L"The MFT data extents are not contiguous";
constexpr wchar_t kExtensionPastValidDataMessage[] = L"MFT extension record lies past the MFT valid data";
constexpr wchar_t kMalformedAttributeListMessage[] = L"MFT record 0 has a malformed attribute list";
constexpr wchar_t kOversizedAttributeListMessage[] = L"The MFT attribute list is larger than NTFS allows";

// NTFS holds an attribute list to 256 KiB.
// https://learn.microsoft.com/en-us/troubleshoot/windows-server/backup-and-storage/ntfs-attribute-list-limitations
constexpr LONGLONG kMaximumAttributeListBytes = LONGLONG{256} * 1024;

// Where a volume's MFT is and how its records are laid out, found from the boot sector, record 0 and
// record 0's attribute list. The runs are validated, hold runBytes, a size TryMeasureRuns accepted, and so hold
// totalRecords whole records: those within the $MFT's valid data length. What the runs hold past them is not part of
// this $MFT.
struct VolumeLayout {
    RawVolume volume{};
    uint32_t recordSize = 0;
    uint32_t bytesPerCluster = 0;
    std::vector<DataRun> mftRuns;
    uint64_t runBytes = 0;
    uint64_t totalRecords = 0;
    // The caller's cancellation flag, null when it gave none, and whether finding the layout stopped for it.
    const MftParseControl* control = nullptr;
    bool cancelled = false;
};

// An extent of the $MFT's unnamed $DATA that its attribute list places in an extension record.
struct ListedExtent {
    uint64_t lowestVcn = 0;
    uint64_t recordNumber = 0;
    uint16_t sequenceNumber = 0;
};

// Collect only the unnamed $DATA extents outside record 0, each once, ordered by lowest VCN. Other
// attributes cannot contribute to the $MFT run list.
// False when an entry is shorter than the entry header or runs past the end of the list, or when
// the remainder after the last entry (a zero RecordLength or a tail too short for a header) holds
// any nonzero byte: only zero padding may end the list.
bool CollectListedExtents(const uint8_t* attributeListData, uint64_t attributeListSize,
                          std::vector<ListedExtent>& extents) {
    constexpr size_t kEntryHeaderSize = offsetof(ATTRIBUTE_LIST_ENTRY, AttributeName);
    uint64_t offset = 0;
    while (offset + kEntryHeaderSize <= attributeListSize) {
        const auto* entry = reinterpret_cast<const ATTRIBUTE_LIST_ENTRY*>(attributeListData + offset);
        if (entry->RecordLength == 0) {
            break;
        }
        if (entry->RecordLength < kEntryHeaderSize || entry->RecordLength > attributeListSize - offset) {
            return false;
        }
        const uint64_t recordNumber = SegmentNumber(entry->SegmentReference);
        if (entry->AttributeTypeCode == Data && entry->AttributeNameLength == 0 && recordNumber != 0) {
            extents.push_back({static_cast<uint64_t>(entry->LowestVcn.QuadPart), recordNumber,
                               entry->SegmentReference.SequenceNumber});
        }
        offset += entry->RecordLength;
    }
    if (!std::all_of(attributeListData + offset, attributeListData + attributeListSize,
                     [](uint8_t value) { return value == 0; })) {
        return false;
    }
    const auto key = [](const ListedExtent& extent) {
        return std::make_tuple(extent.lowestVcn, extent.recordNumber, extent.sequenceNumber);
    };
    std::sort(extents.begin(), extents.end(),
              [&key](const auto& left, const auto& right) { return key(left) < key(right); });
    extents.erase(std::unique(extents.begin(), extents.end(),
                              [&key](const auto& left, const auto& right) { return key(left) == key(right); }),
                  extents.end());
    return true;
}

// Finds the unnamed nonresident $DATA starting at lowestVcn in an extension record, whose whole attribute chain must
// be well formed. Null on success, otherwise the failure message.
const wchar_t* FindDataExtent(uint8_t* extensionRecord, uint32_t recordSize, uint64_t lowestVcn,
                              const ATTRIBUTE_RECORD_HEADER** extent) {
    *extent = nullptr;
    size_t offset = reinterpret_cast<const FILE_RECORD_SEGMENT_HEADER*>(extensionRecord)->FirstAttributeOffset;
    PATTRIBUTE_RECORD_HEADER attribute = nullptr;
    AttributeStep step = NextAttribute(extensionRecord, recordSize, &offset, &attribute);
    while (step == AttributeStep::Attribute) {
        if (attribute->TypeCode == Data && attribute->NameLength == 0 && attribute->FormCode == 1) {
            if (attribute->RecordLength < kNonresidentAttributeHeaderSize) {
                return kMalformedExtensionMessage;
            }
            if (*extent == nullptr &&
                static_cast<uint64_t>(attribute->Form.Nonresident.LowestVcn.QuadPart) == lowestVcn) {
                *extent = attribute;
            }
        }
        step = NextAttribute(extensionRecord, recordSize, &offset, &attribute);
    }
    if (step != AttributeStep::End) {
        return kMalformedExtensionMessage;
    }
    return *extent == nullptr ? kMissingExtentMessage : nullptr;
}

// Append the runs of one listed extent to layout->mftRuns from the record its entry names, once that record proves to
// be this $MFT's extension and to hold the extent. Null on success, otherwise a failure message with the runs
// unchanged. A foreign record, a malformed attribute chain or invalid runs must never drive a later lookup.
// totalBytes is the cumulative size of the runs, which are already validated; only the new runs are
// measured and added to it, so the merge stays linear in the total number of runs.
const wchar_t* AppendListedExtent(uint8_t* extensionRecord, const ListedExtent& listed, uint16_t mftSequence,
                                  VolumeLayout* layout, uint64_t& totalBytes) {
    const auto* header = reinterpret_cast<const FILE_RECORD_SEGMENT_HEADER*>(extensionRecord);
    if (!IsExtensionOf(*header, 0, mftSequence)) {
        return kForeignExtensionMessage;
    }
    if (header->SequenceNumber != listed.sequenceNumber) {
        return kExtensionSequenceMessage;
    }
    const ATTRIBUTE_RECORD_HEADER* extent = nullptr;
    const auto* failure = FindDataExtent(extensionRecord, layout->recordSize, listed.lowestVcn, &extent);
    if (failure != nullptr) {
        return failure;
    }
    const auto runs = ParseDataRuns(extent);
    if (runs.empty()) {
        return kMalformedExtensionMessage;
    }
    uint64_t additionalBytes = 0;
    if (!TryMeasureRuns(runs, layout->bytesPerCluster, &additionalBytes) ||
        additionalBytes > (std::numeric_limits<uint64_t>::max)() - totalBytes) {
        return kRunsOutsideVolumeMessage;
    }
    layout->mftRuns.insert(layout->mftRuns.end(), runs.begin(), runs.end());
    totalBytes += additionalBytes;
    return nullptr;
}

// Follow only unnamed $DATA references in ascending lowest VCN, requiring each to continue the runs
// merged so far and name one of the $MFT's records, readable and valid through those runs; other
// references are not read. Append their validated runs to layout->mftRuns, completing the $MFT's run
// list. mftSequence is record 0's sequence number. Null on success, otherwise the failure message.
// The runs arrive validated with cumulative size totalBytes, which grows with each accepted extent.
const wchar_t* MergeExtensionDataRuns(PATTRIBUTE_RECORD_HEADER attributeListAttribute, uint16_t mftSequence,
                                      VolumeLayout* layout, uint64_t& totalBytes) {
    mftlib::platform::AlignedBuffer attributeList;
    uint64_t attributeListSize = 0;
    bool haveAttributeList = false;
    if (attributeListAttribute->FormCode == 1) {
        if (attributeListAttribute->RecordLength >= kNonresidentAttributeHeaderSize &&
            attributeListAttribute->Form.Nonresident.FileSize > kMaximumAttributeListBytes) {
            return kOversizedAttributeListMessage;
        }
        haveAttributeList = ReadNonResidentData(layout->volume, attributeListAttribute, layout->bytesPerCluster,
                                                &attributeList, &attributeListSize);
    } else {
        if (attributeListAttribute->Form.Resident.ValueOffset < kResidentAttributeHeaderSize ||
            static_cast<size_t>(attributeListAttribute->Form.Resident.ValueOffset) +
                    attributeListAttribute->Form.Resident.ValueLength >
                attributeListAttribute->RecordLength) {
            return kMalformedAttributeListMessage;
        }
        attributeListSize = attributeListAttribute->Form.Resident.ValueLength;
        if (attributeListSize == 0) {
            return nullptr;
        }
        haveAttributeList = attributeList.TryReserve(static_cast<size_t>(attributeListSize));
        if (haveAttributeList) {
            memcpy(
                attributeList.data(),
                reinterpret_cast<uint8_t*>(attributeListAttribute) + attributeListAttribute->Form.Resident.ValueOffset,
                static_cast<size_t>(attributeListSize));
        }
    }
    if (!haveAttributeList) {
        return kIncompleteVolumeReadMessage;
    }

    std::vector<ListedExtent> extents;
    if (!CollectListedExtents(attributeList.data(), attributeListSize, extents)) {
        return kMalformedAttributeListMessage;
    }
    mftlib::platform::AlignedBuffer extensionRecord;
    extensionRecord.Reserve(layout->recordSize);
    const wchar_t* failure = nullptr;
    for (const auto& extent : extents) {
        layout->cancelled = IsCancelRequested(layout->control);
        if (layout->cancelled) {
            return kParseCancelledMessage;
        }
        if (extent.lowestVcn != totalBytes / layout->bytesPerCluster) {
            return kExtentsNotContiguousMessage;
        }
        if (extent.recordNumber >= layout->totalRecords) {
            return kExtensionPastValidDataMessage;
        }
        failure = ReadMFTRecord(layout->volume, layout->mftRuns, layout->bytesPerCluster, layout->recordSize,
                                extensionRecord.data(), extent.recordNumber);
        if (failure == nullptr) {
            failure = AppendListedExtent(extensionRecord.data(), extent, mftSequence, layout, totalBytes);
        }
        if (failure != nullptr) {
            break;
        }
    }
    return failure;
}

// Reads the boot sector into *bootSector through an aligned buffer. False, with errorMessage saying why, when the read
// fails or comes up short.
// NOLINTNEXTLINE(modernize-avoid-c-arrays): the fixed C-ABI message buffer of a result struct
bool ReadBootSector(const RawVolume& volume, NTFS_BPB* bootSector,
                    MftMessageChar (&errorMessage)[MFT_ERROR_MESSAGE_UNITS]) {
    mftlib::platform::AlignedBuffer sector;
    sector.Reserve(sizeof(NTFS_BPB));
    DWORD bytesRead = 0;
    if ((Read(volume, sector.data(), VolumeOffset{0}, sizeof(NTFS_BPB), &bytesRead) == 0) ||
        bytesRead != sizeof(NTFS_BPB)) {
        SetErrorMessage(errorMessage, L"Failed to read boot sector. Error: %lu",
                        static_cast<unsigned long>(mftlib::platform::last_error()));
        return false;
    }
    memcpy(bootSector, sector.data(), sizeof(NTFS_BPB));
    return true;
}

// Reads record 0 and validates its $DATA runs, any extension records they lead to, and that the complete runs hold the
// $MFT's valid data on disk. The larger of that length and mountedValidDataLength, which QueryMountedValidDataLength
// answered, bounds its records; the caller checks that the runs hold the mounted one.
// NOLINTNEXTLINE(modernize-avoid-c-arrays): the fixed C-ABI message buffer of a result struct
bool LoadMftDataRuns(uint64_t mftStartOffset, uint64_t mountedValidDataLength, VolumeLayout* layout,
                     MftMessageChar (&errorMessage)[MFT_ERROR_MESSAGE_UNITS]) {
    const uint32_t recordSize = layout->recordSize;
    mftlib::platform::AlignedBuffer record0;
    record0.Reserve(recordSize);
    DWORD bytesRead = 0;
    if ((Read(layout->volume, record0.data(), VolumeOffset{mftStartOffset}, recordSize, &bytesRead) == 0) ||
        bytesRead != recordSize) {
        SetErrorMessage(errorMessage, L"Failed to read MFT record 0");
        return false;
    }

    const auto* fileRecord0 = reinterpret_cast<const FILE_RECORD_SEGMENT_HEADER*>(record0.data());
    if (fileRecord0->MultiSectorHeader.Magic != kFileRecordMagic) {
        SetErrorMessage(errorMessage, L"Invalid MFT record 0 magic");
        return false;
    }

    if (!ApplyFixup(record0.data(), recordSize)) {
        SetErrorMessage(errorMessage, L"MFT record 0 has an invalid fixup");
        return false;
    }

    const auto dataSearch = FindAttribute(record0.data(), recordSize, Data);
    if (dataSearch.malformed) {
        SetErrorMessage(errorMessage, kMalformedRecordZeroMessage);
        return false;
    }
    if (dataSearch.attribute == nullptr) {
        SetErrorMessage(errorMessage, L"No Data attribute in MFT record 0");
        return false;
    }
    if (dataSearch.attribute->NameLength != 0 ||
        (dataSearch.attribute->FormCode == 1 && dataSearch.attribute->Form.Nonresident.LowestVcn.QuadPart != 0)) {
        SetErrorMessage(errorMessage, kNotTheMftStartMessage);
        return false;
    }
    layout->mftRuns = ParseDataRuns(dataSearch.attribute);
    if (layout->mftRuns.empty()) {
        SetErrorMessage(errorMessage, L"MFT record 0 has no data runs");
        return false;
    }
    uint64_t totalMftBytes = 0;
    if (!TryMeasureRuns(layout->mftRuns, layout->bytesPerCluster, &totalMftBytes)) {
        SetErrorMessage(errorMessage, kRunsOutsideVolumeMessage);
        return false;
    }
    // A negative length holds no records, which fails below.
    const auto validDataLength =
        static_cast<uint64_t>((std::max)(dataSearch.attribute->Form.Nonresident.ValidDataLength, LONGLONG{0}));
    // NTFS caches metadata and writes it back later, so on a mounted volume record 0 on disk can name a shorter length
    // than the file system holds while records past it are already on disk. The larger length bounds the scan there,
    // so such a record is not left out.
    // Caching: https://learn.microsoft.com/en-us/windows/win32/fileio/file-caching
    // Length: https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-ntfs_volume_data_buffer
    layout->totalRecords = (std::max)(validDataLength, mountedValidDataLength) / recordSize;

    const auto attributeListSearch = FindAttribute(record0.data(), recordSize, AttributeList);
    if (attributeListSearch.malformed) {
        SetErrorMessage(errorMessage, kMalformedRecordZeroMessage);
        return false;
    }
    if (attributeListSearch.attribute != nullptr) {
        const auto* failure =
            MergeExtensionDataRuns(attributeListSearch.attribute, fileRecord0->SequenceNumber, layout, totalMftBytes);
        if (failure != nullptr) {
            SetErrorMessage(errorMessage, failure);
            return false;
        }
    }
    if (validDataLength < recordSize || validDataLength > totalMftBytes) {
        SetErrorMessage(errorMessage, L"The MFT valid data length does not fit its data runs");
        return false;
    }
    layout->runBytes = totalMftBytes;
    return true;
}

// Loads the runs until they hold the valid data length the mounted file system reports. Record 0 on disk can also name
// fewer extents than the file system holds; stopping at them would leave out every record in the others without a word.
// Each attempt asks for the length before it reads record 0, so growth between the two never counts as a shortfall.
// NOLINTNEXTLINE(modernize-avoid-c-arrays): the fixed C-ABI message buffer of a result struct
bool LoadCurrentMftDataRuns(HANDLE volumeHandle, uint64_t mftStartOffset, VolumeLayout* layout,
                            MftMessageChar (&errorMessage)[MFT_ERROR_MESSAGE_UNITS]) {
    constexpr int kMaximumLayoutReads = 3;
    for (int attempt = 0; attempt < kMaximumLayoutReads; attempt++) {
        const uint64_t mountedValidDataLength = QueryMountedValidDataLength(volumeHandle);
        if (!LoadMftDataRuns(mftStartOffset, mountedValidDataLength, layout, errorMessage)) {
            return false;
        }
        if (mountedValidDataLength <= layout->runBytes) {
            return true;
        }
    }
    SetErrorMessage(errorMessage, kMftGrewMessage);
    return false;
}

// Reads the volume's MFT layout. False, with errorMessage saying why, when the handle is not an NTFS
// volume or image, or its MFT cannot be located and validated.
// NOLINTNEXTLINE(modernize-avoid-c-arrays): the fixed C-ABI message buffer of a result struct
bool LoadVolumeLayout(HANDLE volumeHandle, VolumeLayout* layout,
                      MftMessageChar (&errorMessage)[MFT_ERROR_MESSAGE_UNITS]) {
    if (volumeHandle == INVALID_HANDLE_VALUE) {
        SetErrorMessage(errorMessage, L"Volume handle is invalid");
        return false;
    }

    layout->volume = OpenRawVolume(volumeHandle);
    const auto queriedRecordSize = QueryVolumeRecordSize(volumeHandle);
    if (!queriedRecordSize.has_value()) {
        SetErrorMessage(errorMessage, L"Failed to query volume record size or unsupported record size");
        return false;
    }
    layout->recordSize = *queriedRecordSize;

    NTFS_BPB bpb;
    if (!ReadBootSector(layout->volume, &bpb, errorMessage)) {
        return false;
    }
    if (bpb.name[0] != 'N' || bpb.name[1] != 'T' || bpb.name[2] != 'F' || bpb.name[3] != 'S') {
        SetErrorMessage(errorMessage, L"Volume is not NTFS");
        return false;
    }

    // The boot sector rather than FSCTL_GET_NTFS_VOLUME_DATA: an image file's handle answers that call for the volume
    // holding the file.
    const auto bytesPerCluster = BootSectorBytesPerCluster(bpb);
    if (!bytesPerCluster.has_value()) {
        SetErrorMessage(errorMessage, L"The boot sector declares an unsupported cluster size");
        return false;
    }
    layout->bytesPerCluster = *bytesPerCluster;
    uint64_t mftStartOffset = 0;
    if (!TryClusterByteOffset(bpb.mftStart, layout->bytesPerCluster, &mftStartOffset)) {
        SetErrorMessage(errorMessage, L"The MFT start is outside the volume");
        return false;
    }
    return LoadCurrentMftDataRuns(volumeHandle, mftStartOffset, layout, errorMessage);
}

}  // namespace

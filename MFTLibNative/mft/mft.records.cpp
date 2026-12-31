// Part of the mft component. Included by mft.cpp; do not compile directly.
#ifndef AISLOP_TU_FRAGMENT
    #error "mft.records.cpp is a fragment included by mft.cpp; do not compile it directly"
#endif

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <utility>
#include <vector>

#include "../framework.h"
#include "../ntfs.h"
#include "../mft_api.h"
#include "../internal.h"
#include "mft.internal.h"

using namespace mftlib::ntfs::detail;

namespace {

struct StandardInformationValues {
    uint32_t fileAttributes = 0;
    int64_t modifiedTime = 0;
    bool present = false;
};

struct RecordAttributes {
    PFILE_NAME nameAttribute = nullptr;
    StandardInformationValues standardInformation{};
    int64_t dataSize = 0;
    bool dataPresent = false;
    bool attributeListPresent = false;
    // Non-DOS $FILE_NAME attributes; counted by every-name scans only.
    uint32_t nameCount = 0;
};

bool TryExtractStandardInformation(const ATTRIBUTE_RECORD_HEADER* attribute, StandardInformationValues* values) {
    if (attribute->Form.Resident.ValueOffset < kResidentAttributeHeaderSize ||
        static_cast<size_t>(attribute->Form.Resident.ValueOffset) + kMinimumStandardInformationSize >
            attribute->RecordLength) {
        return false;
    }
    const auto* value = reinterpret_cast<const uint8_t*>(attribute) + attribute->Form.Resident.ValueOffset;
    // $STANDARD_INFORMATION body: 0x00 creation, 0x08 last altered, 0x10 MFT changed,
    // 0x18 last read, 0x20 DOS file permissions. The 36-byte guard above covers all of
    // these, so neither read needs a further bounds check.
    memcpy(&values->modifiedTime, value + 8, sizeof(int64_t));
    memcpy(&values->fileAttributes, value + 32, sizeof(uint32_t));
    values->present = true;
    return true;
}

bool TryExtractFileName(const ATTRIBUTE_RECORD_HEADER* attribute, PFILE_NAME* outNameAttribute) {
    constexpr size_t kMinimumFileNameHeaderSize = 66;
    if (attribute->Form.Resident.ValueOffset < kResidentAttributeHeaderSize ||
        static_cast<size_t>(attribute->Form.Resident.ValueOffset) + kMinimumFileNameHeaderSize >
            attribute->RecordLength) {
        return false;
    }
    auto* nameAttribute = reinterpret_cast<PFILE_NAME>(
        const_cast<uint8_t*>(reinterpret_cast<const uint8_t*>(attribute)) + attribute->Form.Resident.ValueOffset);
    size_t requiredNameSize =
        kMinimumFileNameHeaderSize + (static_cast<size_t>(nameAttribute->FileNameLength) * sizeof(WCHAR));
    if (static_cast<size_t>(attribute->Form.Resident.ValueOffset) + requiredNameSize > attribute->RecordLength) {
        return false;
    }
    *outNameAttribute = nameAttribute;
    return true;
}

enum class DataSizeExtractionResult {
    NotPresent,
    Present,
    Malformed,
};

// Whether a resident attribute's value lies past its header and inside the attribute.
bool ResidentValueFits(const ATTRIBUTE_RECORD_HEADER* attribute) {
    const uint32_t valueOffset = attribute->Form.Resident.ValueOffset;
    return valueOffset >= kResidentAttributeHeaderSize && valueOffset <= attribute->RecordLength &&
           attribute->Form.Resident.ValueLength <= attribute->RecordLength - valueOffset;
}

// Reports the unnamed $DATA size for one attribute. Named streams and non-resident
// records whose lowest virtual cluster number is nonzero do not carry the base size.
DataSizeExtractionResult TryExtractDataSize(const ATTRIBUTE_RECORD_HEADER* attribute, size_t remainingRecordBytes,
                                            int64_t* size) {
    if (attribute->NameLength != 0) {
        return DataSizeExtractionResult::NotPresent;
    }
    if (attribute->FormCode == 0) {
        if (!ResidentValueFits(attribute)) {
            return DataSizeExtractionResult::Malformed;
        }
        *size = static_cast<int64_t>(attribute->Form.Resident.ValueLength);
        return DataSizeExtractionResult::Present;
    }
    constexpr size_t kNonresidentHeaderSize = offsetof(ATTRIBUTE_RECORD_HEADER, Form.Nonresident.ValidDataLength) +
                                              sizeof(attribute->Form.Nonresident.ValidDataLength);
    if (attribute->RecordLength < kNonresidentHeaderSize || attribute->RecordLength > remainingRecordBytes) {
        return DataSizeExtractionResult::Malformed;
    }
    if (attribute->Form.Nonresident.LowestVcn.QuadPart != 0 || attribute->Form.Nonresident.FileSize < 0) {
        return DataSizeExtractionResult::NotPresent;
    }
    *size = attribute->Form.Nonresident.FileSize;
    return DataSizeExtractionResult::Present;
}

// CountNames is a template argument so a one-name scan carries no trace of the count.
template <bool CountNames>
bool ScanRecordAttributes(PFILE_RECORD_SEGMENT_HEADER record, uint32_t recordSize, RecordAttributes* recordAttributes) {
    *recordAttributes = {};
    auto* recordPointer = reinterpret_cast<uint8_t*>(record);
    size_t nextOffset = record->FirstAttributeOffset;
    PATTRIBUTE_RECORD_HEADER attribute = nullptr;
    AttributeStep step;
    while ((step = NextAttribute(recordPointer, recordSize, &nextOffset, &attribute)) == AttributeStep::Attribute) {
        const auto offset = static_cast<size_t>(reinterpret_cast<uint8_t*>(attribute) - recordPointer);
        if (attribute->TypeCode == StandardInformation && attribute->FormCode == 0) {
            if (!TryExtractStandardInformation(attribute, &recordAttributes->standardInformation)) {
                return false;
            }
        } else if (attribute->TypeCode == FileName && attribute->FormCode == 0) {
            PFILE_NAME nameAttribute = nullptr;
            if (!TryExtractFileName(attribute, &nameAttribute)) {
                return false;
            }
            if constexpr (CountNames) {
                recordAttributes->nameCount += nameAttribute->Flags != kDosOnlyNamespace ? 1 : 0;
            }
            if (nameAttribute->Flags != kDosOnlyNamespace &&
                (recordAttributes->nameAttribute == nullptr ||
                 (!IsBaseRecord(*record) &&
                  PrecedesLink(LinkOf(*nameAttribute), LinkOf(*recordAttributes->nameAttribute))))) {
                recordAttributes->nameAttribute = nameAttribute;
            }
        } else if (attribute->TypeCode == Data && !recordAttributes->dataPresent) {
            const auto dataSizeResult = TryExtractDataSize(attribute, recordSize - offset, &recordAttributes->dataSize);
            if (dataSizeResult == DataSizeExtractionResult::Malformed) {
                return false;
            }
            recordAttributes->dataPresent = dataSizeResult == DataSizeExtractionResult::Present;
        } else if (attribute->TypeCode == AttributeList) {
            recordAttributes->attributeListPresent = true;
        }
    }
    return step == AttributeStep::End;
}

// Fill what a base record's header and own attributes decide; the name and parent come from a $FILE_NAME.
void FillBaseEntry(const FILE_RECORD_SEGMENT_HEADER* recordHeader, uint64_t recordIndex,
                   const RecordAttributes& attributes, ParsedEntry* outEntry) {
    outEntry->flags = recordHeader->Flags;
    if ((recordHeader->Flags & kRecordDirectory) != 0) {
        outEntry->size = 0;
    } else if (attributes.dataPresent) {
        outEntry->size = attributes.dataSize;
    } else {
        outEntry->size = 0;
        outEntry->flags |= MFT_ENTRY_FLAG_SIZE_UNKNOWN;
    }
    outEntry->recordNumber = recordIndex;
    outEntry->sequenceNumber = recordHeader->SequenceNumber;
    outEntry->fileAttributes = attributes.standardInformation.fileAttributes;
    outEntry->modifiedTime = attributes.standardInformation.modifiedTime;
}

// Fill the name and parent, and the attributes and time of a record without $STANDARD_INFORMATION.
void ApplyFileName(const FileNameFacts& facts, bool standardInformationPresent, ParsedEntry* outEntry) {
    outEntry->parentRecordNumber = facts.parentRecordNumber;
    outEntry->parentSequenceNumber = facts.parentSequenceNumber;
    if (!standardInformationPresent) {
        outEntry->fileAttributes = facts.fileAttributes;
        outEntry->modifiedTime = facts.modifiedTime;
    }
    outEntry->name = facts.name;
    outEntry->nameLength = facts.nameLength;
}

// An allocated record the scan cannot decode costs the inventory something, so a volume scan reports it.
void NoteUndecodable(const FILE_RECORD_SEGMENT_HEADER* recordHeader, SliceResult* slice) {
    slice->undecodableRecords += (recordHeader->Flags & kRecordInUse) != 0 ? 1 : 0;
}

// Keep what an in-use extension record says about its base: an unnamed $DATA size and a non-DOS name,
// or every non-DOS name.
template <bool EveryName>
void KeepExtensionRecord(PFILE_RECORD_SEGMENT_HEADER recordHeader, const ScanContext& scan, SliceResult* slice) {
    RecordAttributes attributes{};
    if ((recordHeader->Flags & kRecordInUse) == 0) {
        return;
    }
    if (!ScanRecordAttributes<EveryName>(recordHeader, scan.recordSize, &attributes)) {
        NoteUndecodable(recordHeader, slice);
        return;
    }
    const uint64_t baseReference = SegmentNumber(recordHeader->BaseFileRecordSegment);
    const uint16_t baseSequence = recordHeader->BaseFileRecordSegment.SequenceNumber;
    if (attributes.dataPresent) {
        slice->extensionDataSizes.push_back({baseReference, baseSequence, attributes.dataSize});
    }
    if constexpr (EveryName) {
        ForEachLinkName(recordHeader, scan.recordSize, [&](const FILE_NAME* nameAttribute) {
            KeepExtensionName(*slice, {baseReference, baseSequence}, nameAttribute, false);
        });
    } else if (attributes.nameAttribute != nullptr) {
        KeepExtensionName(*slice, {baseReference, baseSequence}, attributes.nameAttribute, false);
    }
}

// Scan one eligible base record. If it has a validated non-DOS FileName, fill *outEntry and return
// true; a base whose names all live in extension records is kept in slice->namelessBases instead. A
// freed base record is eligible only when the scan includes freed rows. An every-name scan also keeps the
// further names of an in-use base record.
template <bool EveryName>
bool ScanRecordForEntry(uint8_t* recordPointer, uint64_t recordIndex, const ScanContext& scan, ParsedEntry* outEntry,
                        SliceResult* slice) {
    auto* recordHeader = reinterpret_cast<PFILE_RECORD_SEGMENT_HEADER>(recordPointer);

    if (recordHeader->MultiSectorHeader.Magic != kFileRecordMagic) {
        NoteUndecodable(recordHeader, slice);
        return false;
    }
    if ((recordHeader->Flags & kRecordInUse) == 0 && !scan.includeFreed) {
        return false;
    }

    if (!IsBaseRecord(*recordHeader)) {
        KeepExtensionRecord<EveryName>(recordHeader, scan, slice);
        return false;
    }

    RecordAttributes attributes{};
    if (!ScanRecordAttributes<EveryName>(recordHeader, scan.recordSize, &attributes)) {
        NoteUndecodable(recordHeader, slice);
        return false;
    }
    FillBaseEntry(recordHeader, recordIndex, attributes, outEntry);
    if (attributes.nameAttribute == nullptr) {
        if (attributes.attributeListPresent) {
            slice->namelessBases.push_back({*outEntry, attributes.standardInformation.present});
        }
        return false;
    }
    ApplyFileName(FactsOf(attributes.nameAttribute), attributes.standardInformation.present, outEntry);
    if constexpr (EveryName) {
        if ((attributes.nameCount > 1 || attributes.attributeListPresent) &&
            (recordHeader->Flags & kRecordInUse) != 0) {
            KeepBaseLinks(recordHeader, scan.recordSize,
                          {*outEntry, attributes.nameAttribute, attributes.attributeListPresent}, *slice);
        }
    }
    return true;
}

bool RecordNumberBefore(const MftCompactEntry& left, const MftCompactEntry& right) {
    return left.recordNumber < right.recordNumber;
}

struct CapacityMessages {
    const wchar_t* overflow;
    const wchar_t* allocationFailure;
};

template <typename Element>
bool EnsureCapacity(Element*& data, uint64_t& capacity, uint64_t used, uint64_t extra, MftMessageChar* errorMessage,
                    const CapacityMessages& messages) {
    if (used + extra <= capacity) {
        return true;
    }
    uint64_t newCapacity = capacity == 0 ? 1024 : capacity;
    while (used + extra > newCapacity) {
        if (newCapacity > UINT64_MAX / 2) {
            SetErrorMessageBuffer(errorMessage, MFT_ERROR_MESSAGE_UNITS, messages.overflow);
            return false;
        }
        newCapacity *= 2;
    }
    if (newCapacity > SIZE_MAX / sizeof(Element)) {
        SetErrorMessageBuffer(errorMessage, MFT_ERROR_MESSAGE_UNITS, messages.overflow);
        return false;
    }
    auto* grown = ShouldFailAllocation()
                      ? nullptr
                      : static_cast<Element*>(realloc(data, static_cast<size_t>(newCapacity) * sizeof(Element)));
    if (grown == nullptr) {
        SetErrorMessageBuffer(errorMessage, MFT_ERROR_MESSAGE_UNITS, messages.allocationFailure);
        return false;
    }
    data = grown;
    capacity = newCapacity;
    return true;
}

}  // namespace

namespace mftlib::ntfs::detail {
LinkName LinkOf(const FILE_NAME& name) {
    LinkName link;
    memcpy(&link.parentReference, &name.ParentDirectory, sizeof(link.parentReference));
    link.name = name.FileName;
    link.length = name.FileNameLength;
    return link;
}

bool PrecedesLink(const LinkName& left, const LinkName& right) {
    if (left.parentReference != right.parentReference) {
        return left.parentReference < right.parentReference;
    }
    const uint16_t common = left.length < right.length ? left.length : right.length;
    for (uint16_t i = 0; i < common; ++i) {
        if (left.name[i] != right.name[i]) {
            return left.name[i] < right.name[i];
        }
    }
    return left.length < right.length;
}

RecordName ScanRecordName(PFILE_RECORD_SEGMENT_HEADER record, uint32_t recordSize) {
    RecordAttributes attributes{};
    RecordName result;
    result.readable = ScanRecordAttributes<false>(record, recordSize, &attributes);
    if (result.readable) {
        result.name = attributes.nameAttribute;
        result.attributeListPresent = attributes.attributeListPresent;
    }
    return result;
}
}  // namespace mftlib::ntfs::detail

void KeepExtensionFacts(CompactOutput& output, const SliceResult& slice) {
    output.extensionDataSizes.insert(output.extensionDataSizes.end(), slice.extensionDataSizes.begin(),
                                     slice.extensionDataSizes.end());
    const uint64_t unitBase = output.extensionNameUnits.size();
    output.extensionNameUnits.insert(output.extensionNameUnits.end(), slice.extensionNameUnits.begin(),
                                     slice.extensionNameUnits.end());
    const size_t kept = output.extensionNames.size();
    output.extensionNames.insert(output.extensionNames.end(), slice.extensionNames.begin(), slice.extensionNames.end());
    for (size_t i = kept; i < output.extensionNames.size(); i++) {
        output.extensionNames[i].nameOffset += unitBase;
    }
    output.namelessBases.insert(output.namelessBases.end(), slice.namelessBases.begin(), slice.namelessBases.end());
}

SliceResult NameBasesFromExtensions(CompactOutput& output, const bool everyName) {
    SliceResult named;
    auto& names = output.extensionNames;
    auto& bases = output.namelessBases;
    const WCHAR* units = output.extensionNameUnits.data();
    if (everyName) {
        SortExtensionNamesByLink(output);
    }
    if (names.empty() || bases.empty()) {
        return named;
    }
    if (!everyName) {
        std::sort(names.begin(), names.end(), [](const ExtensionName& left, const ExtensionName& right) {
            return left.baseRecordNumber < right.baseRecordNumber;
        });
    }
    std::sort(bases.begin(), bases.end(), [](const NamelessBase& left, const NamelessBase& right) {
        return left.entry.recordNumber < right.entry.recordNumber;
    });
    for (const auto& base : bases) {
        auto candidate =
            std::lower_bound(names.begin(), names.end(), base.entry.recordNumber,
                             [](const ExtensionName& name, uint64_t number) { return name.baseRecordNumber < number; });
        ExtensionName* first = nullptr;
        for (; candidate != names.end() && candidate->baseRecordNumber == base.entry.recordNumber; ++candidate) {
            if (candidate->baseSequenceNumber == base.entry.sequenceNumber &&
                (first == nullptr || PrecedesLink(PooledLinkOf(*candidate, units), PooledLinkOf(*first, units)))) {
                first = &*candidate;
            }
        }
        if (first == nullptr) {
            continue;
        }
        first->delivered = true;
        ParsedEntry entry = base.entry;
        FileNameFacts facts = first->facts;
        facts.name = units + first->nameOffset;
        ApplyFileName(facts, base.standardInformationPresent, &entry);
        named.append(entry);
    }
    return named;
}

bool AppendNamedBases(CompactOutput& output, MftMessageChar* errorMessage) {
    const SliceResult named = NameBasesFromExtensions(output, false);
    const uint64_t scannedEntries = output.entryCount;
    if (!AppendSlice(output, named, errorMessage)) {
        return false;
    }
    std::inplace_merge(output.entries, output.entries + scannedEntries, output.entries + output.entryCount,
                       RecordNumberBefore);
    return true;
}

bool AppendSlice(CompactOutput& output, const SliceResult& slice, MftMessageChar* errorMessage) {
    KeepExtensionFacts(output, slice);
    if (slice.entries.empty()) {
        return true;
    }

    uint64_t sliceEntryCount = slice.entries.size();
    uint64_t sliceStringUnits = slice.strings.size();

    if (!EnsureCapacity(output.entries, output.entryCapacity, output.entryCount, sliceEntryCount, errorMessage,
                        {L"Entry array capacity overflow", L"Failed to grow entry array"})) {
        return false;
    }

    if (sliceStringUnits > 0 &&
        !EnsureCapacity(output.strings, output.stringCapacity, output.stringUnits, sliceStringUnits, errorMessage,
                        {L"String pool capacity overflow", L"Failed to grow string pool"})) {
        return false;
    }

    uint64_t baseOffset = output.stringUnits;
    if (sliceStringUnits > 0) {
        memcpy(output.strings + output.stringUnits, slice.strings.data(),
               static_cast<size_t>(sliceStringUnits) * sizeof(uint16_t));
        output.stringUnits += sliceStringUnits;
    }

    for (const auto& compact : slice.entries) {
        MftCompactEntry patched = compact;
        patched.stringOffset += baseOffset;
        output.entries[output.entryCount++] = patched;
    }

    return true;
}

// Slices and chunks merge in record order. Only the small extension list needs lookups;
// base records keep their existing hot path and no row is delivered before this fix-up.
void ApplyExtensionDataSizes(CompactOutput& output) {
    auto* end = output.entries + output.entryCount;
    for (const auto& extension : output.extensionDataSizes) {
        auto* entry =
            std::lower_bound(output.entries, end, extension.baseRecordNumber,
                             [](const MftCompactEntry& row, uint64_t number) { return row.recordNumber < number; });
        if (entry != end && entry->recordNumber == extension.baseRecordNumber &&
            entry->sequenceNumber == extension.baseSequenceNumber &&
            (entry->flags & (MFT_ENTRY_FLAG_SIZE_UNKNOWN | kRecordDirectory)) == MFT_ENTRY_FLAG_SIZE_UNKNOWN) {
            entry->size = extension.size;
            entry->flags &= static_cast<uint16_t>(~MFT_ENTRY_FLAG_SIZE_UNKNOWN);
        }
    }
}

namespace {

template <bool EveryName>
void ProcessRecords(uint8_t* buffer, SliceRange range, uint64_t recordBase, SliceResult* slice,
                    const ScanContext& scan) {
    for (uint64_t i = range.start; i < range.end; i++) {
        ParsedEntry entry{};
        if (ScanRecordForEntry<EveryName>(buffer + (static_cast<size_t>(scan.recordSize) * i), recordBase + i, scan,
                                          &entry, slice)) {
            slice->append(entry);
        }
    }
}

}  // namespace

void ProcessRecordSlice(uint8_t* buffer, SliceRange range, uint64_t recordBase, SliceResult* slice,
                        const ScanContext& scan) {
    // Chosen once per slice, so the record loop of a one-name scan has no every-name branch.
    if (scan.everyName) {
        ProcessRecords<true>(buffer, range, recordBase, slice, scan);
    } else {
        ProcessRecords<false>(buffer, range, recordBase, slice, scan);
    }
}

// Part of the mft component. Included by mft.cpp; do not compile directly.
#ifndef AISLOP_TU_FRAGMENT
    #error "mft.links.cpp is a fragment included by mft.cpp; do not compile it directly"
#endif

// The non-DOS names of a file beyond the one that gives it its record row.

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>

#include "../framework.h"
#include "../ntfs.h"
#include "../mft_api.h"
#include "mft.internal.h"

using namespace mftlib::ntfs::detail;

namespace {

// Links one call to the sink carries at most, so a consumer's copy of a delivery stays bounded.
constexpr size_t kLinkBatch = 16384;

FileNameFacts FactsOf(const FILE_NAME* nameAttribute) {
    FileNameFacts facts;
    facts.parentRecordNumber = SegmentNumber(nameAttribute->ParentDirectory);
    facts.parentSequenceNumber = nameAttribute->ParentDirectory.SequenceNumber;
    facts.fileAttributes = nameAttribute->FileAttributes;
    facts.modifiedTime = static_cast<int64_t>(nameAttribute->ModificationTime);
    facts.name = nameAttribute->FileName;
    facts.nameLength = nameAttribute->FileNameLength;
    return facts;
}

LinkName PooledLinkOf(const ExtensionName& name, const WCHAR* units) {
    return {name.facts.parentRecordNumber | (static_cast<uint64_t>(name.facts.parentSequenceNumber) << 48),
            units + name.nameOffset, name.facts.nameLength};
}

bool SameLink(const LinkName& left, const LinkName& right) {
    return left.parentReference == right.parentReference && left.length == right.length &&
           std::equal(left.name, left.name + left.length, right.name);
}

// Calls visit for each $FILE_NAME of a record that is not DOS-only. ScanRecordAttributes has already
// accepted the record, so its attribute chain and every $FILE_NAME in it are well formed.
template <typename Visit>
void ForEachLinkName(PFILE_RECORD_SEGMENT_HEADER record, uint32_t recordSize, Visit visit) {
    auto* recordPointer = reinterpret_cast<uint8_t*>(record);
    size_t nextOffset = record->FirstAttributeOffset;
    PATTRIBUTE_RECORD_HEADER attribute = nullptr;
    while (NextAttribute(recordPointer, recordSize, &nextOffset, &attribute) == AttributeStep::Attribute) {
        if (attribute->TypeCode != FileName || attribute->FormCode != 0) {
            continue;
        }
        const auto* nameAttribute = reinterpret_cast<const FILE_NAME*>(reinterpret_cast<const uint8_t*>(attribute) +
                                                                       attribute->Form.Resident.ValueOffset);
        if (nameAttribute->Flags != kDosOnlyNamespace) {
            visit(nameAttribute);
        }
    }
}

// The file a name belongs to, as its base record number and sequence number.
struct FileIdentity {
    uint64_t recordNumber;
    uint16_t sequenceNumber;
};

// Copies a name into the slice's name pool.
void KeepExtensionName(SliceResult& slice, FileIdentity file, const FILE_NAME* nameAttribute, bool delivered) {
    ExtensionName name;
    name.baseRecordNumber = file.recordNumber;
    name.baseSequenceNumber = file.sequenceNumber;
    name.facts = FactsOf(nameAttribute);
    name.facts.name = nullptr;
    name.nameOffset = slice.extensionNameUnits.size();
    name.delivered = delivered;
    slice.extensionNameUnits.insert(slice.extensionNameUnits.end(), nameAttribute->FileName,
                                    nameAttribute->FileName + nameAttribute->FileNameLength);
    slice.extensionNames.push_back(name);
}

void AppendLink(std::vector<MftCompactLink>& links, std::vector<uint16_t>& strings, FileIdentity file,
                const LinkName& link) {
    constexpr uint64_t kRecordMask = (uint64_t{1} << 48) - 1;
    links.push_back({file.recordNumber, link.parentReference & kRecordMask, strings.size(), link.length,
                     file.sequenceNumber, static_cast<uint16_t>(link.parentReference >> 48)});
    const auto* units = reinterpret_cast<const uint16_t*>(link.name);
    strings.insert(strings.end(), units, units + link.length);
}

// What a base record's entry already says: which file it is, which name it took, and whether extension
// records may hold more of its names.
struct BaseNames {
    const ParsedEntry& entry;
    const FILE_NAME* rowName;
    bool attributeListPresent;
};

// Appends a link for each further name of a base record, once per parent and name.
void KeepBaseLinks(PFILE_RECORD_SEGMENT_HEADER record, uint32_t recordSize, const BaseNames& base, SliceResult& slice) {
    const FileIdentity file{base.entry.recordNumber, base.entry.sequenceNumber};
    const LinkName rowLink = LinkOf(*base.rowName);
    const size_t firstLink = slice.links.size();
    ForEachLinkName(record, recordSize, [&](const FILE_NAME* nameAttribute) {
        if (base.attributeListPresent) {
            KeepExtensionName(slice, file, nameAttribute, true);
        }
        const LinkName link = LinkOf(*nameAttribute);
        if (SameLink(link, rowLink)) {
            return;
        }
        for (size_t i = firstLink; i < slice.links.size(); i++) {
            const MftCompactLink& earlier = slice.links[i];
            const LinkName kept{
                earlier.parentRecordNumber | (static_cast<uint64_t>(earlier.parentSequenceNumber) << 48),
                reinterpret_cast<const WCHAR*>(slice.linkStrings.data() + earlier.stringOffset), earlier.stringLength};
            if (SameLink(link, kept)) {
                return;
            }
        }
        AppendLink(slice.links, slice.linkStrings, file, link);
    });
}

bool SameFile(const ExtensionName& left, const ExtensionName& right) {
    return left.baseRecordNumber == right.baseRecordNumber && left.baseSequenceNumber == right.baseSequenceNumber;
}

void SortExtensionNamesByLink(CompactOutput& output) {
    const WCHAR* units = output.extensionNameUnits.data();
    std::sort(output.extensionNames.begin(), output.extensionNames.end(),
              [units](const ExtensionName& left, const ExtensionName& right) {
                  if (left.baseRecordNumber != right.baseRecordNumber) {
                      return left.baseRecordNumber < right.baseRecordNumber;
                  }
                  if (left.baseSequenceNumber != right.baseSequenceNumber) {
                      return left.baseSequenceNumber < right.baseSequenceNumber;
                  }
                  const auto a = PooledLinkOf(left, units);
                  const auto b = PooledLinkOf(right, units);
                  if (a.length != b.length) {
                      return a.length < b.length;
                  }
                  const int order = std::memcmp(a.name, b.name, a.length * sizeof(WCHAR));
                  return order != 0 ? order < 0 : a.parentReference < b.parentReference;
              });
}

}  // namespace

bool DeliverExtensionLinks(const CompactOutput& output, const MftParseSink& sink, const MftParseControl* control) {
    const auto& names = output.extensionNames;
    const WCHAR* units = output.extensionNameUnits.data();
    std::vector<MftCompactLink> links;
    std::vector<uint16_t> strings;
    links.reserve((std::min)(names.size(), kLinkBatch));
    const auto flush = [&]() {
        if (links.empty()) {
            return true;
        }
        if (IsCancelRequested(control) || sink.links(sink.context, links.data(), links.size(), sizeof(MftCompactLink),
                                                     strings.data(), strings.size()) != 0) {
            return false;
        }
        links.clear();
        strings.clear();
        return true;
    };

    // Equal links of a file are adjacent: the group yields one link unless a row or link already carries it.
    for (size_t first = 0; first < names.size();) {
        const LinkName link = PooledLinkOf(names[first], units);
        bool delivered = false;
        size_t next = first;
        for (; next < names.size() && SameFile(names[next], names[first]) &&
               SameLink(PooledLinkOf(names[next], units), link);
             next++) {
            delivered = delivered || names[next].delivered;
        }
        if (!delivered) {
            AppendLink(links, strings, {names[first].baseRecordNumber, names[first].baseSequenceNumber}, link);
            if (links.size() == kLinkBatch && !flush()) {
                return false;
            }
        }
        first = next;
    }
    return flush();
}

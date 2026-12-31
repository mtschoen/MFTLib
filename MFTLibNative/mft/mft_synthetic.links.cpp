// Part of the synthetic-generator component. Included by mft_synthetic.cpp from
// inside its anonymous namespace; do not compile directly.
#ifndef AISLOP_TU_FRAGMENT_SYNTHETIC
    #error "mft_synthetic.links.cpp is a fragment included by mft_synthetic.cpp"
#endif

constexpr uint64_t kSyntheticWindowRecords = 4096ULL;
constexpr uint32_t kMaximumLinkFileNameAttributeBytes = 136U;

uint32_t StepRandom32(uint64_t* randomState) {
    *randomState ^= *randomState << 13;
    *randomState ^= *randomState >> 7;
    *randomState ^= *randomState << 17;
    return static_cast<uint32_t>(*randomState & 0xFFFFFFFFULL);
}

uint64_t StepRandom64(uint64_t* randomState) {
    *randomState ^= *randomState << 13;
    *randomState ^= *randomState >> 7;
    *randomState ^= *randomState << 17;
    return *randomState != 0ULL ? *randomState : 12345678901ULL;
}

uint64_t MixLinkSeed(uint64_t value) {
    value += 0x9E3779B97F4A7C15ULL;
    value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9ULL;
    value = (value ^ (value >> 27)) * 0x94D049BB133111EBULL;
    return value ^ (value >> 31);
}

struct LinkPackingPlan {
    uint32_t recordSize = 0;
    uint16_t firstAttributeOffset = 0;
    uint32_t baseExtraCapacity = 0;
    uint32_t extensionNameCapacity = 0;
    uint32_t baseExtraCount = 0;
    uint32_t extensionRecordCount = 0;
    uint32_t groupRecordCount = 1;
};

LinkPackingPlan ComputeLinkPackingPlan(const uint32_t recordSize, const uint32_t extraNamesPerFile) {
    LinkPackingPlan plan{};
    plan.recordSize = recordSize;
    const auto usaSize = static_cast<uint16_t>((recordSize / 512U) + 1U);
    plan.firstAttributeOffset = static_cast<uint16_t>((0x30U + (usaSize * sizeof(uint16_t)) + 7U) & ~7U);
    const uint32_t fixedBaseOverhead = static_cast<uint32_t>(plan.firstAttributeOffset) + 96U + 120U + 80U + 56U + 8U;
    const uint32_t maxBaseFit =
        recordSize > fixedBaseOverhead ? (recordSize - fixedBaseOverhead) / kMaximumLinkFileNameAttributeBytes : 0U;
    plan.baseExtraCapacity = maxBaseFit < 2U ? maxBaseFit : 2U;
    plan.extensionNameCapacity =
        (recordSize - static_cast<uint32_t>(plan.firstAttributeOffset) - 8U) / kMaximumLinkFileNameAttributeBytes;
    if (extraNamesPerFile > 0U) {
        plan.baseExtraCount = extraNamesPerFile < plan.baseExtraCapacity ? extraNamesPerFile : plan.baseExtraCapacity;
        const uint32_t remaining = extraNamesPerFile - plan.baseExtraCount;
        plan.extensionRecordCount =
            remaining == 0U ? 0U : (remaining + plan.extensionNameCapacity - 1U) / plan.extensionNameCapacity;
        plan.groupRecordCount = 1U + plan.extensionRecordCount;
    }
    return plan;
}

uint16_t WriteReferencedAttributeList(uint8_t* record, const uint16_t offset, const uint64_t extensionRecord,
                                      const uint16_t extensionSequence) {
    auto* attribute = reinterpret_cast<PATTRIBUTE_RECORD_HEADER>(record + offset);
    attribute->TypeCode = AttributeList;
    attribute->FormCode = 0;
    attribute->Form.Resident.ValueOffset = 0x18;
    attribute->Form.Resident.ValueLength = 0x20;
    attribute->RecordLength = 0x38;

    auto* entry = reinterpret_cast<PATTRIBUTE_LIST_ENTRY>(record + offset + 0x18);
    entry->AttributeTypeCode = FileName;
    entry->RecordLength = 0x20;
    entry->AttributeNameLength = 0;
    entry->AttributeNameOffset = 0x1A;
    entry->LowestVcn.QuadPart = 0;
    entry->SegmentReference.SegmentNumberLowPart = static_cast<ULONG>(extensionRecord & 0xFFFFFFFFULL);
    entry->SegmentReference.SegmentNumberHighPart = static_cast<USHORT>(extensionRecord >> 32);
    entry->SegmentReference.SequenceNumber = extensionSequence;
    entry->Reserved = 0;
    return static_cast<uint16_t>(offset + attribute->RecordLength);
}

uint8_t FormatExtraLinkName(const wchar_t* primaryName, const uint32_t extraIndex, const bool sharePrimaryName,
                            std::array<wchar_t, 32>* destination) {
    const auto primaryLength = static_cast<uint8_t>(wcslen(primaryName));
    for (uint8_t i = 0; i < primaryLength; i++) {
        (*destination)[i] = primaryName[i];
    }
    if (sharePrimaryName) {
        (*destination)[primaryLength] = L'\0';
        return primaryLength;
    }
    constexpr std::array<wchar_t, 6> suffixPrefix = {L'.', L'l', L'i', L'n', L'k', L'-'};
    for (size_t i = 0; i < suffixPrefix.size(); i++) {
        (*destination)[primaryLength + i] = suffixPrefix[i];
    }
    const size_t digitsOffset = static_cast<size_t>(primaryLength) + suffixPrefix.size();
    (*destination)[digitsOffset + 0] = static_cast<wchar_t>(L'0' + ((extraIndex / 1000U) % 10U));
    (*destination)[digitsOffset + 1] = static_cast<wchar_t>(L'0' + ((extraIndex / 100U) % 10U));
    (*destination)[digitsOffset + 2] = static_cast<wchar_t>(L'0' + ((extraIndex / 10U) % 10U));
    (*destination)[digitsOffset + 3] = static_cast<wchar_t>(L'0' + (extraIndex % 10U));
    const auto totalLength = static_cast<uint8_t>(digitsOffset + 4U);
    (*destination)[totalLength] = L'\0';
    return totalLength;
}

struct ExtraLinkContext {
    LinkPackingPlan plan{};
    uint64_t baseRecordIndex = 0;
    const wchar_t* primaryName = nullptr;
    size_t primaryParentChoice = 0;
    const uint64_t* directories = nullptr;
    size_t directoryCount = 0;
    uint64_t parentSeed = 0;
    uint32_t extraNamesPerFile = 0;
};

uint16_t WriteExtraLinkAttribute(uint8_t* record, const uint16_t offset, const ExtraLinkContext& context,
                                 const uint32_t extraIndex, const SyntheticMeta& meta) {
    const bool sharePrimaryName = extraIndex == 1U && context.directoryCount > 1U;
    const size_t parentChoice =
        sharePrimaryName ? (context.primaryParentChoice + 1U) % context.directoryCount
                         : static_cast<size_t>(MixLinkSeed(context.parentSeed + extraIndex) % context.directoryCount);
    const uint64_t parentRecord = context.directories[parentChoice];
    std::array<wchar_t, 32> formattedName{};
    const uint8_t nameLength = FormatExtraLinkName(context.primaryName, extraIndex, sharePrimaryName, &formattedName);
    const SyntheticRecordSpec linkSpec{context.baseRecordIndex,
                                       parentRecord,
                                       kRecordInUse,
                                       formattedName.data(),
                                       nameLength,
                                       0,
                                       context.plan.recordSize,
                                       static_cast<uint16_t>(parentRecord + 1ULL)};
    return WriteFileNameAttribute(record, offset, linkSpec, meta);
}

void BuildLinkedBaseRecord(uint8_t* record, const ExtraLinkContext& context, const SyntheticMeta& meta) {
    const uint32_t recordSize = context.plan.recordSize;
    memset(record, 0, recordSize);
    auto* header = reinterpret_cast<PFILE_RECORD_SEGMENT_HEADER>(record);
    header->MultiSectorHeader.Magic = kFileRecordMagic;
    header->MultiSectorHeader.UpdateSequenceArrayOffset = 0x30;
    header->MultiSectorHeader.UpdateSequenceArraySize = static_cast<uint16_t>((recordSize / 512U) + 1U);
    header->SequenceNumber = static_cast<uint16_t>(context.baseRecordIndex + 1ULL);
    header->Reserved2 = static_cast<uint16_t>(1U + context.extraNamesPerFile);
    header->Flags = kRecordInUse;
    header->FirstAttributeOffset = context.plan.firstAttributeOffset;
    memcpy(record + 0x1C, &recordSize, sizeof(recordSize));

    const uint64_t primaryParent = context.directories[context.primaryParentChoice];
    uint16_t offset = context.plan.firstAttributeOffset;
    offset = WriteStandardInformationAttribute(record, offset, meta);
    const SyntheticRecordSpec primarySpec{context.baseRecordIndex,
                                          primaryParent,
                                          kRecordInUse,
                                          context.primaryName,
                                          static_cast<uint8_t>(wcslen(context.primaryName)),
                                          0,
                                          recordSize,
                                          static_cast<uint16_t>(primaryParent + 1ULL)};
    offset = WriteFileNameAttribute(record, offset, primarySpec, meta);
    for (uint32_t extraIndex = 1U; extraIndex <= context.plan.baseExtraCount; extraIndex++) {
        offset = WriteExtraLinkAttribute(record, offset, context, extraIndex, meta);
    }
    if (context.plan.extensionRecordCount > 0U) {
        offset = WriteReferencedAttributeList(record, offset, context.baseRecordIndex + 1ULL,
                                              static_cast<uint16_t>(context.baseRecordIndex + 2ULL));
    }
    if (meta.fileSize > 0ULL) {
        offset = WriteDataAttribute(record, offset, primarySpec, meta);
    }
    reinterpret_cast<PATTRIBUTE_RECORD_HEADER>(record + offset)->TypeCode = EndMarker;
    ApplyUSAProtection(record, static_cast<uint16_t>(context.baseRecordIndex & 0xFFFFULL));
}

struct LinkIndexSpan {
    uint32_t firstLink = 0;
    uint32_t lastLink = 0;
};

void BuildLinkExtensionRecord(uint8_t* record, const uint64_t extensionRecordIndex, const ExtraLinkContext& context,
                              const LinkIndexSpan links, const SyntheticMeta& meta) {
    const uint32_t recordSize = context.plan.recordSize;
    memset(record, 0, recordSize);
    auto* header = reinterpret_cast<PFILE_RECORD_SEGMENT_HEADER>(record);
    header->MultiSectorHeader.Magic = kFileRecordMagic;
    header->MultiSectorHeader.UpdateSequenceArrayOffset = 0x30;
    header->MultiSectorHeader.UpdateSequenceArraySize = static_cast<uint16_t>((recordSize / 512U) + 1U);
    header->SequenceNumber = static_cast<uint16_t>(extensionRecordIndex + 1ULL);
    header->Flags = kRecordInUse;
    header->FirstAttributeOffset = context.plan.firstAttributeOffset;
    memcpy(record + 0x1C, &recordSize, sizeof(recordSize));
    header->BaseFileRecordSegment.SegmentNumberLowPart = static_cast<ULONG>(context.baseRecordIndex & 0xFFFFFFFFULL);
    header->BaseFileRecordSegment.SegmentNumberHighPart = static_cast<USHORT>(context.baseRecordIndex >> 32);
    header->BaseFileRecordSegment.SequenceNumber = static_cast<uint16_t>(context.baseRecordIndex + 1ULL);

    uint16_t offset = context.plan.firstAttributeOffset;
    for (uint32_t extraIndex = links.firstLink; extraIndex <= links.lastLink; extraIndex++) {
        offset = WriteExtraLinkAttribute(record, offset, context, extraIndex, meta);
    }
    reinterpret_cast<PATTRIBUTE_RECORD_HEADER>(record + offset)->TypeCode = EndMarker;
    ApplyUSAProtection(record, static_cast<uint16_t>(extensionRecordIndex & 0xFFFFULL));
}

struct SeededSliceTarget {
    uint8_t* buffer = nullptr;
    uint64_t baseIndex = 0;
    uint64_t globalStart = 0;
    uint64_t globalEnd = 0;

    bool contains(const uint64_t recordIndex) const { return recordIndex >= globalStart && recordIndex < globalEnd; }

    uint8_t* at(const uint64_t recordIndex, const uint32_t recordSize) const {
        return buffer + (static_cast<size_t>(recordIndex - baseIndex) * recordSize);
    }
};

void EmitLinkedFileGroup(const SeededSliceTarget& target, const ExtraLinkContext& context, uint64_t metaState) {
    const uint64_t cursor = context.baseRecordIndex;
    if (cursor + context.plan.groupRecordCount <= target.globalStart || cursor >= target.globalEnd) {
        return;
    }
    const SyntheticMeta meta = RollSyntheticMeta(kRecordInUse, &metaState);
    if (target.contains(cursor)) {
        BuildLinkedBaseRecord(target.at(cursor, context.plan.recordSize), context, meta);
    }
    for (uint32_t extOffset = 0U; extOffset < context.plan.extensionRecordCount; extOffset++) {
        const uint64_t extensionRecordIndex = cursor + 1ULL + extOffset;
        if (!target.contains(extensionRecordIndex)) {
            continue;
        }
        const uint32_t firstLink = context.plan.baseExtraCount + 1U + (extOffset * context.plan.extensionNameCapacity);
        const uint32_t lastLink =
            (std::min)(context.extraNamesPerFile, firstLink + context.plan.extensionNameCapacity - 1U);
        BuildLinkExtensionRecord(target.at(extensionRecordIndex, context.plan.recordSize), extensionRecordIndex,
                                 context, LinkIndexSpan{firstLink, lastLink}, meta);
    }
}

void BuildSeededWindow(const SeededSliceTarget& target, const BatchParameters& parameters, const LinkPackingPlan& plan,
                       const uint64_t windowIndex) {
    const uint32_t recordSize = parameters.recordSize;
    const MftSyntheticOptions& options = parameters.options;
    const uint64_t windowStart = 6ULL + (windowIndex * kSyntheticWindowRecords);
    const uint64_t windowEnd = (std::min)(parameters.totalRecords, windowStart + kSyntheticWindowRecords);
    uint64_t windowState =
        0x9E3779B97F4A7C15ULL ^ (options.seed * 0xBF58476D1CE4E5B9ULL) ^ ((windowIndex + 1ULL) * 0x94D049BB133111EBULL);
    if (windowState == 0ULL) {
        windowState = 12345678901ULL;
    }
    std::array<uint64_t, kSyntheticWindowRecords + 1> directories{};
    directories[0] = 5ULL;
    size_t directoryCount = 1U;

    for (uint64_t cursor = windowStart; cursor < windowEnd;) {
        const uint32_t kindRoll = StepRandom32(&windowState) % 100U;
        if (kindRoll < 10U) {
            if (target.contains(cursor)) {
                memset(target.at(cursor, recordSize), 0, recordSize);
            }
            cursor++;
            continue;
        }
        if (kindRoll < 25U) {
            const uint64_t emptyBase = (StepRandom32(&windowState) % cursor) + 1ULL;
            uint64_t metaState = StepRandom64(&windowState);
            if (target.contains(cursor)) {
                BuildSyntheticRecord(target.at(cursor, recordSize),
                                     {cursor, 0, kRecordInUse, L"ext", 3, emptyBase, recordSize}, &metaState);
            }
            cursor++;
            continue;
        }
        if (kindRoll < 40U) {
            const uint64_t parentRecord = directories[StepRandom32(&windowState) % directoryCount];
            const wchar_t* name = directoryNames[StepRandom32(&windowState) % directoryNameCount];
            uint64_t metaState = StepRandom64(&windowState);
            directories[directoryCount++] = cursor;
            if (target.contains(cursor)) {
                BuildSyntheticRecord(
                    target.at(cursor, recordSize),
                    {cursor, parentRecord, kRecordInUse | kRecordDirectory, name, static_cast<uint8_t>(wcslen(name)), 0,
                     recordSize, static_cast<uint16_t>(parentRecord + 1ULL)},
                    &metaState);
            }
            cursor++;
            continue;
        }

        const size_t primaryParentChoice = StepRandom32(&windowState) % directoryCount;
        const wchar_t* primaryName = fileNames[StepRandom32(&windowState) % fileNameCount];
        const uint32_t linkRoll = StepRandom32(&windowState) % kMaximumPartsPerMillion;
        uint64_t metaState = StepRandom64(&windowState);
        const uint64_t parentSeed = StepRandom64(&windowState);
        const bool isLinked = options.extraNamesPerLinkedFile > 0U && linkRoll < options.linkedFilePartsPerMillion &&
                              (cursor + plan.groupRecordCount <= windowEnd);
        if (!isLinked) {
            if (target.contains(cursor)) {
                const uint64_t parentRecord = directories[primaryParentChoice];
                BuildSyntheticRecord(
                    target.at(cursor, recordSize),
                    {cursor, parentRecord, kRecordInUse, primaryName, static_cast<uint8_t>(wcslen(primaryName)), 0,
                     recordSize, static_cast<uint16_t>(parentRecord + 1ULL)},
                    &metaState);
            }
            cursor++;
            continue;
        }

        const ExtraLinkContext linkContext{plan,
                                           cursor,
                                           primaryName,
                                           primaryParentChoice,
                                           directories.data(),
                                           directoryCount,
                                           parentSeed,
                                           options.extraNamesPerLinkedFile};
        EmitLinkedFileGroup(target, linkContext, metaState);
        cursor += plan.groupRecordCount;
    }
}

void BuildSeededRange(uint8_t* buffer, const BatchParameters& parameters, const SliceRange range) {
    const SeededSliceTarget target{buffer, parameters.baseIndex, parameters.baseIndex + range.start,
                                   parameters.baseIndex + range.end};
    const uint32_t recordSize = parameters.recordSize;
    const MftSyntheticOptions& options = parameters.options;
    const LinkPackingPlan plan = ComputeLinkPackingPlan(recordSize, options.extraNamesPerLinkedFile);

    for (uint64_t recordIndex = target.globalStart; recordIndex < target.globalEnd && recordIndex < 6ULL;
         recordIndex++) {
        uint64_t state =
            (12345678901ULL ^ (options.seed * 0xBF58476D1CE4E5B9ULL)) ^ ((recordIndex * 6364136223846793005ULL) + 1ULL);
        if (state == 0ULL) {
            state = 12345678901ULL;
        }
        (void)StepRandom32(&state);
        uint8_t* record = target.at(recordIndex, recordSize);
        if (recordIndex < 5ULL) {
            BuildSyntheticRecord(record, {recordIndex, 0, kRecordInUse, L"$MFT", 4, 0, recordSize, 1}, &state);
        } else {
            BuildSyntheticRecord(record, {recordIndex, 5, kRecordInUse | kRecordDirectory, L".", 1, 0, recordSize, 6},
                                 &state);
        }
    }

    if (target.globalEnd <= 6ULL) {
        return;
    }

    const uint64_t rangeStart = target.globalStart > 6ULL ? target.globalStart : 6ULL;
    const uint64_t firstWindow = (rangeStart - 6ULL) / kSyntheticWindowRecords;
    const uint64_t lastWindow = (target.globalEnd - 1ULL - 6ULL) / kSyntheticWindowRecords;
    for (uint64_t windowIndex = firstWindow; windowIndex <= lastWindow; windowIndex++) {
        BuildSeededWindow(target, parameters, plan, windowIndex);
    }
}

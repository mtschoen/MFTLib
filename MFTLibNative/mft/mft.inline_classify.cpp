// Part of the inline-content reader. Included by mft.inline_content.cpp from inside its anonymous namespace;
// do not compile directly. Judges one MFT record on its own: what it is, whether it is in use, and what an
// inline request for it would be answered. It reads no volume, so nothing here depends on how the reader gets bytes.
#ifndef AISLOP_TU_FRAGMENT_INLINE_CLASSIFY
    #error "mft.inline_classify.cpp is a fragment included by mft.inline_content.cpp"
#endif

constexpr uint32_t kReparsePointType = 0xC0;
// FILE_ATTRIBUTE_REPARSE_POINT, in the file attributes word of $STANDARD_INFORMATION (value offset 32).
constexpr uint32_t kReparsePointFileAttribute = 0x0400;

// The longest file name answer: the 8-byte parent reference and the 255 UTF-16 units a $FILE_NAME holds at most.
constexpr uint32_t kParentReferenceBytes = 8;
constexpr uint32_t kFileNameContentMaximum = kParentReferenceBytes + static_cast<uint32_t>(255 * sizeof(uint16_t));

// What one record held, judged once however many requests name it. verdict is what the record is
// when it is in use and carries the sequence number the request expects. A content answer points into
// the record's bytes; a file name answer is assembled in nameContent.
struct RecordEvaluation {
    bool readable = false;  // FILE magic and a valid update sequence array
    bool inUse = false;
    uint16_t sequenceNumber = 0;
    MftInlineOutcome verdict = MftInlineUnreadable;
    const uint8_t* content = nullptr;
    uint32_t contentLength = 0;
    alignas(2) uint8_t nameContent[kFileNameContentMaximum] = {};
};

// The unnamed $DATA of a base file record as a verdict: resident, plain and inside its attribute is
// Returned; real but not inline is NotInline; a value the attribute cannot hold is Unreadable.
void ClassifyData(const uint8_t* record, uint32_t recordSize, const ATTRIBUTE_RECORD_HEADER* data,
                  RecordEvaluation* evaluation) {
    if (data->FormCode > 1) {
        return;  // not a form NTFS writes: stays Unreadable
    }
    if (data->FormCode == 1 && data->RecordLength < kNonresidentAttributeHeaderSize) {
        return;  // a nonresident header that does not fit its attribute: stays Unreadable
    }
    if (data->FormCode == 1 || data->Flags != 0) {
        evaluation->verdict = MftInlineNotInline;
        return;
    }
    const size_t valueOffset = data->Form.Resident.ValueOffset;
    const size_t valueLength = data->Form.Resident.ValueLength;
    const auto attributeStart = static_cast<size_t>(reinterpret_cast<const uint8_t*>(data) - record);
    if (valueOffset < kResidentAttributeHeaderSize || valueOffset > data->RecordLength ||
        valueLength > data->RecordLength - valueOffset || attributeStart + valueOffset + valueLength > recordSize) {
        return;
    }
    evaluation->verdict = MftInlineReturned;
    evaluation->content = record + attributeStart + valueOffset;
    evaluation->contentLength = static_cast<uint32_t>(valueLength);
}

// Whether a resident $STANDARD_INFORMATION marks the file a reparse point. False with *readable cleared
// when the attribute is nonresident or its value does not hold the file attributes word.
bool IsReparsePointInStandardInformation(const uint8_t* record, uint32_t recordSize,
                                         const ATTRIBUTE_RECORD_HEADER* information, bool* readable) {
    const size_t valueOffset = information->Form.Resident.ValueOffset;
    const size_t valueLength = information->Form.Resident.ValueLength;
    const auto attributeStart = static_cast<size_t>(reinterpret_cast<const uint8_t*>(information) - record);
    if (information->FormCode != 0 || valueOffset < kResidentAttributeHeaderSize ||
        valueOffset > information->RecordLength || valueLength > information->RecordLength - valueOffset ||
        valueLength < kMinimumStandardInformationSize || attributeStart + valueOffset + valueLength > recordSize) {
        *readable = false;
        return false;
    }
    uint32_t fileAttributes = 0;
    memcpy(&fileAttributes, record + attributeStart + valueOffset + 32, sizeof(fileAttributes));
    return (fileAttributes & kReparsePointFileAttribute) != 0;
}

// What the attribute chain of an in-use record holds, as far as the inline verdict needs.
struct AttributeSurvey {
    const ATTRIBUTE_RECORD_HEADER* data = nullptr;  // the first unnamed $DATA
    size_t unnamedDataCount = 0;
    bool attributeList = false;
    bool reparsePoint = false;
    bool readable = true;
};

// The whole attribute chain is walked, because a reparse point follows the $DATA it governs and a
// malformed attribute anywhere makes the record unreadable. Readable is false when it did.
AttributeSurvey SurveyAttributes(uint8_t* record, uint32_t recordSize) {
    const auto* header = reinterpret_cast<const FILE_RECORD_SEGMENT_HEADER*>(record);
    size_t offset = header->FirstAttributeOffset;
    PATTRIBUTE_RECORD_HEADER attribute = nullptr;
    AttributeSurvey survey;
    AttributeStep step = NextAttribute(record, recordSize, &offset, &attribute);
    while (step == AttributeStep::Attribute) {
        if (attribute->TypeCode == kReparsePointType) {
            survey.reparsePoint = true;
        } else if (attribute->TypeCode == AttributeList) {
            survey.attributeList = true;
        } else if (attribute->TypeCode == StandardInformation) {
            survey.reparsePoint =
                IsReparsePointInStandardInformation(record, recordSize, attribute, &survey.readable) ||
                survey.reparsePoint;
        } else if (attribute->TypeCode == Data && attribute->NameLength == 0) {
            survey.unnamedDataCount++;
            if (survey.data == nullptr) {
                survey.data = attribute;
            }
        }
        step = NextAttribute(record, recordSize, &offset, &attribute);
    }
    survey.readable = survey.readable && step != AttributeStep::Malformed;
    return survey;
}

// The verdict of an in-use record. Data described through an attribute list, a second unnamed $DATA
// and a reparse point (in its own attribute or in the file attributes) are not inline: the base
// record alone does not say what the file's bytes are.
void ClassifyInUseRecord(uint8_t* record, uint32_t recordSize, RecordEvaluation* evaluation) {
    const auto* header = reinterpret_cast<const FILE_RECORD_SEGMENT_HEADER*>(record);
    const AttributeSurvey survey = SurveyAttributes(record, recordSize);
    if (!survey.readable) {
        return;
    }
    if (!IsBaseRecord(*header) || (header->Flags & kRecordDirectory) != 0 || survey.reparsePoint ||
        survey.attributeList || survey.unnamedDataCount != 1) {
        evaluation->verdict = MftInlineNotInline;
        return;
    }
    ClassifyData(record, recordSize, survey.data, evaluation);
}

bool IsAllZero(const uint8_t* bytes, uint32_t length) {
    return std::all_of(bytes, bytes + length, [](uint8_t value) { return value == 0; });
}

// Whether the record's sectors are whole, leaving the bytes their update sequence array saved in place.
bool HasValidFixup(const MftInlineReader& reader, uint8_t* record) {
    return reader.fixupsApplied || ApplyFixup(record, reader.recordSize);
}

// Checks the record at record[0, reader.recordSize) and reads its header: whether it is readable, in use and which
// sequence number it carries. An in-use record whose used length exceeds the record is unreadable. Fixes the record up
// in place, so it is judged once. True when an in-use, readable record is left for its kind to classify.
bool EvaluateHeader(const MftInlineReader& reader, uint8_t* record, RecordEvaluation* evaluation,
                    uint32_t* usedLength) {
    const uint32_t recordSize = reader.recordSize;
    const auto* header = reinterpret_cast<const FILE_RECORD_SEGMENT_HEADER*>(record);
    if (IsAllZero(record, recordSize)) {
        // A slot NTFS never wrote is zero-filled throughout: free, not damaged.
        evaluation->readable = true;
        return false;
    }
    if (header->MultiSectorHeader.Magic != kFileRecordMagic || !HasValidFixup(reader, record)) {
        return false;
    }
    evaluation->readable = true;
    evaluation->sequenceNumber = header->SequenceNumber;
    evaluation->inUse = (header->Flags & kRecordInUse) != 0;
    *usedLength = header->Reserved3[0];
    if (evaluation->inUse && *usedLength > recordSize) {
        evaluation->readable = false;
    }
    return evaluation->inUse && evaluation->readable;
}

// Judges the record at record[0, reader.recordSize) for its resident content.
RecordEvaluation EvaluateRecord(const MftInlineReader& reader, uint8_t* record) {
    RecordEvaluation evaluation;
    uint32_t usedLength = 0;
    if (EvaluateHeader(reader, record, &evaluation, &usedLength)) {
        ClassifyInUseRecord(record, usedLength, &evaluation);
    }
    return evaluation;
}

// The outcome of one request given what its record held.
MftInlineOutcome OutcomeFor(const RecordEvaluation& evaluation, uint32_t expectedSequenceNumber) {
    if (!evaluation.readable) {
        return MftInlineUnreadable;
    }
    if (!evaluation.inUse || static_cast<uint32_t>(evaluation.sequenceNumber) != expectedSequenceNumber) {
        return MftInlineSuperseded;
    }
    return evaluation.verdict;
}

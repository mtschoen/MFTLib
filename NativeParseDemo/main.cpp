// Parses an MFT dump file through the public native API alone: one call returns every record.
// Usage: NativeParseDemo <dump file>. Exit code 0 success, 1 failure, 2 usage. A dump needs no elevation.

#ifdef _WIN32
    #define EXPORT __declspec(dllimport)  // the header's EXPORT hook: this program consumes the library's exports
#endif
#include "../MFTLibNative/mft_api.h"

#include <cstdio>
#include <iostream>
#include <string>

namespace {

// Converts UTF-16 code units (wchar_t on Windows, char16_t elsewhere) to a UTF-8 string.
template <typename Unit>
std::string ToUtf8(const Unit* units, size_t count) {
    std::string text;
    for (size_t index = 0; index < count; index++) {
        uint32_t point = static_cast<uint16_t>(units[index]);
        const bool highSurrogate = point >= 0xD800 && point < 0xDC00;
        if (highSurrogate && index + 1 < count && (static_cast<uint16_t>(units[index + 1]) & 0xFC00) == 0xDC00) {
            point = 0x10000 + ((point - 0xD800) << 10) + (static_cast<uint16_t>(units[++index]) - 0xDC00);
        } else if (point >= 0xD800 && point < 0xE000) {
            point = 0xFFFD;  // a lone surrogate is not text
        }
        if (point < 0x80) {
            text += static_cast<char>(point);
        } else if (point < 0x800) {
            text += static_cast<char>(0xC0 | (point >> 6));
            text += static_cast<char>(0x80 | (point & 0x3F));
        } else if (point < 0x10000) {
            text += static_cast<char>(0xE0 | (point >> 12));
            text += static_cast<char>(0x80 | ((point >> 6) & 0x3F));
            text += static_cast<char>(0x80 | (point & 0x3F));
        } else {
            text += static_cast<char>(0xF0 | (point >> 18));
            text += static_cast<char>(0x80 | ((point >> 12) & 0x3F));
            text += static_cast<char>(0x80 | ((point >> 6) & 0x3F));
            text += static_cast<char>(0x80 | (point & 0x3F));
        }
    }
    return text;
}

template <size_t Units>
std::string MessageText(const MftMessageChar (&message)[Units]) {
    size_t length = 0;
    while (length < Units && message[length] != 0) length++;
    return ToUtf8(message, length);
}

}  // namespace

int main(int argumentCount, char** arguments) {
    if (argumentCount != 2) {
        std::cerr << "usage: NativeParseDemo <dump file>\n";
        return 2;
    }
    // Refuse to read records through a library whose layout differs from this header.
    if (GetMftNativeAbiVersion() != MFT_NATIVE_ABI_VERSION) {
        std::cerr << "native ABI " << GetMftNativeAbiVersion() << ", header ABI " << MFT_NATIVE_ABI_VERSION << "\n";
        return 1;
    }
    MftDumpInputInfo info{};
    MftDumpInput* input = OpenMftDumpInput(arguments[1], &info);
    if (input == nullptr) {
        std::cerr << "open failed: " << MessageText(info.errorMessage) << "\n";
        return 1;
    }
    // Zero chunk records lets the library choose; no control block, progress callback or context.
    MftParseResult* result = ParseMftDumpInput(input, 0, nullptr, nullptr, nullptr);
    int exitCode = 1;
    if (result == nullptr || result->errorMessage[0] != 0) {
        std::cerr << "parse failed: " << (result ? MessageText(result->errorMessage) : std::string("no result"))
                  << "\n";
    } else if (result->entryStride != sizeof(MftCompactEntry)) {
        std::cerr << "entry stride " << result->entryStride << ", header " << sizeof(MftCompactEntry) << "\n";
    } else {
        std::printf("total=%llu used=%llu\n", static_cast<unsigned long long>(result->totalRecords),
                    static_cast<unsigned long long>(result->usedRecords));
        const uint64_t shown = result->usedRecords < 5 ? result->usedRecords : 5;
        for (uint64_t row = 0; row < shown; row++) {
            const MftCompactEntry& entry = result->entries[row];  // a name is a slice of the native-owned pool
            const bool inPool = entry.stringOffset + entry.stringLength <= result->entryStringUnits;
            const std::string name =
                inPool ? ToUtf8(result->entryStrings + entry.stringOffset, entry.stringLength) : "?";
            std::printf("record=%llu parent=%llu size=%lld name=%s\n",
                        static_cast<unsigned long long>(entry.recordNumber),
                        static_cast<unsigned long long>(entry.parentRecordNumber), static_cast<long long>(entry.size),
                        name.c_str());
        }
        exitCode = 0;
    }
    FreeMftResult(result);  // after this the entries and names are gone
    CloseMftDumpInput(input);
    return exitCode;
}

#pragma once
#include <cstddef>
#include <cstdint>
#include <span>
#include <string_view>
#include <vector>

namespace asar::prelobby_wire {

inline constexpr uint8_t kBondStop = 0u;
inline constexpr uint8_t kBondBool = 2u;
inline constexpr uint8_t kBondUInt16 = 4u;
inline constexpr uint8_t kBondString = 9u;
inline constexpr uint8_t kBondStruct = 10u;
inline constexpr uint8_t kBondList = 11u;
inline constexpr uint8_t kBondSet = 12u;
inline constexpr uint8_t kBondMap = 13u;
inline constexpr uint8_t kBondInt32 = 16u;
inline constexpr uint8_t kBondWString = 18u;

class BondV2StructBuilder final {
public:
    static void AppendVarUInt(std::vector<uint8_t>& out, uint64_t value) {
        do {
            auto byte = static_cast<uint8_t>(value & 0x7Fu);
            value >>= 7u;
            if (value != 0u) byte |= 0x80u;
            out.push_back(byte);
        } while (value != 0u);
    }

    static uint64_t ZigZag32(int32_t value) noexcept {
        const auto bits = static_cast<uint32_t>(value);
        const auto inverted = ~bits;
        return value < 0
            ? (static_cast<uint64_t>(inverted) * 2ULL + 1ULL)
            : (static_cast<uint64_t>(bits) * 2ULL);
    }

    void WriteFieldHeader(uint16_t ordinal, uint8_t wireType) {
        const auto maskedType = static_cast<uint8_t>(wireType & 0x1Fu);
        if (ordinal <= 5u) {
            body_.push_back(static_cast<uint8_t>((ordinal << 5u) | maskedType));
        } else if (ordinal <= 255u) {
            body_.push_back(static_cast<uint8_t>(0xC0u | maskedType));
            body_.push_back(static_cast<uint8_t>(ordinal));
        } else {
            body_.push_back(static_cast<uint8_t>(0xE0u | maskedType));
            body_.push_back(static_cast<uint8_t>(ordinal & 0xFFu));
            body_.push_back(static_cast<uint8_t>((ordinal >> 8u) & 0xFFu));
        }
    }

    void WriteBool(uint16_t ordinal, bool value) {
        WriteFieldHeader(ordinal, kBondBool);
        body_.push_back(value ? 1u : 0u);
    }

    void WriteInt32(uint16_t ordinal, int32_t value) {
        WriteFieldHeader(ordinal, kBondInt32);
        AppendVarUInt(body_, ZigZag32(value));
    }

    void WriteString(uint16_t ordinal, std::string_view text) {
        WriteFieldHeader(ordinal, kBondString);
        AppendRawString(text);
    }

    void WriteWString(uint16_t ordinal, std::wstring_view text) {
        WriteFieldHeader(ordinal, kBondWString);
        AppendVarUInt(body_, text.size());
        for (const wchar_t ch : text) {
            const auto codeUnit = static_cast<uint16_t>(ch);
            body_.push_back(static_cast<uint8_t>(codeUnit & 0xFFu));
            body_.push_back(static_cast<uint8_t>((codeUnit >> 8u) & 0xFFu));
        }
    }

    void WriteStruct(uint16_t ordinal, std::span<const uint8_t> framedStruct) {
        WriteFieldHeader(ordinal, kBondStruct);
        AppendRawBytes(framedStruct);
    }

    void BeginList(uint16_t ordinal, uint8_t elemWireType, uint32_t count) {
        WriteFieldHeader(ordinal, kBondList);
        body_.push_back(static_cast<uint8_t>(elemWireType & 0x1Fu));
        AppendVarUInt(body_, count);
    }

    void BeginSet(uint16_t ordinal, uint8_t elemWireType, uint32_t count) {
        WriteFieldHeader(ordinal, kBondSet);
        body_.push_back(static_cast<uint8_t>(elemWireType & 0x1Fu));
        AppendVarUInt(body_, count);
    }

    void BeginMap(uint16_t ordinal, uint8_t keyWireType, uint8_t valWireType,
        uint32_t count) {
        WriteFieldHeader(ordinal, kBondMap);
        body_.push_back(static_cast<uint8_t>(keyWireType & 0x1Fu));
        body_.push_back(static_cast<uint8_t>(valWireType & 0x1Fu));
        AppendVarUInt(body_, count);
    }

    void AppendRawString(std::string_view text) {
        AppendVarUInt(body_, text.size());
        body_.insert(body_.end(),
            reinterpret_cast<const uint8_t*>(text.data()),
            reinterpret_cast<const uint8_t*>(text.data()) + text.size());
    }

    void AppendRawUInt16(uint16_t value) {
        AppendVarUInt(body_, value);
    }

    void AppendRawInt32(int32_t value) {
        AppendVarUInt(body_, ZigZag32(value));
    }

    void AppendRawBytes(std::span<const uint8_t> bytes) {
        body_.insert(body_.end(), bytes.begin(), bytes.end());
    }

    std::vector<uint8_t> Finish() {
        body_.push_back(kBondStop);
        std::vector<uint8_t> framed;
        framed.reserve(body_.size() + 5u);
        AppendVarUInt(framed, body_.size());
        framed.insert(framed.end(), body_.begin(), body_.end());
        return framed;
    }

private:
    std::vector<uint8_t> body_;
};

} // namespace asar::prelobby_wire

#include "CoopLobbyOutboundInternal.h"
#include "CoopLobbyRoute.h"

#include <cstring>

namespace asar::lobby_outbound {
namespace {

bool ReadWord(const void* source, void*& word) noexcept {
    word = nullptr;
    if (!source) return false;
    __try {
        word = *static_cast<void* const volatile*>(source);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        word = nullptr;
        return false;
    }
}

bool WriteWord(void* destination, void* word, DWORD& error) noexcept {
    error = ERROR_SUCCESS;
    if (!destination) {
        error = ERROR_INVALID_PARAMETER;
        return false;
    }
    __try {
        *static_cast<void* volatile*>(destination) = word;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        error = GetExceptionCode();
        return false;
    }
}

bool RestoreWord(void* destination, void* expected, DWORD& error) noexcept {
    void* current{};
    if (!ReadWord(destination, current)) {
        error = ERROR_INVALID_ACCESS;
        return false;
    }
    if (current == expected) return true;
    return WriteWord(destination, expected, error);
}

bool RestoreSharedPair(void* output, const detail::SharedPair& original) noexcept {
    if (!output) return false;
    auto* const raw = output;
    auto* const control = static_cast<unsigned char*>(output) + sizeof(void*);
    DWORD ignored{};
    const auto rawRestored = RestoreWord(raw, original.raw, ignored);
    const auto controlRestored = RestoreWord(control, original.control, ignored);
    return rawRestored && controlRestored;
}

bool WritableRange(const void* address, size_t bytes) noexcept {
    if (!address || !bytes) return false;
    const auto first = reinterpret_cast<uintptr_t>(address);
    if (bytes - 1 > UINTPTR_MAX - first) return false;
    const auto last = first + bytes - 1;
    auto cursor = first;
    while (cursor <= last) {
        MEMORY_BASIC_INFORMATION info{};
        if (!VirtualQuery(reinterpret_cast<const void*>(cursor), &info,
            sizeof(info)) || info.State != MEM_COMMIT ||
            (info.Protect & (PAGE_GUARD | PAGE_NOACCESS)))
            return false;
        const auto protection = info.Protect & 0xFF;
        if (protection != PAGE_READWRITE && protection != PAGE_WRITECOPY &&
            protection != PAGE_EXECUTE_READWRITE &&
            protection != PAGE_EXECUTE_WRITECOPY)
            return false;
        const auto region = reinterpret_cast<uintptr_t>(info.BaseAddress);
        if (info.RegionSize > UINTPTR_MAX - region ||
            region + info.RegionSize <= cursor)
            return false;
        cursor = region + info.RegionSize;
    }
    return true;
}

bool EqualHostIgnoreCase(const char* host, size_t length,
    const char* expected, size_t expectedLength) noexcept {
    if (length != expectedLength) return false;
    for (size_t i = 0; i < expectedLength; ++i) {
        auto a = static_cast<unsigned char>(host[i]);
        auto b = static_cast<unsigned char>(expected[i]);
        if (a >= 'A' && a <= 'Z') a = static_cast<unsigned char>(a + ('a' - 'A'));
        if (b >= 'A' && b <= 'Z') b = static_cast<unsigned char>(b + ('a' - 'A'));
        if (a != b) return false;
    }
    return true;
}

bool EqualHost(const char* host) noexcept {
    if (!host) return false;
    __try {
        const auto length = strnlen_s(host, 64);
        return EqualHostIgnoreCase(host, length, LobbyHost, sizeof(LobbyHost) - 1) ||
            EqualHostIgnoreCase(host, length, LobbyPluralHost, sizeof(LobbyPluralHost) - 1);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool LobbyPath(const char* path) noexcept {
    if (!path) return false;
    __try {
        const auto length = strnlen_s(path, 256);
        if (length == 0 || length >= 256) return false;
        constexpr const char* kPrefixes[]{
            "/h5pc/lobbies/",
            "/h5pc/lobby/",
            "/lobbies/",
            "/lobby/",
        };
        size_t matchedPrefix = 0;
        for (const auto* prefix : kPrefixes) {
            const auto prefixLength = strlen(prefix);
            if (length > prefixLength && memcmp(path, prefix, prefixLength) == 0) {
                matchedPrefix = prefixLength;
                break;
            }
        }
        if (!matchedPrefix) return false;
        for (size_t i = matchedPrefix; i < length; ++i)
            if (path[i] == '?' || path[i] == '#') return false;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

} // namespace

namespace detail {

DWORD CopyString(const char* source, char* destination, size_t capacity) noexcept {
    if (!source || !destination || capacity < 2) return ERROR_INVALID_PARAMETER;
    __try {
        const auto length = strnlen_s(source, capacity);
        if (!length || length >= capacity) return ERROR_BUFFER_OVERFLOW;
        memcpy(destination, source, length);
        destination[length] = 0;
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return GetExceptionCode();
    }
}

DWORD CopyPathWithoutQuery(const char* source, char* destination,
    size_t capacity) noexcept {
    if (!source || !destination || capacity < 2)
        return ERROR_INVALID_PARAMETER;
    __try {
        size_t length = 0;
        while (length < capacity && source[length] &&
            source[length] != '?' && source[length] != '#')
            ++length;
        if (!length) return ERROR_INVALID_DATA;
        if (length >= capacity) return ERROR_BUFFER_OVERFLOW;
        memcpy(destination, source, length);
        destination[length] = 0;
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return GetExceptionCode();
    }
}

DWORD CopyOptionalString(const char* source, char* destination,
    size_t capacity) noexcept {
    if (!destination || capacity < 2) return ERROR_INVALID_PARAMETER;
    if (!source) {
        destination[0] = 0;
        return ERROR_SUCCESS;
    }
    __try {
        const auto length = strnlen_s(source, capacity);
        if (length >= capacity) return ERROR_BUFFER_OVERFLOW;
        if (length) memcpy(destination, source, length);
        destination[length] = 0;
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        destination[0] = 0;
        return GetExceptionCode();
    }
}

DWORD CopyStringExact(const char* source, char* destination, size_t capacity,
    const char* expected) noexcept {
    const auto error = CopyString(source, destination, capacity);
    if (error) return error;
    __try {
        return strcmp(destination, expected) ? ERROR_INVALID_DATA : ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return GetExceptionCode();
    }
}

DWORD CopyBlob(const void* source, void* destination, size_t capacity,
    uint32_t& copied) noexcept {
    copied = 0;
    if (!source || !destination) return ERROR_INVALID_PARAMETER;
    BondBlob blob{};
    __try {
        memcpy(&blob, source, sizeof(blob));
        if (!blob.size || blob.size > capacity || !blob.data)
            return ERROR_INVALID_DATA;
        const auto address = reinterpret_cast<uintptr_t>(blob.data);
        if (blob.size > UINTPTR_MAX - address) return ERROR_ARITHMETIC_OVERFLOW;
        memcpy(destination, blob.data, static_cast<size_t>(blob.size));
        copied = static_cast<uint32_t>(blob.size);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        copied = 0;
        return GetExceptionCode();
    }
}

DWORD ReadSharedPair(const void* output, SharedPair& pair) noexcept {
    pair = {};
    if (!output) return ERROR_INVALID_PARAMETER;
    __try {
        memcpy(&pair, output, sizeof(pair));
        return pair.raw && pair.control ? ERROR_SUCCESS : ERROR_NO_DATA;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        pair = {};
        return GetExceptionCode();
    }
}

DWORD CommitSharedPair(void* output, const SharedPair& replacement,
    const SharedPair& original, bool& rollbackSucceeded) noexcept {
    rollbackSucceeded = true;
    if (!output) return ERROR_INVALID_PARAMETER;
    if (reinterpret_cast<uintptr_t>(output) % alignof(void*))
        return ERROR_DATATYPE_MISMATCH;
    if (!WritableRange(output, sizeof(SharedPair))) return ERROR_WRITE_PROTECT;

    auto* const raw = output;
    auto* const control = static_cast<unsigned char*>(output) + sizeof(void*);
    DWORD error{};
    if (!WriteWord(raw, replacement.raw, error)) {
        rollbackSucceeded = RestoreSharedPair(output, original);
        return error;
    }
    if (!WriteWord(control, replacement.control, error)) {
        rollbackSucceeded = RestoreSharedPair(output, original);
        return error;
    }
    return ERROR_SUCCESS;
}

DWORD ReadAuthorization(const Authorization* source,
    Authorization& authorization) noexcept {
    authorization = {};
    if (!source) return ERROR_SUCCESS;
    __try {
        memcpy(&authorization, source, sizeof(authorization));
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        authorization = {};
        return GetExceptionCode();
    }
}

DWORD ResolveNative(const SharedPair& pair, const void* moduleBase,
    size_t moduleSize, void* (&vtable)[kVtableWords]) noexcept {
    if (!pair.raw || !moduleBase || !moduleSize) return ERROR_INVALID_PARAMETER;
    const auto first = reinterpret_cast<uintptr_t>(moduleBase);
    if (moduleSize > UINTPTR_MAX - first) return ERROR_ARITHMETIC_OVERFLOW;
    const auto last = first + moduleSize;
    auto* slots = static_cast<void**>(nullptr);
    __try {
        slots = *reinterpret_cast<void***>(pair.raw);
        const auto address = reinterpret_cast<uintptr_t>(slots);
        if (address < first || address >= last ||
            sizeof(vtable) > last - address)
            return ERROR_REVISION_MISMATCH;
        memcpy(vtable, slots, sizeof(vtable));
        for (uint32_t index = 0; index < kVtableWords; ++index) {
            const auto target = reinterpret_cast<uintptr_t>(vtable[index]);
            if (target < first || target >= last) return ERROR_REVISION_MISMATCH;
        }
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        memset(vtable, 0, sizeof(vtable));
        return GetExceptionCode();
    }
}

bool ReleaseNative(SharedPair& pair, DWORD& fault) noexcept {
    fault = ERROR_SUCCESS;
    if (!pair.control) {
        pair = {};
        return false;
    }
    __try {
        auto* counter = static_cast<volatile LONG*>(pair.control);
        if (InterlockedDecrement(counter + 2) == 0) {
            auto** vtable = *reinterpret_cast<void***>(pair.control);
            reinterpret_cast<void(__fastcall*)(void*)>(vtable[0])(pair.control);
            if (InterlockedDecrement(counter + 3) == 0)
                reinterpret_cast<void(__fastcall*)(void*)>(vtable[1])(pair.control);
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        fault = GetExceptionCode();
    }
    pair = {};
    return true;
}

DWORD ReadTaskValue(const void* taskOutput, uintptr_t& word) noexcept {
    word = 0;
    if (!taskOutput) return ERROR_INVALID_PARAMETER;
    void* value{};
    if (!ReadWord(taskOutput, value)) return ERROR_INVALID_ACCESS;
    word = reinterpret_cast<uintptr_t>(value);
    return ERROR_SUCCESS;
}

DWORD ReadTaskWord(const void* taskOutput, uintptr_t& word) noexcept {
    const auto error = ReadTaskValue(taskOutput, word);
    if (error) return error;
    return word ? ERROR_SUCCESS : ERROR_NO_DATA;
}

bool RestoreTaskValue(void* taskOutput, uintptr_t word, DWORD& error) noexcept {
    return WriteWord(taskOutput, reinterpret_cast<void*>(word), error);
}

} // namespace detail

bool IsLobbyUri(const char* path, const char* host) noexcept {
    return LobbyPath(path) && EqualHost(host);
}

bool IsLobbyControlUri(const char* path, const char* host,
    uint32_t method) noexcept {
    if (!path || !host) return false;
    __try {
        const auto pathLen = strnlen_s(path, 256);
        const auto hostLen = strnlen_s(host, 128);
        if (!pathLen || pathLen >= 256 || !hostLen || hostLen >= 128)
            return false;
        return asar::lobby_route::IsLocallyAnsweredLobbyRoute(path, host, method);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

} // namespace asar::lobby_outbound

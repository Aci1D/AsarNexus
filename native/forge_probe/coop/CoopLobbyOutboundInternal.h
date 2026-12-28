#pragma once

#include "CoopLobbyOutbound.h"
#include "CoopLobbyRequestMailbox.h"

#include <cstddef>
#include <cstdint>

namespace asar::lobby_outbound::detail {

inline constexpr uint32_t kVtableWords = 19; // through +0x90
inline constexpr uint32_t kExecuteIndex = 0x18 / 8;
inline constexpr uint32_t kBodyIndex = 0x58 / 8;
inline constexpr uint32_t kContentTypeIndex = 0x80 / 8;
inline constexpr uint32_t kTypeNameIndex = 0x88 / 8;
inline constexpr uint32_t kNoLobbyRequest = ERROR_NOT_SUPPORTED;

using BodyFn = void(__fastcall*)(void*, const void*);
using TextFn = void(__fastcall*)(void*, const char*);
using ExecuteFn = void*(__fastcall*)(void*, void*);

struct Root;

struct Message {
    void** vtable;
    Root* root;
};

// This is the allocation object referenced by the control pointer in an MSVC
// shared_ptr. ServiceLink uses control+8/+12 as the strong/weak counts and the
// first two native vtable entries as destroy/deallocate.
struct Control {
    void** vtable;
    volatile LONG strong;
    volatile LONG weak;
};

struct SharedPair {
    void* raw;
    void* control;
};

// ServiceLink passes a 32-byte Bond blob view to the +0x58 setter. IDA shows
// SerializeBondMessage writes the data pointer at +0x10 and its uint32 size at
// +0x18. The preceding raw/control words are the shared owner and are not body
// bytes.
struct BondBlob {
    void* sharedOwnerRaw;
    void* sharedOwnerControl;
    void* data;
    uint32_t size;
    uint32_t padding;
};

static_assert(sizeof(BondBlob) == 32);
static_assert(offsetof(BondBlob, data) == 0x10);
static_assert(offsetof(BondBlob, size) == 0x18);

struct Root {
    Control control;
    Message message;
    SRWLOCK gate;
    SharedPair nativePair;
    void* nativeVtable[kVtableWords];
    BodyFn nativeBody;
    TextFn nativeContentType;
    TextFn nativeTypeName;
    ExecuteFn nativeExecute;
    Responder responder;
    void* responderContext;
    Authorization authorization;
    Authorizer authorizer;
    uint32_t hasAuthorization;
    uint32_t method;
    DWORD error;
    uint32_t bodyBytes;
    uint32_t sawBody;
    uint32_t sawContentType;
    uint32_t sawTypeName;
    uint32_t contentTypeMatches;
    uint32_t copyError;
    char path[256];
    char host[128];
    char query[256];
    char typeName[128];
    unsigned char body[lobby_requests::MaxBodyBytes];
};

static_assert(offsetof(Control, strong) == 8);
static_assert(offsetof(Control, weak) == 12);
static_assert(offsetof(Message, root) == 8);

DWORD CopyString(const char* source, char* destination, size_t capacity) noexcept;
DWORD CopyPathWithoutQuery(const char* source, char* destination, size_t capacity) noexcept;
DWORD CopyOptionalString(const char* source, char* destination, size_t capacity) noexcept;
DWORD CopyStringExact(const char* source, char* destination, size_t capacity,
    const char* expected) noexcept;
DWORD CopyBlob(const void* source, void* destination, size_t capacity,
    uint32_t& copied) noexcept;
DWORD ReadSharedPair(const void* output, SharedPair& pair) noexcept;
DWORD CommitSharedPair(void* output, const SharedPair& replacement,
    const SharedPair& original, bool& rollbackSucceeded) noexcept;
DWORD ReadAuthorization(const Authorization* source,
    Authorization& authorization) noexcept;
DWORD ResolveNative(const SharedPair& pair, const void* moduleBase,
    size_t moduleSize, void* (&vtable)[kVtableWords]) noexcept;
bool ReleaseNative(SharedPair& pair, DWORD& fault) noexcept;
DWORD ReadTaskValue(const void* taskOutput, uintptr_t& word) noexcept;
DWORD ReadTaskWord(const void* taskOutput, uintptr_t& word) noexcept;
bool RestoreTaskValue(void* taskOutput, uintptr_t word, DWORD& error) noexcept;

} // namespace asar::lobby_outbound::detail

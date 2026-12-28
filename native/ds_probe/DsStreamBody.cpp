#include "DsStreamBody.h"
#include "ImageProfiles.h"
#include <cstring>
#include <span>

namespace dsprobe {
namespace {

constexpr uintptr_t kRefCountVtableRva = 0x164108;
constexpr uintptr_t kRawPtrBufferVtableRva = 0x164140;

using RefCountAction = void (__fastcall*)(void*);
SRWLOCK tableGate = SRWLOCK_INIT;
const void* const* nativeRefCountVtable{};
const void* const* nativeRawPtrVtable{};
const void* ownedRefCountVtable[4]{};
RefCountAction originalRefCountDestroy{};

void __fastcall destroyOwnedRefCount(void* ctrl) noexcept {
    // Remove the binding before native destruction can recycle any addresses.
    void* block = globalOwnedBodyVault().take(ctrl);
    originalRefCountDestroy(ctrl);
    freeProcessHeapBody(block);
}

constexpr uintptr_t kOptsInit = 0xB5E1E0;
constexpr uintptr_t kTaskFromResponse = 0xF77610;
constexpr uintptr_t kOptsFree = 0xB1FEB0;
constexpr uintptr_t kCreateRawPtrBuffer = 0x37B80;
constexpr uintptr_t kCreateInputStream = 0x382E0;
constexpr uintptr_t kStreamOptsInit = 0x16FC0;
constexpr uintptr_t kStreamOptsFree = 0x16E60;
constexpr uintptr_t kReleaseRawPtrBuffer = 0x14B40;
constexpr uintptr_t kSetContentType = 0x15440;
constexpr uintptr_t kSetDataAvailable = 0x2AF80;

using Unary = void* (__fastcall*)(void*);
using CreateResponse = void* (__fastcall*)(void*, int);
using TaskFromResponse = void* (__fastcall*)(void*, const void*, void*);
using CreateBuffer = void* (__fastcall*)(void*, const void*, size_t, void*, unsigned);
using CreateInputStream = void* (__fastcall*)(void*, void*);
using SetContentType = void* (__fastcall*)(void*, const char*, size_t);
using SetDataAvailable = char (__fastcall*)(void*, uint64_t);

struct InboundTaskModules {
    uintptr_t executable;
    uintptr_t serviceLink;
    CreateResponse createResponse;
};

struct InboundTaskInit {
    InboundTaskModules modules;
    DWORD error;
    uintptr_t mismatchRva;
};

struct RequiredPrologue {
    uintptr_t rva;
    unsigned char bytes[16];
    size_t length = 16;
};

INIT_ONCE inboundTaskInit = INIT_ONCE_STATIC_INIT;
InboundTaskModules inbound{};

uintptr_t mismatchedPrologue(uintptr_t base, std::span<const RequiredPrologue> checks) noexcept {
    for (const auto& check : checks) {
        if (memcmp(reinterpret_cast<const void*>(base + check.rva), check.bytes, check.length) != 0)
            return check.rva;
    }
    return 0;
}

BOOL CALLBACK bindInboundTasks(PINIT_ONCE, void* context, void**) noexcept {
    auto& init = *static_cast<InboundTaskInit*>(context);
    auto& modules = init.modules;
    using namespace asar::profiles;
    if (!MatchesAmd64Pe(reinterpret_cast<const void*>(modules.executable), kLocalDsExe) ||
        !MatchesAmd64Pe(reinterpret_cast<const void*>(modules.serviceLink), kLocalDsServiceLink)) {
        init.error = ERROR_BAD_EXE_FORMAT;
        return FALSE;
    }

    // The completed response task uses the executable's pplx. Stream options
    // and content-ready signalling belong to ServiceLink's separate pplx.
    constexpr RequiredPrologue exeChecks[]{
        {kOptsInit, {0x40, 0x53, 0x48, 0x83, 0xec, 0x30, 0x48, 0x8b}, 8},
        {kTaskFromResponse, {0x48, 0x8b, 0xc4, 0x48, 0x89, 0x50, 0x10, 0x55}, 8},
        {kOptsFree, {0x40, 0x57, 0x48, 0x83, 0xec, 0x30, 0x48, 0xc7}, 8},
    };
    constexpr RequiredPrologue streamChecks[]{
        {kCreateRawPtrBuffer, {0x48, 0x89, 0x4c, 0x24, 0x08, 0x56, 0x57, 0x41, 0x56, 0x48, 0x83, 0xec, 0x40, 0x48, 0xc7, 0x44}},
        {kCreateInputStream, {0x48, 0x89, 0x54, 0x24, 0x10, 0x57, 0x48, 0x83, 0xec, 0x70, 0x48, 0xc7, 0x44, 0x24, 0x28, 0xfe}},
        {kStreamOptsInit, {0x40, 0x57, 0x48, 0x83, 0xec, 0x40, 0x48, 0xc7, 0x44, 0x24, 0x20, 0xfe, 0xff, 0xff, 0xff, 0x48}},
        {kStreamOptsFree, {0x40, 0x57, 0x48, 0x83, 0xec, 0x30, 0x48, 0xc7, 0x44, 0x24, 0x20, 0xfe, 0xff, 0xff, 0xff, 0x48}},
        {kReleaseRawPtrBuffer, {0x40, 0x57, 0x48, 0x83, 0xec, 0x30, 0x48, 0xc7, 0x44, 0x24, 0x20, 0xfe, 0xff, 0xff, 0xff, 0x48}},
        {kSetContentType, {0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10, 0x57, 0x48, 0x83, 0xec, 0x20, 0x49}},
        {kSetDataAvailable, {0x48, 0x8b, 0xc4, 0x57, 0x41, 0x56, 0x41, 0x57}, 8},
    };
    init.mismatchRva = mismatchedPrologue(modules.executable, exeChecks);
    if (!init.mismatchRva)
        init.mismatchRva = mismatchedPrologue(modules.serviceLink, streamChecks);
    if (init.mismatchRva || !verifyServiceLinkStreamTables(modules.serviceLink)) {
        init.error = ERROR_REVISION_MISMATCH;
        return FALSE;
    }

    modules.createResponse = reinterpret_cast<CreateResponse>(GetProcAddress(
        reinterpret_cast<HMODULE>(modules.serviceLink),
        "?CreateErrorResponse@Dispatcher@ServiceLink@i343@@SA?AV?$shared_ptr@VIInboundResponse@ServiceLink@i343@@@std@@W4RequestState@23@@Z"));
    if (!modules.createResponse) {
        init.error = ERROR_PROC_NOT_FOUND;
        return FALSE;
    }

    const auto& refCount = *reinterpret_cast<const void* const (*)[4]>(modules.serviceLink + kRefCountVtableRva);
    const auto& rawPtr = *reinterpret_cast<const void* const (*)[47]>(modules.serviceLink + kRawPtrBufferVtableRva);
    if (!bindOwnedRefCountTables(refCount, rawPtr)) {
        init.error = ERROR_REVISION_MISMATCH;
        return FALSE;
    }
    inbound = modules;
    return TRUE;
}

struct InboundBody {
    const void* data;
    size_t length;
    const char* contentType;
    size_t contentTypeLen;
};

// Keep the SEH frame free of C++ objects that require unwinding.
bool answerInboundTask(void* out, int requestState, uint16_t status, const InboundBody* body,
    DWORD* outExceptionCode) noexcept {
    if (outExceptionCode) *outExceptionCode = ERROR_SUCCESS;
    void* heapCopy = body ? cloneBodyToProcessHeap(body->data, body->length) : nullptr;
    if (body && !heapCopy) {
        if (outExceptionCode) *outExceptionCode = ERROR_NOT_ENOUGH_MEMORY;
        return false;
    }

    alignas(16) unsigned char options[256]{}, streamOptions[88]{};
    uint64_t response[2]{}, buffer[3]{}, stream[2]{};
    bool optsReady = false, streamOptsReady = false, bufferReady = false;
    bool heapTransferred = false, taskEntered = false, ok = false;
    const auto sl = inbound.serviceLink;

    __try {
        reinterpret_cast<Unary>(inbound.executable + kOptsInit)(options);
        optsReady = true;
        inbound.createResponse(response, requestState);

        if (body) {
            reinterpret_cast<Unary>(sl + kStreamOptsInit)(streamOptions);
            streamOptsReady = true;
            reinterpret_cast<CreateBuffer>(sl + kCreateRawPtrBuffer)(buffer, heapCopy, body->length, streamOptions, 1);
            bufferReady = true;
            heapTransferred = retainOwnedRefCountBody(reinterpret_cast<void*>(buffer[1]),
                reinterpret_cast<void*>(buffer[2]), heapCopy);
            if (!heapTransferred) RaiseException(ERROR_INVALID_DATA, 0, 0, nullptr);

            reinterpret_cast<CreateInputStream>(sl + kCreateInputStream)(buffer, stream);
            auto* object = reinterpret_cast<unsigned char*>(response[0]);
            auto* holder = *reinterpret_cast<uint64_t**>(object + 0x78);
            if (!holder || holder[1] || holder[2] || !stream[0] || !stream[1])
                RaiseException(ERROR_INVALID_DATA, 0, 0, nullptr);

            // The response holder now owns the native istream pair.
            holder[1] = stream[0];
            holder[2] = stream[1];
            stream[0] = stream[1] = 0;
            auto* holderBytes = reinterpret_cast<unsigned char*>(holder);
            *reinterpret_cast<uint16_t*>(holderBytes + 0x58) = 200;
            *reinterpret_cast<uint64_t*>(object + 0x88) = body->length;
            reinterpret_cast<SetContentType>(sl + kSetContentType)(object + 0xB8, body->contentType, body->contentTypeLen);

            // DTMS GET waits on http_msg_base::_m_data_available before reading.
            if (!reinterpret_cast<SetDataAvailable>(sl + kSetDataAvailable)(holderBytes + 0x40,
                static_cast<uint64_t>(body->length))) {
                RaiseException(ERROR_INVALID_DATA, 0, 0, nullptr);
            }
        } else if (status && response[0]) {
            auto* object = reinterpret_cast<unsigned char*>(response[0]);
            auto* holder = *reinterpret_cast<unsigned char**>(object + 0x78);
            if (holder) *reinterpret_cast<uint16_t*>(holder + 0x58) = status;
        }

        // 0xF77610 consumes the response by value (release at 0xF77725).
        taskEntered = true;
        reinterpret_cast<TaskFromResponse>(inbound.executable + kTaskFromResponse)(out, response, options);
        response[0] = response[1] = 0;
        ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        if (outExceptionCode) *outExceptionCode = GetExceptionCode();
        if (taskEntered) TerminateProcess(GetCurrentProcess(), ERROR_INVALID_DATA);
    }

    __try {
        releaseRefCountPair(stream);
        releaseRefCountPair(response);
        if (bufferReady) reinterpret_cast<Unary>(sl + kReleaseRawPtrBuffer)(buffer);
        if (streamOptsReady) reinterpret_cast<Unary>(sl + kStreamOptsFree)(streamOptions);
        if (optsReady) reinterpret_cast<Unary>(inbound.executable + kOptsFree)(options);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        if (outExceptionCode && !*outExceptionCode) *outExceptionCode = GetExceptionCode();
        TerminateProcess(GetCurrentProcess(), ERROR_INVALID_DATA);
    }

    if (!heapTransferred) freeProcessHeapBody(heapCopy);
    return ok;
}

} // namespace

bool verifyServiceLinkStreamTables(uintptr_t serviceLink) noexcept {
    if (!serviceLink) return false;
    const auto* refCount = reinterpret_cast<const uintptr_t*>(serviceLink + kRefCountVtableRva);
    const auto* rawPtr = reinterpret_cast<const uintptr_t*>(serviceLink + kRawPtrBufferVtableRva);
    return refCount[0] == serviceLink + 0x42E90 &&
        refCount[1] == serviceLink + 0x09D20 &&
        refCount[2] == serviceLink + 0x0A060 &&
        refCount[3] == serviceLink + 0x17DF0 &&
        rawPtr[0] == serviceLink + 0x397D0 &&
        rawPtr[1] == serviceLink + 0x5A490 &&
        rawPtr[20] == serviceLink + 0x597E0 &&
        rawPtr[40] == serviceLink + 0x38A30 &&
        rawPtr[46] == serviceLink + 0x5E000;
}

bool bindOwnedRefCountTables(const void* const (&refCount)[4], const void* const (&rawPtr)[47]) noexcept {
    if (!refCount[0]) return false;
    AcquireSRWLockExclusive(&tableGate);
    if (!nativeRefCountVtable) {
        memcpy(ownedRefCountVtable, refCount, sizeof(ownedRefCountVtable));
        originalRefCountDestroy = reinterpret_cast<RefCountAction>(refCount[0]);
        ownedRefCountVtable[0] = reinterpret_cast<const void*>(&destroyOwnedRefCount);
        nativeRefCountVtable = refCount;
        nativeRawPtrVtable = rawPtr;
    }
    const bool sameTables = nativeRefCountVtable == refCount && nativeRawPtrVtable == rawPtr;
    ReleaseSRWLockExclusive(&tableGate);
    return sameTables;
}

bool retainOwnedRefCountBody(void* impl, void* ctrl, void* heapBlock) noexcept {
    AcquireSRWLockShared(&tableGate);
    const auto* refCount = nativeRefCountVtable;
    const auto* rawPtr = nativeRawPtrVtable;
    ReleaseSRWLockShared(&tableGate);
    if (!impl || !ctrl || !refCount ||
        *static_cast<const void* const* const*>(impl) != rawPtr ||
        *static_cast<const void* const* const*>(ctrl) != refCount ||
        *reinterpret_cast<void* const*>(static_cast<const char*>(ctrl) + 0x10) != impl) return false;
    if (!globalOwnedBodyVault().retain(ctrl, heapBlock)) return false;

    // The control block is still private to the buffer constructor.
    __try {
        *static_cast<const void***>(ctrl) = ownedRefCountVtable;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        globalOwnedBodyVault().take(ctrl);
        return false;
    }
    return true;
}

DWORD initializeInboundTasks(uintptr_t exeModuleBase, uintptr_t serviceLinkBase,
    uintptr_t* outMismatchRva) noexcept {
    InboundTaskInit init{{exeModuleBase, serviceLinkBase, nullptr}, ERROR_SUCCESS, 0};
    const BOOL initialized = InitOnceExecuteOnce(&inboundTaskInit, bindInboundTasks, &init, nullptr);
    if (outMismatchRva) *outMismatchRva = init.mismatchRva;
    if (!initialized) return init.error ? init.error : GetLastError();
    return inbound.executable == exeModuleBase && inbound.serviceLink == serviceLinkBase
        ? ERROR_SUCCESS : ERROR_REVISION_MISMATCH;
}

void releaseRefCountPair(uint64_t pair[2]) noexcept {
    auto* ctrl = reinterpret_cast<void*>(pair[1]);
    pair[0] = pair[1] = 0;
    if (!ctrl) return;
    auto* refs = static_cast<volatile LONG*>(ctrl);
    const auto* table = *static_cast<const void* const* const*>(ctrl);
    if (InterlockedDecrement(refs + 2) == 0) {
        reinterpret_cast<RefCountAction>(table[0])(ctrl);
        if (InterlockedDecrement(refs + 3) == 0)
            reinterpret_cast<RefCountAction>(table[1])(ctrl);
    }
}

bool answerInboundStatusTask(void* outTask, int requestState, uint16_t httpStatus,
    DWORD* outExceptionCode) noexcept {
    return answerInboundTask(outTask, requestState, httpStatus, nullptr, outExceptionCode);
}

bool answerInboundBodyTask(void* outTask, const void* data, size_t length,
    const char* contentType, size_t contentTypeLen, DWORD* outExceptionCode) noexcept {
    const InboundBody body{data, length, contentType, contentTypeLen};
    return answerInboundTask(outTask, 0, 200, &body, outExceptionCode);
}

void* cloneBodyToProcessHeap(const void* data, size_t length) noexcept {
    if (length && !data) return nullptr;
    void* copy = HeapAlloc(GetProcessHeap(), 0, length ? length : 1);
    if (!copy) return nullptr;
    if (length)
        memcpy(copy, data, length);
    else
        *static_cast<uint8_t*>(copy) = 0;
    return copy;
}

void freeProcessHeapBody(void* block) noexcept {
    if (block) HeapFree(GetProcessHeap(), 0, block);
}

bool OwnedStreamBodyVault::retain(void* ctrl, void* heapBlock) noexcept {
    if (!ctrl || !heapBlock) return false;
    AcquireSRWLockExclusive(&gate_);
    bool inserted = false;
    try {
        inserted = blocks_.emplace(ctrl, heapBlock).second;
    } catch (...) {
        inserted = false;
    }
    ReleaseSRWLockExclusive(&gate_);
    return inserted;
}

void* OwnedStreamBodyVault::take(void* ctrl) noexcept {
    if (!ctrl) return nullptr;
    void* block = nullptr;
    AcquireSRWLockExclusive(&gate_);
    const auto it = blocks_.find(ctrl);
    if (it != blocks_.end()) {
        block = it->second;
        blocks_.erase(it);
    }
    ReleaseSRWLockExclusive(&gate_);
    return block;
}

bool OwnedStreamBodyVault::release(void* ctrl) noexcept {
    void* block = take(ctrl);
    if (!block) return false;
    freeProcessHeapBody(block);
    return true;
}

size_t OwnedStreamBodyVault::activeCount() const noexcept {
    AcquireSRWLockShared(&gate_);
    const size_t count = blocks_.size();
    ReleaseSRWLockShared(&gate_);
    return count;
}

OwnedStreamBodyVault& globalOwnedBodyVault() noexcept {
    static OwnedStreamBodyVault vault;
    return vault;
}

} // namespace dsprobe

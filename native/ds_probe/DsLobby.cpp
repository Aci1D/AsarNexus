// DS-L: the LocalDS side of the local lobby service.
//
// Hooks the executable's request entry (0xFAAF50) and the separate GET entry
// (0x21FF780, used by SessionDetails) and records each request: path,
// host, protocol, method, thread, the call stack and the live GSG session id.
// In answer mode, the local gamesession family is authoritative: state/info
// return completed responses, heartbeat/details use immutable platform bodies.
// Any local failure terminates locally; unrelated requests use the original.
// The native settings consumer retains campaign mode on session refresh.
#include "DsProbe.h"
#include "DsStateEvents.h"
#include "DsStreamBody.h"
#include <intrin.h>
#include <cstdio>
#include <cstring>

namespace dsprobe {
namespace {


constexpr uintptr_t kRequestRva = 0xFAAF50;
constexpr unsigned char kRequestPrologue[20] = {
    0x48, 0x8b, 0xc4, 0x57, 0x48, 0x81, 0xec, 0xe0, 0x00, 0x00, 0x00,
    0x48, 0xc7, 0x44, 0x24, 0x60, 0xfe, 0xff, 0xff, 0xff};
// GameHostState response consumer: reads response vtable slot 0 (RequestState==0).
constexpr uintptr_t kStateResultRva = 0x2215DB0;
constexpr unsigned char kStateResultPrologue[16] = {
    0x4c, 0x89, 0x44, 0x24, 0x18, 0x56, 0x57, 0x41, 0x56, 0x48, 0x81, 0xec, 0xb0, 0x00, 0x00, 0x00};
constexpr uintptr_t kStateSenderBegin = 0x221B900, kStateSenderEnd = 0x221BC77;

using StateResultFn = void*(__fastcall*)(void*, void*, void*, void*);
using RequestFn = void*(__fastcall*)(void*, const void*, uint32_t, uint32_t, void*, void*, void*, void*);
using CStrGetter = const char*(__fastcall*)(const void*);
using EnumGetter = int(__fastcall*)(const void*);
bool answerMode = false;
unsigned char* trampoline{};
unsigned char* getTrampoline{};
unsigned char* stateResultTrampoline{};
using GetRequestFn = void*(*)(void*,uint32_t,uint32_t,void*,void*);
using UriFreeFn = void(*)(void*);
UriFreeFn uriFree{};
char answerPath[256]{};   // comma-separated path fragments answered with success
char refusePath[256]{};   // comma-separated path fragments refused locally (RequestState 2)
volatile LONG64 sequence{};
volatile LONG64 answered{}, refused{}, passed{}, results{}, failed{};
volatile LONG firstConstructionError{};

CStrGetter getPath{}, getHost{};
EnumGetter getProtocol{}, getMethod{};

// Plain C helpers: SEH may not share a frame with C++ unwinding.
void copyString(char* out, size_t capacity, CStrGetter getter, const void* uri) noexcept {
    out[0] = 0;
    __try {
        const char* value = getter ? getter(uri) : nullptr;
        if (value) strncpy_s(out, capacity, value, _TRUNCATE);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        strcpy_s(out, capacity, "<fault>");
    }
}

int readEnum(EnumGetter getter, const void* uri) noexcept {
    __try { return getter ? getter(uri) : -1; } __except (EXCEPTION_EXECUTE_HANDLER) { return -2; }
}

bool pathListed(const char* path, const char* source) noexcept {
    char list[256];
    strcpy_s(list, source);
    char* context{};
    for (char* item = strtok_s(list, ",", &context); item; item = strtok_s(nullptr, ",", &context))
        if (*item && strstr(path, item)) return true;
    return false;
}

void constructionError(DWORD error) noexcept {
    InterlockedCompareExchange(&firstConstructionError,static_cast<LONG>(error),0);
}
void localFailure(void* out, LONG64 sequenceNumber, DWORD error) noexcept {
    constructionError(error);
    InterlockedIncrement64(&failed);
    log("local-construction-failed seq=%lld firstError=%lu", sequenceNumber, InterlockedCompareExchange(&firstConstructionError, 0, 0));
    if (answerInboundStatusTask(out, 2, 0, &error)) return;
    // No valid task can be returned after both construction attempts fail.
    log("local-fatal response construction failed error=%lu", error);
    TerminateProcess(GetCurrentProcess(),ERROR_INVALID_DATA);
}

void* __fastcall requestHook(void* out, const void* uri, uint32_t method, uint32_t user,
                             void* a5, void* a6, void* a7, void* a8) {
    void* frames[16]{};
    const USHORT depth = RtlCaptureStackBackTrace(1, 16, frames, nullptr);
    char stack[16 * 12 + 1]{};
    size_t at = 0;
    bool stateSender = false;
    for (USHORT i = 0; i < depth; i++) {
        const uintptr_t address = reinterpret_cast<uintptr_t>(frames[i]);
        if (address < exeBase || address >= exeBase + asar::profiles::kLocalDsExe.sizeOfImage) continue;
        const uintptr_t rva = address - exeBase;
        if (rva >= kStateSenderBegin && rva < kStateSenderEnd) stateSender = true;
        at += _snprintf_s(stack + at, sizeof(stack) - at, _TRUNCATE, "%s%llx", at ? "," : "", rva);
    }

    char path[256], host[160];
    copyString(path, sizeof(path), getPath, uri);
    copyString(host, sizeof(host), getHost, uri);
    const int protocol = readEnum(getProtocol, uri);
    const int uriMethod = readEnum(getMethod, uri);
    uintptr_t gsg{};
    unsigned char id[16];
    readSession(&gsg, id);

    char expected[128]{};
    const GUID* guid=reinterpret_cast<const GUID*>(id);
    _snprintf_s(expected,sizeof(expected),_TRUNCATE,"/h5localds/gamesessions/%08x-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x/",
        guid->Data1,guid->Data2,guid->Data3,guid->Data4[0],guid->Data4[1],guid->Data4[2],guid->Data4[3],
        guid->Data4[4],guid->Data4[5],guid->Data4[6],guid->Data4[7]);
    const bool local=answerMode && !_strnicmp(path,"/h5localds/gamesessions/",22);
    const bool scoped=local && gsg && !_strnicmp(path,expected,strlen(expected));
    const char* suffix=scoped?path+strlen(expected):"";
    const bool heartbeat=scoped&&!strcmp(suffix,"gamehostheartbeat");
    const bool details=scoped&&!strcmp(suffix,"gamehostsessiondetails");
    const bool bodyRequest=heartbeat||details;
    unsigned char body[kMaximumPlatformBodyBytes];
    size_t bodySize{};
    const bool hasBody = bodyRequest && copyPlatformBody(heartbeat, gsg, id, body, bodySize);
    const bool pathMatch = scoped && (!strcmp(suffix,"gamehoststate")||!strcmp(suffix,"gamehostinfo")) && pathListed(path, answerPath);
    const bool refuse = answerMode && pathListed(path, refusePath);
    const bool answer = answerMode && pathMatch;
    const LONG64 n = InterlockedIncrement64(&sequence);
    log("request seq=%lld tid=%lu method=%u uriMethod=%d user=%u protocol=%d host=%s path=%s "
        "stateSender=%d pathMatch=%d action=%s gsg=%p id=%016llx%016llx stack=%s",
        n, GetCurrentThreadId(), method, uriMethod, user, protocol, host, path,
        stateSender, pathMatch, hasBody ? "body" : local ? (answer ? "answer" : "refuse") : "pass", reinterpret_cast<void*>(gsg),
        _byteswap_uint64(*reinterpret_cast<uint64_t*>(id)),
        _byteswap_uint64(*reinterpret_cast<uint64_t*>(id + 8)), stack);

    DWORD error{};
    if (hasBody) {
        constexpr char contentType[] = "application/x-bond-compact-binary";
        if (answerInboundBodyTask(out, body, bodySize, contentType, sizeof(contentType) - 1, &error)) {
            InterlockedIncrement64(&answered);
            return out;
        }
        localFailure(out, n, error);
        return out;
    }
    if (refuse || (local&&!answer)) {
        if (answerInboundStatusTask(out, 2, 0, &error)) {
            InterlockedIncrement64(&refused);
            log("refused seq=%lld state=2 tid=%lu", n, GetCurrentThreadId());
            return out;
        }
        localFailure(out, n, error);
        return out;
    }
    if (answer) {
        // The URI getter reports PUT as 2. request-hook method is a separate selector.
        if (uriMethod == 2 && a5 && !strcmp(suffix, "gamehoststate")) {
            error = captureStateRequest(gsg, id, a5);
            if (error) {
                localFailure(out, n, error);
                return out;
            }
        }
        if (answerInboundStatusTask(out, 0, 0, &error)) {
            InterlockedIncrement64(&answered);
            log("answered seq=%lld state=0 tid=%lu", n, GetCurrentThreadId());
            return out;
        }
        localFailure(out, n, error);
        return out;
    }
    InterlockedIncrement64(&passed);
    return reinterpret_cast<RequestFn>(trampoline)(out, uri, method, user, a5, a6, a7, a8);
}

void* getRequestHook(void* out,uint32_t method,uint32_t user,void* uri,void* context) {
    char path[256]{};copyString(path,sizeof(path),getPath,uri);
    if(!answerMode||_strnicmp(path,"/h5localds/gamesessions/",22))
        return reinterpret_cast<GetRequestFn>(getTrampoline)(out,method,user,uri,context);
    // The GET helper returns a different task instantiation. First construct the
    // same IInboundResponse task returned by native IOutboundRequest::Send, then
    // use GET's own 0x220DEE0 continuation to convert it. Never return the raw
    // response task as the GET result. The by-value Uri is consumed exactly once.
    uint64_t responseTask[2]{};
    const auto n=InterlockedIncrement64(&sequence);
    requestHook(responseTask,uri,method,user,nullptr,nullptr,nullptr,nullptr);
    __try {
        unsigned char lambda[8]{};
        reinterpret_cast<void*(*)(void*,void*,void*)>(exeBase+0x220DEE0)(responseTask,out,lambda);
        releaseRefCountPair(responseTask);uriFree(uri);
    } __except(EXCEPTION_EXECUTE_HANDLER) {
        constructionError(GetExceptionCode());
        log("local-get-construction-failed seq=%lld firstError=%lu",n,InterlockedCompareExchange(&firstConstructionError,0,0));
        TerminateProcess(GetCurrentProcess(),ERROR_INVALID_DATA);
    }
    log("local-get-converted seq=%lld path=%s",n,path);
    return out;
}

// Reads the same bool the game reads (slot 0 of the response object), then
// continues unchanged. The predicate is a pure read: cmp [resp+0x18],0; sete.
int readResult(void* container) noexcept {
    __try {
        auto response = *reinterpret_cast<void**>(container);
        if (!response) return -1;
        auto slot0 = (*reinterpret_cast<bool(__fastcall***)(void*)>(response))[0];
        return slot0(response) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -2;
    }
}

void* __fastcall stateResultHook(void* a1, void* a2, void* container, void* a4) {
    uintptr_t gsg{};
    unsigned char id[16];
    readSession(&gsg, id);
    InterlockedIncrement64(&results);
    const int success = readResult(container);
    if (success != 1) InterlockedIncrement64(&failed);
    log("state-result success=%d tid=%lu gsg=%p id=%016llx%016llx", success, GetCurrentThreadId(),
        reinterpret_cast<void*>(gsg), _byteswap_uint64(*reinterpret_cast<uint64_t*>(id)),
        _byteswap_uint64(*reinterpret_cast<uint64_t*>(id + 8)));
    return reinterpret_cast<StateResultFn>(stateResultTrampoline)(a1, a2, container, a4);
}

bool resolveServiceLink() noexcept {
    const HMODULE module = GetModuleHandleW(L"ServiceLink_release.dll");
    if (!module) { log("refused: ServiceLink_release.dll not loaded"); return false; }
    uintptr_t mismatchRva{};
    const DWORD error = initializeInboundTasks(exeBase, reinterpret_cast<uintptr_t>(module), &mismatchRva);
    if (error) {
        log("refused: inbound task ABI error=%lu rva=0x%llx", error, static_cast<unsigned long long>(mismatchRva));
        return false;
    }
    getPath = reinterpret_cast<CStrGetter>(GetProcAddress(module, "?GetPath@Uri@ServiceLink@i343@@QEBAPEBDXZ"));
    getHost = reinterpret_cast<CStrGetter>(GetProcAddress(module, "?GetHostname@Uri@ServiceLink@i343@@QEBAPEBDXZ"));
    getProtocol = reinterpret_cast<EnumGetter>(GetProcAddress(module,
        "?GetProtocol@Uri@ServiceLink@i343@@QEBA?AW4OnlineURIProtocol@NetProtocol@3@XZ"));
    getMethod = reinterpret_cast<EnumGetter>(GetProcAddress(module,
        "?GetMethod@Uri@ServiceLink@i343@@QEBA?AW4OnlineURIMethod@NetProtocol@3@XZ"));
    uriFree=reinterpret_cast<UriFreeFn>(GetProcAddress(module,"??1Uri@ServiceLink@i343@@QEAA@XZ"));
    if (!getPath || !getHost || !getProtocol || !getMethod || !uriFree) { log("refused: ServiceLink exports missing"); return false; }
    return true;
}

// 14-byte absolute jump over a verified prologue that has no RIP-relative
// operand and no branch, so the copied bytes replay correctly in the trampoline.
bool detourAt(uintptr_t address, const unsigned char* prologue, size_t length, void* hook, unsigned char** out) noexcept {
    const uintptr_t rva = address;
    auto entry = reinterpret_cast<unsigned char*>(address);
    if (length < 14 || memcmp(entry, prologue, length) != 0) { log("refused: prologue mismatch at 0x%llx", rva); return false; }
    auto stub = static_cast<unsigned char*>(VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    if (!stub) { log("refused: trampoline allocation %lu", GetLastError()); return false; }
    memcpy(stub, prologue, length);
    unsigned char* back = stub + length;
    back[0] = 0xFF; back[1] = 0x25; memset(back + 2, 0, 4);
    *reinterpret_cast<uint64_t*>(back + 6) = reinterpret_cast<uint64_t>(entry + length);
    FlushInstructionCache(GetCurrentProcess(), stub, 64);
    *out = stub;

    unsigned char patch[32];
    memset(patch, 0x90, length);
    patch[0] = 0xFF; patch[1] = 0x25; memset(patch + 2, 0, 4);
    *reinterpret_cast<uint64_t*>(patch + 6) = reinterpret_cast<uint64_t>(hook);
    DWORD old{};
    if (!VirtualProtect(entry, length, PAGE_EXECUTE_READWRITE, &old)) { log("refused: VirtualProtect %lu", GetLastError()); return false; }
    memcpy(entry, patch, length);
    VirtualProtect(entry, length, old, &old);
    FlushInstructionCache(GetCurrentProcess(), entry, length);
    log("installed hook at=0x%llx", rva);
    return true;
}

bool detour(uintptr_t rva, const unsigned char* prologue, size_t length, void* hook, unsigned char** out) noexcept {
    return detourAt(exeBase + rva, prologue, length, hook, out);
}

// Lobby-service reply capture: the executable deserializes reply bodies through
// NetProtocolCpp's exported BondHelpers<T>::DeserializeBondMessage(bond::blob, T*).
// The hooks log the blob bytes and call the original unchanged.
struct Capture { const char* name; const char* symbol; unsigned char prologue[16]; size_t length; unsigned char* original; };
Capture captures[] = {
    {"GameHostHeartbeatResponse",
     "?DeserializeBondMessage@?$BondHelpers@UGameHostHeartbeatResponse@LobbyService@NetProtocol@i343@@UCompactBinaryTraits@34@@NetProtocol@i343@@SA_NVblob@bond@@PEAUGameHostHeartbeatResponse@LobbyService@23@@Z",
     {0x48, 0x8b, 0xc4, 0x48, 0x89, 0x50, 0x10, 0x48, 0x89, 0x48, 0x08, 0x53, 0x56, 0x57}, 14, nullptr},
    {"MatchSettings",
     "?DeserializeBondMessage@?$BondHelpers@UMatchSettings@LobbyService@NetProtocol@i343@@UCompactBinaryTraits@34@@NetProtocol@i343@@SA_NVblob@bond@@PEAUMatchSettings@LobbyService@23@@Z",
     {0x48, 0x8b, 0xc4, 0x48, 0x89, 0x50, 0x10, 0x48, 0x89, 0x48, 0x08, 0x56, 0x57, 0x41, 0x54}, 15, nullptr},
};
using DeserializeFn = bool (*)(void* blob, void* target);

void logBlob(const char* name, const void* blob) noexcept {
    __try {
        // Native DS NetProtocolCpp+0x9552CD/+0x9552D7 reads these exact
        // data/length offsets; the leading pair owns the backing storage.
        const auto* fields = static_cast<const uint8_t*>(blob);
        const auto* data = *reinterpret_cast<const uint8_t* const*>(fields+16);
        const uint32_t length = *reinterpret_cast<const uint32_t*>(fields + 24);
        char hex[2 * 1024 + 1]{};
        const uint32_t shown = length < 1024 ? length : 1024;
        for (uint32_t i = 0; data && i < shown; i++) _snprintf_s(hex + 2 * i, 3, _TRUNCATE, "%02x", data[i]);
        log("reply-body type=%s length=%u tid=%lu hex=%s", name, length, GetCurrentThreadId(), hex);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        log("reply-body type=%s unreadable", name);
    }
}

bool heartbeatReply(void* blob, void* target) {
    logBlob(captures[0].name, blob);
    const bool ok = reinterpret_cast<DeserializeFn>(captures[0].original)(blob, target);
    platformParsed(true,ok,blob,target);
    log("reply-parsed type=%s ok=%d", captures[0].name, ok);
    return ok;
}

bool matchSettingsReply(void* blob, void* target) {
    logBlob(captures[1].name, blob);
    const bool ok = reinterpret_cast<DeserializeFn>(captures[1].original)(blob, target);
    platformParsed(false,ok,blob,target);
    log("reply-parsed type=%s ok=%d", captures[1].name, ok);
    return ok;
}

// Heartbeat reply continuations: 0x2216950 parses a body; 0x2216520 and
// 0x2216700 are its sibling handlers. Observed only, to see which one runs.
struct ReplyHandler { const char* name; uintptr_t rva; unsigned char prologue[19]; size_t length; unsigned char* original; };
ReplyHandler replyHandlers[] = {
    {"heartbeat-a", 0x2216520, {0x48, 0x8b, 0xc4, 0x57, 0x48, 0x81, 0xec, 0xb0, 0x00, 0x00, 0x00, 0x48, 0xc7, 0x40, 0x90, 0xfe, 0xff, 0xff, 0xff}, 19, nullptr},
    {"heartbeat-b", 0x2216700, {0x48, 0x8b, 0xc4, 0x57, 0x48, 0x81, 0xec, 0x80, 0x00, 0x00, 0x00, 0x48, 0xc7, 0x40, 0xa0, 0xfe, 0xff, 0xff, 0xff}, 19, nullptr},
    {"heartbeat-parse", 0x2216950, {0x40, 0x53, 0x56, 0x57, 0x41, 0x56, 0x41, 0x57, 0x48, 0x81, 0xec, 0x90, 0x01, 0x00, 0x00}, 15, nullptr},
};
using HandlerFn = void* (*)(void*, void*, void*, void*);
unsigned char* rosterConsumerOriginal{};
unsigned char* settingsConsumerOriginal{};
void settingsConsumerHook(void* gsg,void* settings) {
    reinterpret_cast<void(*)(void*,void*)>(settingsConsumerOriginal)(gsg,settings);
    if (answerMode && gsg)
        *reinterpret_cast<uint32_t*>(static_cast<unsigned char*>(gsg) + 0x78 + 0x1438) = 1;
    platformSettingsConsumed(reinterpret_cast<uintptr_t>(gsg));
}
void* rosterConsumerHook(void* gsg,void* response,void* c,void* d) {
    auto* result=reinterpret_cast<HandlerFn>(rosterConsumerOriginal)(gsg,response,c,d);
    platformRosterConsumed(reinterpret_cast<uintptr_t>(gsg));
    return result;
}
template <size_t I>
void* replyHandlerHook(void* a, void* b, void* c, void* d) {
    log("reply-handler %s tid=%lu", replyHandlers[I].name, GetCurrentThreadId());
    return reinterpret_cast<HandlerFn>(replyHandlers[I].original)(a, b, c, d);
}

void installReplyHandlers() noexcept {
    void* hooks[] = {reinterpret_cast<void*>(&replyHandlerHook<0>), reinterpret_cast<void*>(&replyHandlerHook<1>),
                     reinterpret_cast<void*>(&replyHandlerHook<2>)};
    for (size_t i = 0; i < 3; i++)
        if (!detour(replyHandlers[i].rva, replyHandlers[i].prologue, replyHandlers[i].length, hooks[i], &replyHandlers[i].original))
            log("reply handler observer not installed name=%s", replyHandlers[i].name);
}

void installCaptures() noexcept {
    constexpr unsigned char settingsPrologue[]={0x40,0x55,0x56,0x57,0x41,0x54,0x41,0x55,0x41,0x56,0x41,0x57,
        0x48,0x8d,0x6c,0x24,0xd0,0x48,0x81,0xec,0x30,0x01,0x00,0x00};
    if(!detour(0x221B030,settingsPrologue,sizeof(settingsPrologue),reinterpret_cast<void*>(&settingsConsumerHook),&settingsConsumerOriginal))
        log("settings consumer observer not installed");
    constexpr unsigned char rosterPrologue[]={0x4c,0x8b,0xdc,0x56,0x57,0x41,0x56,0x48,0x83,0xec,0x60,
        0x49,0xc7,0x43,0xb8,0xfe,0xff,0xff,0xff};
    if(!detour(0x221ACB0,rosterPrologue,sizeof(rosterPrologue),reinterpret_cast<void*>(&rosterConsumerHook),&rosterConsumerOriginal))
        log("roster consumer observer not installed");
    installReplyHandlers();
    const HMODULE module = GetModuleHandleW(L"NetProtocolCpp_release.dll");
    if (!module || !stampMatches(reinterpret_cast<uintptr_t>(module), asar::profiles::kLocalDsNetProtocol)) { log("capture refused: NetProtocolCpp stamp"); return; }
    void* hooks[] = {reinterpret_cast<void*>(&heartbeatReply), reinterpret_cast<void*>(&matchSettingsReply)};
    for (size_t i = 0; i < 2; i++) {
        const auto address = reinterpret_cast<uintptr_t>(GetProcAddress(module, captures[i].symbol));
        if (!address || !detourAt(address, captures[i].prologue, captures[i].length, hooks[i], &captures[i].original))
            log("capture not installed type=%s", captures[i].name);
    }
}

bool install() noexcept {
    if (!resolveServiceLink()) return false;
    constexpr unsigned char getBytes[]={0x40,0x55,0x53,0x56,0x57,0x41,0x54,0x41,0x56,0x41,0x57,
        0x48,0x8d,0xac,0x24,0x20,0xff,0xff,0xff,0x48,0x81,0xec,0xe0,0x01,0x00,0x00};
    constexpr unsigned char convertBytes[]={0x48,0x8b,0xc4,0x57,0x48,0x81,0xec,0xc0,0x00,0x00,0x00,
        0x48,0xc7,0x44,0x24,0x28,0xfe,0xff,0xff,0xff};
    struct { uintptr_t rva; const unsigned char* bytes; size_t length; } checks[] = {
        {0x21FF780,getBytes,sizeof(getBytes)},
        {0x220DEE0,convertBytes,sizeof(convertBytes)},
    };
    for (const auto& check : checks)
        if (memcmp(reinterpret_cast<const void*>(exeBase + check.rva), check.bytes, check.length) != 0) {
            log("refused: executable helper prologue mismatch at 0x%llx", check.rva);
            return false;
        }
    if (!detour(0x21FF780,getBytes,sizeof(getBytes),&getRequestHook,&getTrampoline)) return false;
    if (!detour(kRequestRva, kRequestPrologue, sizeof(kRequestPrologue), &requestHook, &trampoline)) return false;
    installCaptures();
    if (!detour(kStateResultRva, kStateResultPrologue, sizeof(kStateResultPrologue), &stateResultHook, &stateResultTrampoline))
        log("state-result observer not installed; request hook stays");
    return true;
}

} // namespace

void lobbyCounts(uint64_t* a, uint64_t* r, uint64_t* p, uint64_t* s, uint64_t* f) noexcept {
    *a = InterlockedCompareExchange64(&answered, 0, 0);
    *r = InterlockedCompareExchange64(&refused, 0, 0);
    *p = InterlockedCompareExchange64(&passed, 0, 0);
    *s = InterlockedCompareExchange64(&results, 0, 0);
    *f = InterlockedCompareExchange64(&failed, 0, 0);
}
bool installLobby(bool answer) noexcept {
    answerMode = answer;
    if (answer && !installStateEvents()) return false;
    if (!GetEnvironmentVariableA("ASARNEXUS_DSL_ANSWER_PATH", answerPath, sizeof(answerPath)))
        strcpy_s(answerPath, "/gamehoststate,/gamehostinfo");
    // Without a published body, heartbeat fails locally. With a valid frozen
    // body it is answered before this fallback is considered.
    if (!GetEnvironmentVariableA("ASARNEXUS_DSL_REFUSE_PATH", refusePath, sizeof(refusePath)))
        strcpy_s(refusePath, "/gamehostheartbeat");
    log("lobby module mode=%s answerPath=%s refusePath=%s", answer ? "answer" : "observe", answerPath, refusePath);
    return install();
}

} // namespace dsprobe

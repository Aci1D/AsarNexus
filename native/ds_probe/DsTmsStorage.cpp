// DS-L Title Managed Storage (TMS) hooks for Halo 5 LocalDS.
// Intercepts only /h5localds/tms/... requests originating from halo5server.exe:
//   - XboxLive_TitleManagedStorageFile URI providers (0x20D0C20 PUT, 0x20C9F40 GET)
//   - ServerPutTitleStorageFileInternal chunk sender (0xF7EA00, <= 4 MiB chunks)
//   - ServerGetTitleStorageFile downloader (0xF7B500)
// Forwards chunked payloads over the DTMS named pipe and returns real ServiceLink
// IInboundResponse / Uri tasks so LocalDS natively drives #84 SaveGame or 404.
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include "DsProbe.h"
#include "DsTmsStorage.h"
#include "DsStreamBody.h"
#include <cstring>
#include <vector>

namespace dsprobe::tms::hooks {
namespace {

constexpr uintptr_t kStrTidyRva = 0x606EB0;
constexpr uintptr_t kUnwrapUriTaskRva = 0xF81720;

constexpr uintptr_t kTaskFromUriRva = 0xD58F0;

constexpr uintptr_t kUriPutTmsRva = 0x20D0C20;
constexpr uintptr_t kUriGetTmsRva = 0x20C9F40;
constexpr uintptr_t kPutChunkRva = 0xF7EA00;
constexpr uintptr_t kGetFileRva = 0xF7B500;

using Unary = void* (__fastcall*)(void*);
using StrTidyFn = void(__fastcall*)(void*);
using TextSetter = void(__fastcall*)(void*, const char*);
using IntSetter = void(__fastcall*)(void*, int);
using TaskFromUriFn = void* (__fastcall*)(void*, void*, void*);
using CStrGetter = const char* (__fastcall*)(const void*);
using PutChunkFn = void* (__fastcall*)(void*, void*, void*, void*, void*, uint32_t, uint32_t);
using GetFileFn = void* (__fastcall*)(void*, void*, void*);

uintptr_t slBase{};
unsigned char* putChunkTrampoline{};
unsigned char* getFileTrampoline{};
unsigned char* uriPutTrampoline{};
unsigned char* uriGetTrampoline{};

StrTidyFn strTidy{};
CStrGetter getPath{};
Unary uriFree{};

void copyPath(char* out, size_t capacity, const void* uri) noexcept {
    out[0] = '\0';
    __try {
        const char* val = getPath ? getPath(uri) : nullptr;
        if (val) strncpy_s(out, capacity, val, _TRUNCATE);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        out[0] = '\0';
    }
}

bool readSharedBufferPair(const void* pairPtr, const uint8_t** outData, uint64_t ref[2]) noexcept {
    *outData = nullptr;
    ref[0] = ref[1] = 0;
    __try {
        const auto* p = static_cast<const uint64_t*>(pairPtr);
        ref[0] = p[0];
        ref[1] = p[1];
        *outData = reinterpret_cast<const uint8_t*>(p[0]);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool unwrapUriTask(void* uriTask, void* tempUri) noexcept {
    __try {
        reinterpret_cast<void* (__fastcall*)(void*, void*)>(exeBase + kUnwrapUriTaskRva)(uriTask, tempUri);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void buildUriTask(void* outTask, uint64_t xuid, const char* filename, int method) noexcept {
    alignas(16) unsigned char uri[384]{}, options[256]{};
    char path[512]{};
    if (!buildLocalTmsUriPath(xuid, filename, path, sizeof(path))) {
        log("tms-uri invalid filename=%s", filename ? filename : "<null>");
        strncpy_s(path, sizeof(path), "/h5localds/tms/invalid", _TRUNCATE);
    }
    reinterpret_cast<Unary>(exeBase + 0x2B31F20)(uri);
    reinterpret_cast<TextSetter>(exeBase + 0x2B31F44)(uri, "127.0.0.1");
    reinterpret_cast<IntSetter>(exeBase + 0x2B31F56)(uri, 0);
    reinterpret_cast<IntSetter>(exeBase + 0x2B31F5C)(uri, 80);
    reinterpret_cast<TextSetter>(exeBase + 0x2B31F62)(uri, path);
    reinterpret_cast<IntSetter>(exeBase + 0x2B31F68)(uri, 0);
    reinterpret_cast<IntSetter>(exeBase + 0x2B31FCE)(uri, method);

    reinterpret_cast<Unary>(slBase + 0x16FC0)(options);
    reinterpret_cast<TaskFromUriFn>(slBase + kTaskFromUriRva)(outTask, uri, options);
    reinterpret_cast<Unary>(slBase + 0x16E60)(options);
    log("tms-uri source=local method=%d path=%s", method, path);
}

void* __fastcall uriPutHook(void*, void* outTask, uint64_t xuid, void* filenameStdStr) {
    char filename[256]{};
    readMsvcStdString(filenameStdStr, filename, sizeof(filename));
    strTidy(filenameStdStr);
    buildUriTask(outTask, xuid, filename, 2);
    return outTask;
}

void* __fastcall uriGetHook(void*, void* outTask, uint64_t xuid, void* filenameStdStr) {
    char filename[256]{};
    readMsvcStdString(filenameStdStr, filename, sizeof(filename));
    strTidy(filenameStdStr);
    buildUriTask(outTask, xuid, filename, 0);
    return outTask;
}

void cleanupPutByValueParams(void* uri, void* queryStr, void* tokenStr, uint64_t pair[2]) noexcept {
    __try {
        uriFree(uri);
        strTidy(queryStr);
        strTidy(tokenStr);
        releaseRefCountPair(pair);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        log("tms-put cleanup fault");
    }
}

void* __fastcall putChunkHook(
    void* out,
    void* uri,
    void* queryStr,
    void* tokenStr,
    void* dataPairPtr,
    uint32_t remainingBytes,
    uint32_t offset) {
    char path[512]{};
    copyPath(path, sizeof(path), uri);
    if (!isLocalTmsPath(path))
        return reinterpret_cast<PutChunkFn>(putChunkTrampoline)(
            out, uri, queryStr, tokenStr, dataPairPtr, remainingBytes, offset);

    char query[2048]{}, token[kDtmsMaxTokenBytes + 1]{};
    size_t queryLen = 0, tokenLen = 0;
    readMsvcStdString(queryStr, query, sizeof(query), &queryLen);
    readMsvcStdString(tokenStr, token, sizeof(token), &tokenLen);

    const uint8_t* bufferBase = nullptr;
    uint64_t pairCopy[2]{};
    readSharedBufferPair(dataPairPtr, &bufferBase, pairCopy);
    wchar_t pipeName[160]{};
    std::vector<uint8_t> respBody;
    uint16_t status = 503;
    if (buildPipeNameForCurrentProcess(pipeName, std::size(pipeName))) {
        status = putSaveChunks(pipeName, path, {query, queryLen}, {token, tokenLen},
            bufferBase, remainingBytes, offset, respBody,
            [](const char* chunkPath, uint32_t chunkOffset, uint32_t length, bool finalBlock, bool ok,
                const DtmsResponseHeader& response) noexcept {
                log("tms-put path=%s offset=%u chunk=%u final=%d rpcOk=%d status=%u rev=%llu",
                    chunkPath, chunkOffset, length, finalBlock ? 1 : 0, ok ? 1 : 0,
                    static_cast<unsigned>(response.httpStatus), static_cast<unsigned long long>(response.saveRevision));
            });
    }

    cleanupPutByValueParams(uri, queryStr, tokenStr, pairCopy);

    DWORD constructionError{};
    if (status == 200) {
        constexpr char ct[] = "application/json";
        if (answerInboundBodyTask(out, respBody.empty() ? "{}" : reinterpret_cast<const char*>(respBody.data()),
                respBody.empty() ? 2 : respBody.size(), ct, sizeof(ct) - 1, &constructionError))
            return out;
        status = 500;
    }

    log("tms-put-failed path=%s offset=%u remaining=%u status=%u constructionError=%lu",
        path, offset, remainingBytes, static_cast<unsigned>(status), constructionError);
    if (!answerInboundStatusTask(out, 2, status))
        TerminateProcess(GetCurrentProcess(), ERROR_INVALID_DATA);
    return out;
}

void* __fastcall getFileHook(void* a1, void* out, void* uriTask) {
    alignas(16) unsigned char tempUri[384]{};
    if (!unwrapUriTask(uriTask, tempUri))
        return reinterpret_cast<GetFileFn>(getFileTrampoline)(a1, out, uriTask);

    char path[512]{};
    copyPath(path, sizeof(path), tempUri);
    uriFree(tempUri);
    if (!isLocalTmsPath(path))
        return reinterpret_cast<GetFileFn>(getFileTrampoline)(a1, out, uriTask);

    wchar_t pipeName[160]{};
    std::vector<uint8_t> reqFrame, respBody;
    DtmsResponseHeader respHdr{};
    const bool rpcOk =
        buildPipeNameForCurrentProcess(pipeName, std::size(pipeName)) &&
        encodeDtmsRequestFrame(
            kDtmsOpGetFile, 0, 0, 0, path, strlen(path), nullptr, 0, nullptr, 0, nullptr, 0, &reqFrame) &&
        pipeRoundtrip(pipeName, reqFrame, &respHdr, &respBody);

    DWORD constructionError{};
    if (rpcOk && respHdr.httpStatus == 200 && !respBody.empty()) {
        constexpr char ct[] = "application/binary";
        if (answerInboundBodyTask(out, respBody.data(), respBody.size(), ct, sizeof(ct) - 1, &constructionError)) {
            log("tms-get path=%s status=200 bytes=%zu rev=%llu",
                path, respBody.size(), static_cast<unsigned long long>(respHdr.saveRevision));
            return out;
        }
    }

    const uint16_t errStatus = getFileErrorStatus(rpcOk, respHdr.httpStatus);
    log("tms-get-miss path=%s rpcOk=%d status=%u constructionError=%lu",
        path, rpcOk ? 1 : 0, static_cast<unsigned>(errStatus), constructionError);
    if (!answerInboundStatusTask(out, 2, errStatus))
        TerminateProcess(GetCurrentProcess(), ERROR_INVALID_DATA);
    return out;
}

bool detourAt(uintptr_t rva, const unsigned char* prologue, size_t length, void* hook, unsigned char** out) noexcept {
    auto* entry = reinterpret_cast<unsigned char*>(exeBase + rva);
    if (length < 14 || memcmp(entry, prologue, length) != 0) {
        log("tms refused: prologue mismatch at 0x%llx", static_cast<unsigned long long>(rva));
        return false;
    }
    auto* stub = static_cast<unsigned char*>(VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE));
    if (!stub) return false;
    memcpy(stub, prologue, length);
    unsigned char* back = stub + length;
    back[0] = 0xFF; back[1] = 0x25; memset(back + 2, 0, 4);
    *reinterpret_cast<uint64_t*>(back + 6) = reinterpret_cast<uint64_t>(entry + length);
    FlushInstructionCache(GetCurrentProcess(), stub, 64);
    *out = stub;

    unsigned char patch[32]{};
    memset(patch, 0x90, length);
    patch[0] = 0xFF; patch[1] = 0x25; memset(patch + 2, 0, 4);
    *reinterpret_cast<uint64_t*>(patch + 6) = reinterpret_cast<uint64_t>(hook);
    DWORD old{};
    if (!VirtualProtect(entry, length, PAGE_EXECUTE_READWRITE, &old)) return false;
    memcpy(entry, patch, length);
    VirtualProtect(entry, length, old, &old);
    FlushInstructionCache(GetCurrentProcess(), entry, length);
    return true;
}

} // namespace
} // namespace dsprobe::tms::hooks

namespace dsprobe {

bool installTmsStorage() noexcept {
    using namespace dsprobe::tms::hooks;
    const HMODULE sl = GetModuleHandleW(L"ServiceLink_release.dll");
    if (!sl) { log("tms refused: ServiceLink_release.dll not loaded"); return false; }
    slBase = reinterpret_cast<uintptr_t>(sl);
    uintptr_t mismatchRva{};
    const DWORD error = initializeInboundTasks(exeBase, slBase, &mismatchRva);
    if (error) {
        log("tms refused: inbound task ABI error=%lu rva=0x%llx", error, static_cast<unsigned long long>(mismatchRva));
        return false;
    }

    getPath = reinterpret_cast<CStrGetter>(GetProcAddress(sl, "?GetPath@Uri@ServiceLink@i343@@QEBAPEBDXZ"));
    uriFree = reinterpret_cast<Unary>(GetProcAddress(sl, "??1Uri@ServiceLink@i343@@QEAA@XZ"));
    if (!getPath || !uriFree) { log("tms refused: ServiceLink exports missing"); return false; }

    constexpr unsigned char kPutChunkBytes[21] = {
        0x40, 0x55, 0x53, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
        0x48, 0x8d, 0xac, 0x24, 0x08, 0xfe, 0xff, 0xff};
    constexpr unsigned char kGetFileBytes[24] = {
        0x40, 0x56, 0x57, 0x41, 0x56, 0x48, 0x81, 0xec, 0xa0, 0x04, 0x00, 0x00,
        0x48, 0xc7, 0x84, 0x24, 0xb0, 0x00, 0x00, 0x00, 0xfe, 0xff, 0xff, 0xff};
    constexpr unsigned char kUriEntryBytes[20] = {
        0x40, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
        0x48, 0x8d, 0xac, 0x24, 0x10, 0xff, 0xff, 0xff};
    constexpr unsigned char kStrTidyBytes[16] = {
        0x40, 0x53, 0x48, 0x83, 0xec, 0x20, 0x48, 0x8b, 0x51, 0x18, 0x48, 0x8b, 0xd9, 0x48, 0x83, 0xfa};
    constexpr unsigned char kUnwrapBytes[10] = {
        0x48, 0x89, 0x5c, 0x24, 0x18, 0x57, 0x48, 0x83, 0xec, 0x70};

    if (!bytesMatch(kStrTidyRva, kStrTidyBytes, sizeof(kStrTidyBytes)) ||
        !bytesMatch(kUnwrapUriTaskRva, kUnwrapBytes, sizeof(kUnwrapBytes))) {
        log("tms refused: helper signature mismatch");
        return false;
    }

    constexpr unsigned char kTaskFromUriBytes[]{0x48, 0x89, 0x54, 0x24, 0x10, 0x48, 0x89, 0x4c};
    if (memcmp(reinterpret_cast<const void*>(slBase + kTaskFromUriRva), kTaskFromUriBytes, sizeof(kTaskFromUriBytes))) {
        log("tms refused: ServiceLink URI task helper mismatch at 0x%llx", static_cast<unsigned long long>(kTaskFromUriRva));
        return false;
    }

    strTidy = reinterpret_cast<StrTidyFn>(exeBase + kStrTidyRva);

    if (!detourAt(kUriPutTmsRva, kUriEntryBytes, sizeof(kUriEntryBytes), reinterpret_cast<void*>(&uriPutHook), &uriPutTrampoline) ||
        !detourAt(kUriGetTmsRva, kUriEntryBytes, sizeof(kUriEntryBytes), reinterpret_cast<void*>(&uriGetHook), &uriGetTrampoline) ||
        !detourAt(kPutChunkRva, kPutChunkBytes, sizeof(kPutChunkBytes), reinterpret_cast<void*>(&putChunkHook), &putChunkTrampoline) ||
        !detourAt(kGetFileRva, kGetFileBytes, sizeof(kGetFileBytes), reinterpret_cast<void*>(&getFileHook), &getFileTrampoline)) {
        log("tms refused: detour installation failed");
        return false;
    }

    log("tms storage module installed");
    return true;
}

} // namespace dsprobe

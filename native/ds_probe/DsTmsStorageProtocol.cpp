#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include "DsTmsStorage.h"
#include <cstdio>
#include <cstring>

namespace dsprobe::tms {
namespace {

constexpr const char kServerScid[] = "1370999b-fca2-4c53-8ec5-73493bcb67e5";
constexpr const char kTmsPrefix[] = "/h5localds/tms/";
constexpr size_t kTmsPrefixLen = sizeof(kTmsPrefix) - 1;
constexpr DWORD kRoundtripTimeoutMs = 15000;

bool isValidFilenameFragment(const char* filename) noexcept {
    if (!filename || !filename[0]) return false;
    if (filename[0] == '/') return false;
    if (strstr(filename, "..") != nullptr) return false;
    for (const char* p = filename; *p; ++p) {
        if (*p == '\\' || *p == ':' || *p == '?' || *p == '#') return false;
    }
    return true;
}

bool readStdStringRaw(const void* stdStrPtr, char* out, size_t capacity, size_t* outLen) noexcept {
    out[0] = '\0';
    if (outLen) *outLen = 0;
    if (!stdStrPtr || capacity == 0) return false;
    __try {
        const auto* base = static_cast<const unsigned char*>(stdStrPtr);
        const size_t len = *reinterpret_cast<const size_t*>(base + 16);
        const size_t cap = *reinterpret_cast<const size_t*>(base + 24);
        if (len > cap || len > 65536) return false;
        const char* src = cap >= 16
            ? *reinterpret_cast<const char* const*>(base)
            : reinterpret_cast<const char*>(base);
        if (len > 0 && !src) return false;
        const size_t toCopy = len < capacity ? len : (capacity - 1);
        if (toCopy > 0) memcpy(out, src, toCopy);
        out[toCopy] = '\0';
        if (outLen) *outLen = toCopy;
        return len < capacity;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        out[0] = '\0';
        if (outLen) *outLen = 0;
        return false;
    }
}

DWORD remainingTime(ULONGLONG deadline) noexcept {
    const auto now = GetTickCount64();
    return now < deadline ? static_cast<DWORD>(deadline - now) : 0;
}

bool transferExact(HANDLE pipe, HANDLE event, const void* data, size_t bytes, bool write,
                   ULONGLONG deadline) noexcept {
    size_t offset = 0;
    while (offset < bytes) {
        if (!remainingTime(deadline) || !ResetEvent(event)) return false;
        const DWORD chunk = static_cast<DWORD>(
            (bytes - offset) > kDtmsMaxChunkBytes ? kDtmsMaxChunkBytes : (bytes - offset));
        const auto* buffer = static_cast<const uint8_t*>(data) + offset;
        OVERLAPPED ov{};
        ov.hEvent = event;
        DWORD transferred{};
        BOOL ok = write ? WriteFile(pipe, buffer, chunk, &transferred, &ov)
                        : ReadFile(pipe, const_cast<uint8_t*>(buffer), chunk, &transferred, &ov);
        if (!ok && GetLastError() == ERROR_IO_PENDING) {
            if (WaitForSingleObject(event, remainingTime(deadline)) != WAIT_OBJECT_0) {
                CancelIoEx(pipe, &ov);
                // The buffer and OVERLAPPED must outlive cancellation completion.
                GetOverlappedResult(pipe, &ov, &transferred, TRUE);
                return false;
            }
            ok = GetOverlappedResult(pipe, &ov, &transferred, FALSE);
        }
        if (!ok || !transferred) return false;
        offset += transferred;
    }
    return true;
}

HANDLE openPipeWithRetry(const wchar_t* pipeName, ULONGLONG deadline) noexcept {
    for (int attempt = 0; attempt < 20 && remainingTime(deadline); ++attempt) {
        HANDLE h = CreateFileW(
            pipeName,
            GENERIC_READ | GENERIC_WRITE,
            0,
            nullptr,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            nullptr);
        if (h != INVALID_HANDLE_VALUE)
            return h;
        const DWORD err = GetLastError();
        if (err == ERROR_PIPE_BUSY || err == ERROR_FILE_NOT_FOUND) {
            const auto remaining = remainingTime(deadline);
            if (!remaining) break;
            WaitNamedPipeW(pipeName, remaining < 100 ? remaining : 100);
            const auto retryDelay = remainingTime(deadline);
            if (retryDelay) Sleep(retryDelay < 10 ? retryDelay : 10);
            continue;
        }
        return INVALID_HANDLE_VALUE;
    }
    return INVALID_HANDLE_VALUE;
}

} // namespace

bool isLocalTmsPath(const char* path) noexcept {
    return path && _strnicmp(path, kTmsPrefix, kTmsPrefixLen) == 0;
}

bool buildLocalTmsUriPath(uint64_t xuid, const char* filename, char* out, size_t capacity) noexcept {
    if (!out || capacity == 0) return false;
    out[0] = '\0';
    if (xuid == 0 || !isValidFilenameFragment(filename)) return false;
    const int n = _snprintf_s(
        out,
        capacity,
        _TRUNCATE,
        "/h5localds/tms/users/xuid(%llu)/scids/%s/data/%s",
        static_cast<unsigned long long>(xuid),
        kServerScid,
        filename);
    return n > 0 && static_cast<size_t>(n) < capacity;
}

bool readMsvcStdString(const void* stdStrPtr, char* out, size_t capacity, size_t* outLen) noexcept {
    return readStdStringRaw(stdStrPtr, out, capacity, outLen);
}

bool encodeDtmsRequestFrame(
    uint16_t op,
    uint32_t flags,
    uint32_t chunkOffset,
    uint64_t xuid,
    const char* path,
    size_t pathLen,
    const char* query,
    size_t queryLen,
    const char* token,
    size_t tokenLen,
    const void* payload,
    uint32_t payloadLen,
    std::vector<uint8_t>* outFrame) noexcept {
    if (!outFrame) return false;
    outFrame->clear();
    if (pathLen > kDtmsMaxPathBytes || queryLen > kDtmsMaxQueryBytes ||
        tokenLen > kDtmsMaxTokenBytes || payloadLen > kDtmsMaxChunkBytes)
        return false;
    if ((pathLen > 0 && !path) || (queryLen > 0 && !query) ||
        (tokenLen > 0 && !token) || (payloadLen > 0 && !payload))
        return false;

    DtmsRequestHeader hdr{};
    hdr.magic = kDtmsRequestMagic;
    hdr.version = 1;
    hdr.op = op;
    hdr.flags = flags;
    hdr.chunkOffset = chunkOffset;
    hdr.pathBytes = static_cast<uint32_t>(pathLen);
    hdr.queryBytes = static_cast<uint32_t>(queryLen);
    hdr.tokenBytes = static_cast<uint32_t>(tokenLen);
    hdr.payloadBytes = payloadLen;
    hdr.xuid = xuid;

    const size_t total = sizeof(DtmsRequestHeader) + pathLen + queryLen + tokenLen + payloadLen;
    try {
        outFrame->resize(total);
    } catch (...) {
        return false;
    }
    uint8_t* dst = outFrame->data();
    memcpy(dst, &hdr, sizeof(hdr));
    dst += sizeof(hdr);
    if (pathLen > 0) { memcpy(dst, path, pathLen); dst += pathLen; }
    if (queryLen > 0) { memcpy(dst, query, queryLen); dst += queryLen; }
    if (tokenLen > 0) { memcpy(dst, token, tokenLen); dst += tokenLen; }
    if (payloadLen > 0) { memcpy(dst, payload, payloadLen); }
    return true;
}

bool decodeDtmsResponseHeader(const void* bytes, size_t byteCount, DtmsResponseHeader* out) noexcept {
    if (!bytes || byteCount < sizeof(DtmsResponseHeader) || !out) return false;
    memcpy(out, bytes, sizeof(DtmsResponseHeader));
    return out->magic == kDtmsResponseMagic && out->version == 1 && out->bodyBytes <= kDtmsMaxSaveBytes;
}

bool pipeRoundtrip(
    const wchar_t* pipeName,
    const std::vector<uint8_t>& requestFrame,
    DtmsResponseHeader* outHeader,
    std::vector<uint8_t>* outBody) noexcept {
    if (!pipeName || !pipeName[0] || requestFrame.size() < sizeof(DtmsRequestHeader) || !outHeader || !outBody)
        return false;
    outBody->clear();

    const auto deadline = GetTickCount64() + kRoundtripTimeoutMs;
    HANDLE pipe = openPipeWithRetry(pipeName, deadline);
    if (pipe == INVALID_HANDLE_VALUE)
        return false;

    HANDLE event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    bool ok = event && transferExact(pipe, event, requestFrame.data(), requestFrame.size(), true, deadline);
    if (ok) {
        uint8_t hdrBytes[sizeof(DtmsResponseHeader)]{};
        ok = transferExact(pipe, event, hdrBytes, sizeof(hdrBytes), false, deadline) &&
             decodeDtmsResponseHeader(hdrBytes, sizeof(hdrBytes), outHeader);
        if (ok && outHeader->bodyBytes > 0) {
            try {
                outBody->resize(outHeader->bodyBytes);
            } catch (...) {
                ok = false;
            }
            if (ok)
                ok = transferExact(pipe, event, outBody->data(), outHeader->bodyBytes, false, deadline);
        }
    }
    if (event) CloseHandle(event);
    CloseHandle(pipe);
    if (!ok) outBody->clear();
    return ok;
}

bool buildPipeNameForCurrentProcess(wchar_t* out, size_t capacity) noexcept {
    if (!out || capacity < 96) return false;
    FILETIME created{}, unused{};
    if (!GetProcessTimes(GetCurrentProcess(), &created, &unused, &unused, &unused))
        return false;
    const uint64_t creation = (static_cast<uint64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime;
    const int n = swprintf_s(out, capacity, LR"(\\.\pipe\asarnexus-ds-tms-%lu-%llu)", GetCurrentProcessId(), creation);
    return n > 0;
}

uint16_t putSaveChunks(
    const wchar_t* pipeName, const char* path, std::string_view query, std::string_view token,
    const uint8_t* buffer, uint32_t remaining, uint32_t offset, std::vector<uint8_t>& responseBody,
    PutChunkLog logChunk, decltype(&pipeRoundtrip) roundtrip) noexcept {
    if (offset > kDtmsMaxSaveBytes || remaining > kDtmsMaxSaveBytes - offset) return 413;
    if (!buffer || remaining == 0 || (offset != 0 && token.empty())) return 400;

    const size_t pathLength = strlen(path);
    char nextToken[kDtmsMaxTokenBytes + 1]{};
    std::vector<uint8_t> request;
    uint16_t status = 502;
    while (remaining > 0) {
        const bool finalBlock = remaining <= kDtmsMaxChunkBytes;
        const auto length = finalBlock ? remaining : kDtmsMaxChunkBytes;
        DtmsResponseHeader response{};
        responseBody.clear();
        const bool ok = encodeDtmsRequestFrame(
            kDtmsOpPutChunk, finalBlock ? 1u : 0u, offset, 0, path, pathLength,
            query.data(), query.size(), token.data(), token.size(), buffer + offset, length, &request) &&
            roundtrip(pipeName, request, &response, &responseBody);
        if (logChunk) logChunk(path, offset, length, finalBlock, ok, response);
        if (!ok || response.httpStatus != 200) {
            status = ok && response.httpStatus >= 400 ? response.httpStatus : (ok ? 502 : 503);
            break;
        }
        if (finalBlock) {
            if (response.finalized) return 200;
            break;
        }
        char received[kDtmsMaxTokenBytes + 1]{};
        if (response.finalized || !extractJsonStringField(
                reinterpret_cast<const char*>(responseBody.data()), responseBody.size(),
                "continuationToken", received, sizeof(received)) || !received[0])
            break;
        memcpy(nextToken, received, sizeof(nextToken));
        token = nextToken;
        offset += length;
        remaining -= length;
    }
    if (!token.empty() && encodeDtmsRequestFrame(
            kDtmsOpAbortTx, 0, 0, 0, path, pathLength, nullptr, 0,
            token.data(), token.size(), nullptr, 0, &request)) {
        DtmsResponseHeader ignored{};
        roundtrip(pipeName, request, &ignored, &responseBody);
    }
    return status;
}

bool extractJsonStringField(const char* json, size_t jsonLen, const char* key, char* out, size_t capacity) noexcept {
    if (!json || !key || !out || capacity == 0) return false;
    out[0] = '\0';
    const size_t keyLen = strlen(key);
    if (keyLen == 0 || jsonLen == 0) return false;
    for (size_t i = 0; i + keyLen + 3 < jsonLen; ++i) {
        if (json[i] != '"') continue;
        if (memcmp(json + i + 1, key, keyLen) != 0 || json[i + 1 + keyLen] != '"') continue;
        size_t j = i + 2 + keyLen;
        while (j < jsonLen && (json[j] == ' ' || json[j] == '\t' || json[j] == ':')) ++j;
        if (j >= jsonLen || json[j] != '"') continue;
        ++j;
        size_t outAt = 0;
        while (j < jsonLen && json[j] != '"') {
            if (json[j] == '\\' && j + 1 < jsonLen) ++j;
            if (outAt + 1 >= capacity) return false;
            out[outAt++] = json[j];
            ++j;
        }
        out[outAt] = '\0';
        return j < jsonLen && json[j] == '"';
    }
    return false;
}

uint16_t getFileErrorStatus(bool rpcOk, uint16_t httpStatus) noexcept {
    if (!rpcOk) return 503;
    return httpStatus == 200 ? 500 : httpStatus;
}

} // namespace dsprobe::tms

#include "AbiContracts.h"
#pragma once

#include <cstdint>
#include <cstddef>
#include <string>
#include <string_view>
#include <vector>

namespace dsprobe::tms {

bool isLocalTmsPath(const char* path) noexcept;
bool buildLocalTmsUriPath(uint64_t xuid, const char* filename, char* out, size_t capacity) noexcept;
bool readMsvcStdString(const void* stdStrPtr, char* out, size_t capacity, size_t* outLen = nullptr) noexcept;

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
    std::vector<uint8_t>* outFrame) noexcept;

bool decodeDtmsResponseHeader(const void* bytes, size_t byteCount, DtmsResponseHeader* out) noexcept;

bool pipeRoundtrip(
    const wchar_t* pipeName,
    const std::vector<uint8_t>& requestFrame,
    DtmsResponseHeader* outHeader,
    std::vector<uint8_t>* outBody) noexcept;

bool buildPipeNameForCurrentProcess(wchar_t* out, size_t capacity) noexcept;

using PutChunkLog = void(*)(const char*, uint32_t, uint32_t, bool, bool, const DtmsResponseHeader&) noexcept;
uint16_t putSaveChunks(
    const wchar_t* pipeName, const char* path, std::string_view query, std::string_view token,
    const uint8_t* buffer, uint32_t remaining, uint32_t offset, std::vector<uint8_t>& responseBody,
    PutChunkLog logChunk = nullptr, decltype(&pipeRoundtrip) roundtrip = pipeRoundtrip) noexcept;

bool extractJsonStringField(const char* json, size_t jsonLen, const char* key, char* out, size_t capacity) noexcept;

uint16_t getFileErrorStatus(bool rpcOk, uint16_t httpStatus) noexcept;

} // namespace dsprobe::tms

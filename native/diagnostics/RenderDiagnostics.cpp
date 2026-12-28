#include <string>
#include "RenderDiagnostics.h"
#include <d3d12sdklayers.h>
#include <bcrypt.h>
#include <fileapifromapp.h>
#include <array>
#include <sstream>
#include <vector>

namespace {
SRWLOCK journalLock = SRWLOCK_INIT;
HANDLE journal = INVALID_HANDLE_VALUE;
DWORD journalError = ERROR_NOT_READY;
bool gameJournal{};
std::wstring journalPath;
uint32_t observations{}, successes{};
uint32_t materialObservations{};
uint32_t engineObservations{};
uint32_t diagnosticObservations{};
uint64_t artifactBytes{};
uint64_t journalBytes{}, unflushedBytes{};
constexpr size_t MaxShader = 1024 * 1024;
constexpr uint64_t MaxArtifacts = 32ull * 1024 * 1024;
constexpr size_t JournalFlushBatch = 256 * 1024;

struct MaterialBankSnapshot {
    const void* bank{};
    std::array<unsigned char, 0x98> header{};
    std::array<uint64_t, 6> counts{};
    std::array<uint32_t, 6> valid{}, empty{}, unreadable{};
};
std::array<MaterialBankSnapshot, 32> materialBanks{};
size_t materialBankCount{};
uint32_t materialPhase{};
struct PendingBookend {
    volatile LONG state{};
    bool diagnostic{};
    char data[4097]{};
};
std::array<PendingBookend, 16> pendingBookends{};

DWORD flushJournal() noexcept {
    if (journal == INVALID_HANDLE_VALUE || !unflushedBytes) return ERROR_SUCCESS;
    if (!FlushFileBuffers(journal)) return GetLastError();
    unflushedBytes = 0;
    return ERROR_SUCCESS;
}

DWORD appendJournal(const char* data, size_t bytes, uint64_t limit, bool flush = false) noexcept {
    if (journal == INVALID_HANDLE_VALUE) return journalError;
    if (journalBytes + bytes > limit) return ERROR_NOT_ENOUGH_QUOTA;
    DWORD written{};
    if (!WriteFile(journal, data, static_cast<DWORD>(bytes), &written, nullptr)) return GetLastError();
    journalBytes += written;
    unflushedBytes += written;
    if (written != bytes) return ERROR_WRITE_FAULT;
    return flush || unflushedBytes >= JournalFlushBatch ? flushJournal() : ERROR_SUCCESS;
}

bool isPostBookend(const char* data) noexcept {
    return strstr(data, "\"event\":\"render.bank-lifecycle\"") &&
        (strstr(data, "\"phase\":\"post-enter\"") || strstr(data, "\"phase\":\"post-leave\""));
}

bool needsDurableEvent(const char* data) noexcept {
    return strstr(data, "\"event\":\"process.exit-stack\"") || strstr(data, "\"event\":\"render.pipeline-rejected\"");
}

DWORD appendEvent(const char* data, bool diagnostic) noexcept {
    auto& count = diagnostic ? diagnosticObservations : engineObservations;
    if (!diagnostic && count >= 4096 && !isPostBookend(data) && !needsDurableEvent(data))
        return ERROR_NOT_ENOUGH_QUOTA;
    char line[4608]{};
    const auto length = sprintf_s(line, "{\"schemaVersion\":1,\"eventId\":\"%s\",\"pid\":%lu,\"sequence\":%u,\"data\":%s}\n",
        diagnostic ? "diagnostics.event" : "engine.event", GetCurrentProcessId(), ++count, data);
    if (length <= 0) return ERROR_INVALID_DATA;
    if (isPostBookend(data) && strstr(data, "\"phase\":\"post-leave\"")) materialBankCount = 0;
    return appendJournal(line, static_cast<size_t>(length), (diagnostic ? 16ull : 15ull) * 1024 * 1024,
        needsDurableEvent(data));
}

void drainBookends() noexcept {
    for (auto& slot : pendingBookends) {
        if (InterlockedCompareExchange(&slot.state, 0, 0) != 1) continue;
        if (appendEvent(slot.data, slot.diagnostic) == ERROR_SUCCESS)
            InterlockedExchange(&slot.state, 0);
    }
}

bool read(const void* address, void* output, size_t size) {
    SIZE_T count{};
    return address && ReadProcessMemory(GetCurrentProcess(), address, output, size, &count) && count == size;
}

bool readMaterialMemory(uintptr_t address, void* output, size_t size, size_t offset = 0) noexcept {
    constexpr uintptr_t FirstUserAddress = 0x10000;
    constexpr uintptr_t LastUserAddress = 0x00007FFFFFFEFFFFull;
    if (address < FirstUserAddress || address > LastUserAddress || !size ||
        offset > LastUserAddress - address || size - 1 > LastUserAddress - address - offset) return false;
    __try {
        memcpy(output, reinterpret_cast<const void*>(address + offset), size);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

std::string hex(const void* buffer, size_t size) {
    const auto data = static_cast<const unsigned char*>(buffer);
    std::string result; result.reserve(size * 2);
    for (size_t i = 0; i < size; ++i) { result += "0123456789ABCDEF"[data[i] >> 4]; result += "0123456789ABCDEF"[data[i] & 15]; }
    return result;
}
std::string quote(const std::string& value) {
    std::string result = "\"";
    for (unsigned char c : value) {
        if (c == '"' || c == '\\') { result += '\\'; result += static_cast<char>(c); }
        else if (c < 32) { char escape[7]; sprintf_s(escape, "\\u%04x", c); result += escape; }
        else result += static_cast<char>(c);
    }
    return result + "\"";
}
std::string utf8(const std::wstring& value) {
    const auto size = WideCharToMultiByte(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), nullptr, 0, nullptr, nullptr);
    std::string result(size, 0); WideCharToMultiByte(CP_UTF8, 0, value.data(), static_cast<int>(value.size()), result.data(), size, nullptr, nullptr); return result;
}
std::string hash(const std::vector<unsigned char>& data) {
    BCRYPT_ALG_HANDLE algorithm{}; BCRYPT_HASH_HANDLE state{}; unsigned char digest[32]{};
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) return "";
    auto status = BCryptCreateHash(algorithm, &state, nullptr, 0, nullptr, 0, 0);
    if (status >= 0) status = BCryptHashData(state, const_cast<PUCHAR>(data.data()), static_cast<ULONG>(data.size()), 0);
    if (status >= 0) status = BCryptFinishHash(state, digest, sizeof(digest), 0);
    if (state) BCryptDestroyHash(state); BCryptCloseAlgorithmProvider(algorithm, 0);
    return status >= 0 ? hex(digest, sizeof(digest)) : "";
}
std::string captureBytes(const void* address, size_t size, size_t limit) {
    if (!size) return "{\"bytes\":0,\"readable\":true,\"hex\":\"\"}";
    if (size > limit) return "{\"bytes\":" + std::to_string(size) + ",\"readable\":false,\"reason\":\"size-limit\"}";
    std::vector<unsigned char> data(size);
    const bool ok = read(address, data.data(), size);
    return "{\"bytes\":" + std::to_string(size) + ",\"readable\":" + (ok ? "true" : "false") + ",\"hex\":" + quote(ok ? hex(data.data(), size) : "") + "}";
}
std::string program(const std::vector<unsigned char>& bytes) {
    if (bytes.size() < 32 || memcmp(bytes.data(), "DXBC", 4)) return "null";
    uint32_t total{}, count{}; memcpy(&total, bytes.data() + 24, 4); memcpy(&count, bytes.data() + 28, 4);
    if (total != bytes.size() || count > 64 || 32ull + count * 4ull > bytes.size()) return "null";
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t offset{}, size{}, version{}; memcpy(&offset, bytes.data() + 32 + i * 4, 4);
        if (offset < 32ull + count * 4ull || offset + 12ull > bytes.size()) continue;
        memcpy(&size, bytes.data() + offset + 4, 4);
        if (size < 4 || offset + 8ull + size > bytes.size() || (memcmp(bytes.data() + offset, "SHDR", 4) && memcmp(bytes.data() + offset, "SHEX", 4))) continue;
        memcpy(&version, bytes.data() + offset + 8, 4);
        return "{\"stageToken\":" + std::to_string(version >> 16) + ",\"major\":" + std::to_string((version >> 4) & 15) + ",\"minor\":" + std::to_string(version & 15) + "}";
    }
    return "null"; // DXIL or an unrecognized container is retained without inventing a profile.
}
std::string semantic(const char* name) {
    if (!name) return "null";
    std::string text;
    for (size_t i = 0; i < 128; ++i) { char c{}; if (!read(name + i, &c, 1)) return "null"; if (!c) return quote(text); text += c; }
    return "null";
}
std::string inputElements(const D3D12_INPUT_LAYOUT_DESC& layout) {
    if (layout.NumElements > 32) return "null";
    std::ostringstream out; out << '[';
    for (UINT i = 0; i < layout.NumElements; ++i) {
        D3D12_INPUT_ELEMENT_DESC element{}; if (i) out << ',';
        if (!read(layout.pInputElementDescs + i, &element, sizeof(element))) { out << "null"; continue; }
        out << "{\"semantic\":" << semantic(element.SemanticName) << ",\"index\":" << element.SemanticIndex << ",\"format\":" << element.Format
            << ",\"slot\":" << element.InputSlot << ",\"offset\":" << element.AlignedByteOffset << ",\"classification\":" << element.InputSlotClass << ",\"stepRate\":" << element.InstanceDataStepRate << '}';
    }
    out << ']'; return out.str();
}
std::string shader(const char* name, const D3D12_SHADER_BYTECODE& stage, bool failed) {
    std::ostringstream out; out << "{\"stage\":" << quote(name) << ",\"pointer\":" << reinterpret_cast<uintptr_t>(stage.pShaderBytecode) << ",\"bytes\":" << stage.BytecodeLength;
    if (!stage.BytecodeLength) { out << ",\"readable\":true}"; return out.str(); }
    if (stage.BytecodeLength > MaxShader) { out << ",\"readable\":false,\"reason\":\"size-limit\"}"; return out.str(); }
    std::vector<unsigned char> bytes(stage.BytecodeLength);
    const bool ok = read(stage.pShaderBytecode, bytes.data(), bytes.size()); out << ",\"readable\":" << (ok ? "true" : "false");
    if (ok) {
        out << ",\"sha256\":" << quote(hash(bytes)) << ",\"program\":" << program(bytes) << ",\"prefixHex\":" << quote(hex(bytes.data(), (std::min)(bytes.size(), size_t(64))));
        if (failed && artifactBytes + bytes.size() <= MaxArtifacts) {
            const auto suffix = L"." + std::to_wstring(observations) + L"." + std::wstring(name, name + strlen(name)) + L".bin";
            const auto path = L"\\\\?\\" + journalPath + suffix;
            auto file = gameJournal ? CreateFileFromAppW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr) :
                CreateFileW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
            DWORD written{};
            const bool saved = file != INVALID_HANDLE_VALUE && WriteFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr) && written == bytes.size() && FlushFileBuffers(file);
            const DWORD writeError = saved ? ERROR_SUCCESS : GetLastError();
            if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
            if (saved) { artifactBytes += bytes.size(); out << ",\"artifactSuffix\":" << quote(utf8(suffix)); }
            else out << ",\"artifactError\":" << writeError;
        }
    }
    out << '}'; return out.str();
}
std::string stack() {
    void* frames[48]{}; const auto count = CaptureStackBackTrace(1, 48, frames, nullptr);
    std::ostringstream out; out << '[';
    for (USHORT i = 0; i < count; ++i) {
        if (i) out << ','; HMODULE module{}; wchar_t path[1024]{};
        if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCWSTR>(frames[i]), &module)) GetModuleFileNameW(module, path, 1024);
        const std::wstring full(path); const auto at = full.find_last_of(L"\\/");
        out << "{\"module\":" << quote(utf8(at == std::wstring::npos ? full : full.substr(at + 1))) << ",\"address\":" << reinterpret_cast<uintptr_t>(frames[i])
            << ",\"rva\":" << (module ? reinterpret_cast<uintptr_t>(frames[i]) - reinterpret_cast<uintptr_t>(module) : 0) << '}';
    }
    out << ']'; return out.str();
}
HRESULT safeDeviceRemovedReason(ID3D12Device* device) noexcept {
    if (!device) return S_OK;
    __try { return device->GetDeviceRemovedReason(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return E_FAIL; }
}
HRESULT safeQueryInfoQueue(ID3D12Device* device, ID3D12InfoQueue** out) noexcept {
    if (!device || !out) return E_POINTER;
    *out = nullptr;
    __try { return device->QueryInterface(__uuidof(ID3D12InfoQueue), reinterpret_cast<void**>(out)); }
    __except (EXCEPTION_EXECUTE_HANDLER) { *out = nullptr; return E_FAIL; }
}
bool safeInfoQueueCount(ID3D12InfoQueue* info, UINT64& count) noexcept {
    count = 0;
    if (!info) return false;
    __try { count = info->GetNumStoredMessagesAllowedByRetrievalFilter(); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { count = 0; return false; }
}
HRESULT safeInfoQueueGetMessage(ID3D12InfoQueue* info, UINT64 index, D3D12_MESSAGE* message, SIZE_T* bytes) noexcept {
    if (!info || !bytes) return E_POINTER;
    __try { return info->GetMessage(index, message, bytes); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return E_FAIL; }
}
void safeReleaseUnknown(IUnknown* object) noexcept {
    if (!object) return;
    __try { object->Release(); }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
}
std::string queue(ID3D12Device* device) {
    if (!device) return "null";
    ID3D12InfoQueue* info{};
    const auto status = safeQueryInfoQueue(device, &info);
    struct InfoQueueGuard {
        ID3D12InfoQueue* ptr{};
        ~InfoQueueGuard() { safeReleaseUnknown(ptr); }
    } infoGuard{info};
    std::ostringstream out; out << "{\"queryStatus\":" << static_cast<uint32_t>(status);
    if (SUCCEEDED(status) && info) {
        UINT64 count{};
        if (safeInfoQueueCount(info, count)) {
            out << ",\"stored\":" << count << ",\"messages\":[";
            bool comma = false;
            for (auto i = count > 8 ? count - 8 : 0; i < count; ++i) {
                SIZE_T bytes{};
                if (FAILED(safeInfoQueueGetMessage(info, i, nullptr, &bytes)) || bytes < sizeof(D3D12_MESSAGE) || bytes > 65536) continue;
                std::vector<unsigned char> storage(bytes); auto message = reinterpret_cast<D3D12_MESSAGE*>(storage.data());
                if (FAILED(safeInfoQueueGetMessage(info, i, message, &bytes))) continue;
                if (comma) out << ','; comma = true;
                const std::string description = message->pDescription
                    ? std::string(message->pDescription, strnlen_s(message->pDescription, (std::min)(message->DescriptionByteLength, size_t(4096))))
                    : std::string();
                out << "{\"id\":" << message->ID << ",\"severity\":" << message->Severity << ",\"text\":" << quote(description) << '}';
            }
            out << ']';
        }
    }
    out << '}'; return out.str();
}
DWORD capture(const asar::GraphicsObservation& request) {
    if (journal == INVALID_HANDLE_VALUE) return journalError;
    if (observations >= 64 || (SUCCEEDED(request.status) && successes >= 8)) return ERROR_NOT_ENOUGH_QUOTA;
    D3D12_GRAPHICS_PIPELINE_STATE_DESC desc{};
    if (!read(request.descriptor, &desc, sizeof(desc))) return ERROR_NOACCESS;
    ++observations; if (SUCCEEDED(request.status)) ++successes;
    FILETIME time{}; GetSystemTimeAsFileTime(&time);
    const auto utc = (static_cast<uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
    std::ostringstream out;
    out << "{\"schemaVersion\":1,\"eventId\":\"render.pipeline-description\",\"pid\":" << GetCurrentProcessId() << ",\"tid\":" << GetCurrentThreadId()
        << ",\"utcFileTime\":" << utc << ",\"sequence\":" << observations << ",\"status\":" << static_cast<uint32_t>(request.status)
        << ",\"matched\":" << ((request.flags & asar::GraphicsObservationFlagMatched) ? "true" : "false")
        << ",\"descriptorPointer\":" << reinterpret_cast<uintptr_t>(request.descriptor) << ",\"descriptorBytes\":" << sizeof(desc) << ",\"descriptorHex\":" << quote(hex(&desc, sizeof(desc)))
        << ",\"rootSignature\":" << reinterpret_cast<uintptr_t>(desc.pRootSignature) << ",\"topology\":" << desc.PrimitiveTopologyType << ",\"renderTargets\":" << desc.NumRenderTargets
        << ",\"dsvFormat\":" << desc.DSVFormat << ",\"sampleCount\":" << desc.SampleDesc.Count << ",\"sampleQuality\":" << desc.SampleDesc.Quality << ",\"sampleMask\":" << desc.SampleMask
        << ",\"nodeMask\":" << desc.NodeMask << ",\"flags\":" << desc.Flags << ",\"rtvFormats\":[";
    for (size_t i = 0; i < 8; ++i) { if (i) out << ','; out << desc.RTVFormats[i]; }
    out << "],\"shaders\":[" << shader("vs", desc.VS, FAILED(request.status)) << ',' << shader("ps", desc.PS, FAILED(request.status)) << ',' << shader("ds", desc.DS, FAILED(request.status))
        << ',' << shader("hs", desc.HS, FAILED(request.status)) << ',' << shader("gs", desc.GS, FAILED(request.status)) << ']';
    out << ",\"inputElements\":" << desc.InputLayout.NumElements << ",\"inputs\":" << inputElements(desc.InputLayout) << ",\"inputLayout\":" << captureBytes(desc.InputLayout.pInputElementDescs, static_cast<size_t>(desc.InputLayout.NumElements) * sizeof(D3D12_INPUT_ELEMENT_DESC), 4096)
        << ",\"source\":" << captureBytes(request.source, request.sourceBytes, 4096) << ",\"auxiliary\":" << captureBytes(request.auxiliary, request.auxiliaryBytes, 32768)
        << ",\"stack\":" << stack() << ",\"deviceRemovedReason\":" << static_cast<uint32_t>(safeDeviceRemovedReason(request.device))
        << ",\"infoQueue\":" << queue(request.device) << "}\n";
    const auto value = out.str();
    return appendJournal(value.data(), value.size(), 15 * 1024 * 1024, FAILED(request.status));
}
// Independently observed Forge shader bank layout: six vector triples, with
// 24-byte shader entries (geometry entries are 56 bytes). Snapshot the vectors
// before inspecting them; all reads and nested material arrays are bounded.
void snapshotBank(MaterialBankSnapshot& snapshot) {
    constexpr size_t offsets[] = {8, 0x20, 0x38, 0x50, 0x68, 0x80};
    constexpr size_t strides[] = {24, 24, 56, 24, 24, 24};
    auto& [bankPointer, bank, counts, valid, empty, unreadable] = snapshot;
    for (size_t stage = 0; stage < 6; ++stage) {
        uint64_t start{}, end{}, capacity{};
        memcpy(&start, bank.data() + offsets[stage], 8);
        memcpy(&end, bank.data() + offsets[stage] + 8, 8);
        memcpy(&capacity, bank.data() + offsets[stage] + 16, 8);
        if (end < start || capacity < end || (end - start) % strides[stage] ||
            (end - start) / strides[stage] > 65536) { unreadable[stage] = 1; continue; }
        counts[stage] = (end - start) / strides[stage];
        std::vector<unsigned char> entries(static_cast<size_t>(end - start));
        if (entries.empty()) continue;
        if (!readMaterialMemory(start, entries.data(), entries.size())) {
            unreadable[stage] = static_cast<uint32_t>(counts[stage]);
            continue;
        }
        for (size_t i = 0; i < counts[stage]; ++i) {
            uint64_t pointer{}, bytes{}; const auto at = entries.data() + i * strides[stage];
            memcpy(&pointer, at, 8); memcpy(&bytes, at + 8, 8);
            unsigned char prefix[4]{};
            if (!pointer || !bytes) ++empty[stage];
            else if (bytes > MaxShader || !readMaterialMemory(pointer, prefix, sizeof(prefix))) ++unreadable[stage];
            else ++valid[stage];
        }
    }
}

DWORD captureMaterial(const asar::MaterialObservation& request) {
    if (journal == INVALID_HANDLE_VALUE) return journalError;
    if (materialObservations >= 1024) return ERROR_NOT_ENOUGH_QUOTA;
    if (request.phase != materialPhase) {
        materialPhase = request.phase;
        materialBankCount = 0;
    }
    std::array<unsigned char, 0x84> material{};
    MaterialBankSnapshot sampled{request.bank};
    const bool materialRead = readMaterialMemory(reinterpret_cast<uintptr_t>(request.material), material.data(), material.size());
    const bool bankRead = readMaterialMemory(reinterpret_cast<uintptr_t>(request.bank), sampled.header.data(), sampled.header.size());
    const auto* bankSnapshot = &sampled;
    if (bankRead) {
        for (size_t i = 0; i < materialBankCount; ++i) {
            const auto& cached = materialBanks[i];
            if (cached.bank == request.bank && cached.header == sampled.header) {
                bankSnapshot = &cached;
                break;
            }
        }
        if (bankSnapshot == &sampled) {
            snapshotBank(sampled);
            if (materialBankCount < materialBanks.size()) materialBanks[materialBankCount++] = sampled;
        }
    }
    const auto& counts = bankSnapshot->counts;
    std::array<uint32_t, 6> references{}, invalidIndices{};
    uint32_t bankTag{}, passCount{}, examined{}, layoutError{}; uint64_t passes{};
    if (materialRead) {
        memcpy(&bankTag, material.data() + 0x68, 4); memcpy(&passes, material.data() + 0x6c, 8); memcpy(&passCount, material.data() + 0x7c, 4);
        if (passCount > 64) layoutError = ERROR_INVALID_DATA;
        else for (uint32_t pass = 0; pass < passCount && !layoutError; ++pass) {
            std::array<unsigned char, 32> row{};
            if (!readMaterialMemory(passes, row.data(), row.size(), pass * 32ull)) { layoutError = ERROR_NOACCESS; break; }
            uint64_t variants{}; uint32_t variantCount{}; memcpy(&variants, row.data(), 8); memcpy(&variantCount, row.data() + 16, 4);
            if (variantCount > 4096) { layoutError = ERROR_INVALID_DATA; break; }
            for (uint32_t variant = 0; variant < variantCount && !layoutError; ++variant) {
                std::array<unsigned char, 36> entry{};
                if (!readMaterialMemory(variants, entry.data(), entry.size(), variant * 36ull)) { layoutError = ERROR_NOACCESS; break; }
                uint64_t shaders{}; uint32_t shaderCount{}; memcpy(&shaders, entry.data(), 8); memcpy(&shaderCount, entry.data() + 16, 4);
                if (shaderCount > 6 || examined + shaderCount > 32768) { layoutError = ERROR_INVALID_DATA; break; }
                for (uint32_t stage = 0; stage < shaderCount; ++stage) {
                    int32_t index{};
                    if (!readMaterialMemory(shaders, &index, sizeof(index), stage * 8ull + 4)) { layoutError = ERROR_NOACCESS; break; }
                    ++references[stage]; ++examined;
                    if (!bankRead || index < 0 || static_cast<uint64_t>(index) >= counts[stage]) ++invalidIndices[stage];
                }
            }
        }
    }
    FILETIME time{}; GetSystemTimeAsFileTime(&time);
    std::ostringstream out;
    out << "{\"schemaVersion\":1,\"eventId\":\"render.material-bank\",\"pid\":" << GetCurrentProcessId() << ",\"tid\":" << GetCurrentThreadId()
        << ",\"utcFileTime\":" << ((static_cast<uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime)
        << ",\"materialSequence\":" << ++materialObservations << ",\"phase\":" << request.phase
        << ",\"materialPointer\":" << reinterpret_cast<uintptr_t>(request.material) << ",\"bankPointer\":" << reinterpret_cast<uintptr_t>(request.bank)
        << ",\"materialReadable\":" << (materialRead ? "true" : "false") << ",\"bankReadable\":" << (bankRead ? "true" : "false")
        << ",\"materialHex\":" << quote(materialRead ? hex(material.data(), material.size()) : "")
        << ",\"bankHex\":" << quote(bankRead ? hex(sampled.header.data(), sampled.header.size()) : "")
        << ",\"bankTagId\":" << bankTag << ",\"passes\":" << passCount << ",\"referencesExamined\":" << examined << ",\"layoutError\":" << layoutError << ",\"stages\":[";
    for (size_t i = 0; i < 6; ++i) {
        if (i) out << ',';
        out << "{\"stage\":" << i << ",\"count\":" << counts[i] << ",\"readablePrograms\":" << bankSnapshot->valid[i]
            << ",\"emptyPrograms\":" << bankSnapshot->empty[i] << ",\"unreadablePrograms\":" << bankSnapshot->unreadable[i]
            << ",\"references\":" << references[i] << ",\"invalidIndices\":" << invalidIndices[i] << '}';
    }
    out << "]}\n";
    const auto value = out.str();
    return appendJournal(value.data(), value.size(), 15 * 1024 * 1024);
}
}
void asar::InitializeRenderJournal(const std::wstring& path, bool game) {
    const auto extended = L"\\\\?\\" + path;
    const HANDLE opened = game ? CreateFileFromAppW(extended.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr) :
        CreateFileW(extended.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    const DWORD openError = opened == INVALID_HANDLE_VALUE ? GetLastError() : ERROR_SUCCESS;
    AcquireSRWLockExclusive(&journalLock);
    if (journal != INVALID_HANDLE_VALUE) {
        drainBookends();
        (void)flushJournal();
        CloseHandle(journal);
    }
    journalPath = path;
    gameJournal = game;
    journal = opened;
    journalError = openError;
    LARGE_INTEGER size{};
    journalBytes = opened != INVALID_HANDLE_VALUE && GetFileSizeEx(opened, &size) ? size.QuadPart : 0;
    unflushedBytes = 0;
    materialBankCount = 0;
    ReleaseSRWLockExclusive(&journalLock);
}
extern "C" __declspec(dllexport) DWORD WINAPI AsarCaptureGraphicsPipeline(const asar::GraphicsObservation* request) {
    asar::GraphicsObservation local{};
    if (!read(request, &local, sizeof(local)) || local.size != sizeof(local) || local.version != 1 ||
        (local.flags & ~asar::GraphicsObservationFlagMatched) != 0 ||
        local.sourceBytes > 4096 || local.auxiliaryBytes > 32768) return ERROR_INVALID_PARAMETER;
    asar::RegisterGraphicsDevice(local.device);
    if (!TryAcquireSRWLockExclusive(&journalLock)) return ERROR_BUSY;
    DWORD status{};
    drainBookends();
    try { status = capture(local); } catch (...) { status = ERROR_UNHANDLED_EXCEPTION; }
    ReleaseSRWLockExclusive(&journalLock); return status;
}
extern "C" __declspec(dllexport) DWORD WINAPI AsarCaptureMaterialBank(const asar::MaterialObservation* request) {
    asar::MaterialObservation local{};
    if (!read(request, &local, sizeof(local)) || local.size != sizeof(local) || local.version != 1 || local.reserved || local.phase < 1 || local.phase > 2) return ERROR_INVALID_PARAMETER;
    if (!TryAcquireSRWLockExclusive(&journalLock)) return ERROR_BUSY;
    DWORD status{};
    try { status = captureMaterial(local); } catch (...) { status = ERROR_UNHANDLED_EXCEPTION; }
    ReleaseSRWLockExclusive(&journalLock); return status;
}
static DWORD writeEvent(const char* source, uint32_t bytes, bool diagnostic) noexcept {
    if (!source || bytes < 2 || bytes > 4096) return ERROR_INVALID_PARAMETER;
    char data[4097]{}; if (!read(source, data, bytes)) return ERROR_NOACCESS;
    if (data[0] != '{' || data[bytes - 1] != '}' || memchr(data, '\n', bytes) || memchr(data, '\0', bytes)) return ERROR_INVALID_DATA;
    if (!TryAcquireSRWLockExclusive(&journalLock)) {
        if (isPostBookend(data) || needsDurableEvent(data)) {
            for (auto& slot : pendingBookends) {
                if (InterlockedCompareExchange(&slot.state, -1, 0) != 0) continue;
                memcpy(slot.data, data, bytes + 1);
                slot.diagnostic = diagnostic;
                InterlockedExchange(&slot.state, 1);
                return ERROR_SUCCESS;
            }
        }
        return ERROR_BUSY;
    }
    drainBookends();
    const auto error = appendEvent(data, diagnostic);
    ReleaseSRWLockExclusive(&journalLock); return error;
}
DWORD asar::WriteDiagnosticEvent(const char* source, uint32_t bytes) noexcept { return writeEvent(source, bytes, true); }
extern "C" __declspec(dllexport) DWORD WINAPI AsarWriteDiagnosticEvent(const char* source, uint32_t bytes) {
    const auto incoming = GetLastError(); const auto error = asar::WriteDiagnosticEvent(source, bytes); SetLastError(incoming); return error;
}
extern "C" __declspec(dllexport) DWORD WINAPI AsarCaptureEngineEvent(const char* source, uint32_t bytes) {
    const auto incoming = GetLastError(); const auto error = writeEvent(source, bytes, false); SetLastError(incoming); return error;
}

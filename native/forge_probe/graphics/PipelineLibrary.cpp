// Compiled graphics pipelines kept between sessions.
//
// See PipelineLibrary.h.  The hot path is one hash and one library lookup per
// pipeline the game creates; a pipeline is created once per distinct state, so
// this never runs per frame.  Nothing here may prevent the game from starting:
// every failure leaves the library null and Forge creates the pipeline itself.
#include "PipelineLibrary.h"
#include "ForgeImageProfile.h"
#include <atomic>
#include <bcrypt.h>
#include <shlobj.h>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include <cwctype>
#include <vector>

namespace {
using asar::pipelines::NameLength;

std::atomic<uint32_t> available{};
std::atomic<uint32_t> supported{};
std::atomic<uint64_t> hits{}, misses{}, stored{}, refused{}, saveErrors{}, saves{}, librarySize{};

ID3D12Device1* device{};
ID3D12PipelineLibrary* library{};
// The driver requires callers to serialize concurrent loads of the same PSO.
std::mutex libraryLock;
std::unique_ptr<std::vector<unsigned char>> heldBlob;
HANDLE saveEvent{};
HANDLE saveThread{};
std::atomic<bool> stopSaver{false};
std::atomic<bool> dirty{false};
std::atomic<uint64_t> lastStore{};
std::wstring libraryPath;
std::atomic<const char*> problem{""};

constexpr uint64_t MaxLibraryBytes = 64ull << 20;

std::string moduleName(HMODULE module) {
    wchar_t path[MAX_PATH]{};
    const auto length = GetModuleFileNameW(module, path, MAX_PATH);
    if (!length) return {};
    std::wstring text(path, path + length);
    for (auto& ch : text) ch = static_cast<wchar_t>(towlower(ch));
    const auto slash = text.find_last_of(L'\\');
    std::string name;
    for (const auto ch : text.substr(slash == std::wstring::npos ? 0 : slash + 1)) name.push_back(static_cast<char>(ch));
    return name;
}

bool inD3d12(const void* address) {
    if (!address) return false;
    HMODULE module{};
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
            reinterpret_cast<LPCWSTR>(address), &module)) return false;
    const auto name = moduleName(module);
    return name == "d3d12core.dll" || name == "d3d12.dll";
}

std::wstring folder() {
    PWSTR local{};
    if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local))) return {};
    std::wstring path(local);
    CoTaskMemFree(local);
    path += L"\\AsarNexus\\pipelines";
    return path;
}

std::wstring fileName() {
    wchar_t name[160]{};
    if (swprintf_s(name, L"library-%u-%u.bin", asar::kForgeImageTimestamp, asar::kForgeImageSize) < 0) return {};
    return name;
}

bool readFile(const std::wstring& path, std::vector<unsigned char>& data) {
    const auto file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER size{};
    bool ok = GetFileSizeEx(file, &size) && size.QuadPart > 0 && static_cast<uint64_t>(size.QuadPart) <= MaxLibraryBytes;
    if (ok) {
        data.resize(static_cast<size_t>(size.QuadPart));
        DWORD read{};
        ok = ReadFile(file, data.data(), static_cast<DWORD>(data.size()), &read, nullptr) && read == data.size();
    }
    CloseHandle(file);
    if (!ok) data.clear();
    return ok;
}

bool writeFile(const std::wstring& path, const std::vector<unsigned char>& data) {
    const auto temporary = path + L".new";
    const auto file = CreateFileW(temporary.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    DWORD written{};
    const bool ok = WriteFile(file, data.data(), static_cast<DWORD>(data.size()), &written, nullptr) && written == data.size();
    CloseHandle(file);
    if (!ok) { DeleteFileW(temporary.c_str()); return false; }
    if (!MoveFileExW(temporary.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        DeleteFileW(temporary.c_str());
        return false;
    }
    return true;
}

void save() {
    std::vector<unsigned char> blob;
    {
        const std::scoped_lock lock(libraryLock);
        dirty.store(false);
        if (library) {
            const auto size = library->GetSerializedSize();
            if (size && size <= MaxLibraryBytes) {
                try { blob.resize(static_cast<size_t>(size)); } catch (...) { blob.clear(); }
                if (!blob.empty() && FAILED(library->Serialize(blob.data(), blob.size()))) blob.clear();
            }
        }
    }
    if (blob.empty()) { saveErrors.store(1); return; }
    if (!writeFile(libraryPath, blob)) { saveErrors.store(GetLastError()); return; }
    librarySize.store(blob.size());
    saves.fetch_add(1);
}

DWORD WINAPI saver(void*) {
    for (;;) {
        WaitForSingleObject(saveEvent, 2000);

        if (stopSaver.load()) break;
        if (!dirty.load()) continue;
        if (GetTickCount64() - lastStore.load() < 5000) continue;
        save();
    }
    return 0;
}

// Every descriptor field that selects a pipeline, written field by field so
// structure padding never changes the key.
class Key {
public:
    template<class T> void put(const T& value) {
        bytes_.append(reinterpret_cast<const char*>(&value), sizeof(T));
    }
    void blob(const void* data, size_t length) {
        put(static_cast<uint64_t>(data ? length : 0));
        if (data && length) bytes_.append(static_cast<const char*>(data), length);
    }
    void text(LPCSTR name) { blob(name, name ? strlen(name) : 0); }
    bool name(std::array<wchar_t, NameLength>& result) const {
        result.fill(0);
        unsigned char digest[32]{};
        BCRYPT_ALG_HANDLE algorithm{};
        BCRYPT_HASH_HANDLE hash{};
        bool hashed = false;
        if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) >= 0) {
            if (BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) >= 0) {
                if (BCryptHashData(hash, reinterpret_cast<PUCHAR>(const_cast<char*>(bytes_.data())),
                        static_cast<ULONG>(bytes_.size()), 0) >= 0 &&
                    BCryptFinishHash(hash, digest, sizeof(digest), 0) >= 0) {
                    hashed = true;
                }
                BCryptDestroyHash(hash);
            }
            BCryptCloseAlgorithmProvider(algorithm, 0);
        }
        if (!hashed) return false;
        wchar_t hex[69]{};
        for (size_t i = 0; i < sizeof(digest); ++i)
            swprintf_s(hex + i * 2, 3, L"%02x", digest[i]);
        return swprintf_s(result.data(), NameLength, L"asar-%s", hex) > 0;
    }
private:
    std::string bytes_;
};
}

bool asar::pipelines::MakeName(const D3D12_GRAPHICS_PIPELINE_STATE_DESC& desc,
    std::array<wchar_t, NameLength>& name) noexcept {
    try {
        Key key;
        key.put(1u);   // key layout version
        const D3D12_SHADER_BYTECODE* stages[]{&desc.VS, &desc.PS, &desc.DS, &desc.HS, &desc.GS};
        for (const auto* stage : stages) key.blob(stage->pShaderBytecode, static_cast<size_t>(stage->BytecodeLength));
        key.put(desc.StreamOutput.NumEntries);
        key.put(desc.StreamOutput.NumStrides);
        key.put(desc.StreamOutput.RasterizedStream);
        if (desc.StreamOutput.pSODeclaration) {
            for (UINT i = 0; i < desc.StreamOutput.NumEntries; ++i) {
                const auto& entry = desc.StreamOutput.pSODeclaration[i];
                key.put(entry.Stream);
                key.text(entry.SemanticName);
                key.put(entry.SemanticIndex);
                key.put(entry.StartComponent);
                key.put(entry.ComponentCount);
                key.put(entry.OutputSlot);
            }
        }
        if (desc.StreamOutput.pBufferStrides)
            key.blob(desc.StreamOutput.pBufferStrides, desc.StreamOutput.NumStrides * sizeof(UINT));
        key.put(desc.BlendState.AlphaToCoverageEnable);
        key.put(desc.BlendState.IndependentBlendEnable);
        for (const auto& target : desc.BlendState.RenderTarget) {
            key.put(target.BlendEnable); key.put(target.LogicOpEnable);
            key.put(target.SrcBlend); key.put(target.DestBlend); key.put(target.BlendOp);
            key.put(target.SrcBlendAlpha); key.put(target.DestBlendAlpha); key.put(target.BlendOpAlpha);
            key.put(target.LogicOp); key.put(target.RenderTargetWriteMask);
        }
        key.put(desc.SampleMask);
        const auto& raster = desc.RasterizerState;
        key.put(raster.FillMode); key.put(raster.CullMode); key.put(raster.FrontCounterClockwise);
        key.put(raster.DepthBias); key.put(raster.DepthBiasClamp); key.put(raster.SlopeScaledDepthBias);
        key.put(raster.DepthClipEnable); key.put(raster.MultisampleEnable); key.put(raster.AntialiasedLineEnable);
        key.put(raster.ForcedSampleCount); key.put(raster.ConservativeRaster);
        const auto& depth = desc.DepthStencilState;
        key.put(depth.DepthEnable); key.put(depth.DepthWriteMask); key.put(depth.DepthFunc);
        key.put(depth.StencilEnable); key.put(depth.StencilReadMask); key.put(depth.StencilWriteMask);
        for (const auto* face : {&depth.FrontFace, &depth.BackFace}) {
            key.put(face->StencilFailOp); key.put(face->StencilDepthFailOp);
            key.put(face->StencilPassOp); key.put(face->StencilFunc);
        }
        key.put(desc.InputLayout.NumElements);
        if (desc.InputLayout.pInputElementDescs) {
            for (UINT i = 0; i < desc.InputLayout.NumElements; ++i) {
                const auto& element = desc.InputLayout.pInputElementDescs[i];
                key.text(element.SemanticName);
                key.put(element.SemanticIndex); key.put(element.Format); key.put(element.InputSlot);
                key.put(element.AlignedByteOffset); key.put(element.InputSlotClass); key.put(element.InstanceDataStepRate);
            }
        }
        key.put(desc.IBStripCutValue);
        key.put(desc.PrimitiveTopologyType);
        key.put(desc.NumRenderTargets);
        for (const auto format : desc.RTVFormats) key.put(format);
        key.put(desc.DSVFormat);
        key.put(desc.SampleDesc.Count); key.put(desc.SampleDesc.Quality);
        key.put(desc.NodeMask);
        key.put(desc.Flags);
        return key.name(name);
    } catch (...) {
        name.fill(0);
        return false;
    }
}

// Forge's render device global, read without letting a race fault the process.
void* renderDevice(unsigned char* image) noexcept {
    __try { return *reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(image) + 0x6141C40); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return nullptr; }
}
// The object really is a D3D12 device: slot 10 is CreateGraphicsPipelineState.
bool looksLikeDevice(void* object) noexcept {
    __try {
        const auto methods = *reinterpret_cast<void***>(object);
        return methods && inD3d12(methods[10]) != 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

DWORD asar::pipelines::PreparePipelineLibrary(unsigned char* image) noexcept {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (available.load() || library) return ERROR_ALREADY_INITIALIZED;
    supported.store(0);
    ID3D12Device1* device1{};
    ID3D12PipelineLibrary* loaded{};
    std::unique_ptr<std::vector<unsigned char>> candidateBlob;
    try {
        problem.store("");
        auto* raw = renderDevice(image);
        if (!raw) { problem = "render-device-not-ready"; return ERROR_SUCCESS; }
        if (!looksLikeDevice(raw)) { problem = "render-device-not-forge"; return ERROR_SUCCESS; }
        auto* devicePtr = static_cast<ID3D12Device*>(raw);
        if (FAILED(devicePtr->QueryInterface(__uuidof(ID3D12Device1), reinterpret_cast<void**>(&device1))) || !device1) {
            problem = "device-has-no-pipeline-library";
            return ERROR_SUCCESS;
        }
        D3D12_FEATURE_DATA_SHADER_CACHE support{};
        const auto queried = device1->CheckFeatureSupport(D3D12_FEATURE_SHADER_CACHE, &support, sizeof(support));
        if (FAILED(queried) || !(support.SupportFlags & D3D12_SHADER_CACHE_SUPPORT_LIBRARY)) {
            device1->Release();
            problem = "driver-has-no-pipeline-library";
            return ERROR_SUCCESS;
        }
        supported.store(1);
        const auto directory = folder();
        if (directory.empty()) {
            device1->Release();
            problem = "no-local-state-folder";
            return ERROR_SUCCESS;
        }
        CreateDirectoryW((directory.c_str()), nullptr);
        libraryPath = directory + L"\\" + fileName();
        std::vector<unsigned char> source;
        if (!libraryPath.empty() && readFile(libraryPath, source) && !source.empty()) librarySize.store(source.size());
        if (!source.empty()) {
            // Stays alive for the whole library: D3D12 may keep referring to it.
            candidateBlob.reset(new (std::nothrow) std::vector<unsigned char>(std::move(source)));
            if (candidateBlob) {
                if (FAILED(device1->CreatePipelineLibrary(candidateBlob->data(), candidateBlob->size(),
                        __uuidof(ID3D12PipelineLibrary), reinterpret_cast<void**>(&loaded)))) {
                    loaded = nullptr;
                    candidateBlob.reset();
                    problem = "library-file-rejected";
                }
            }
        }
        if (!loaded) {
            if (FAILED(device1->CreatePipelineLibrary(nullptr, 0, __uuidof(ID3D12PipelineLibrary),
                    reinterpret_cast<void**>(&loaded))) || !loaded) {
                candidateBlob.reset();
                device1->Release();
                problem = "library-could-not-be-created";
                return ERROR_SUCCESS;
            }
        }
        auto* saver_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!saver_) {
            loaded->Release();
            candidateBlob.reset();
            device1->Release();
            problem = "no-save-event";
            return ERROR_SUCCESS;
        }
        device = device1;
        library = loaded;
        heldBlob = std::move(candidateBlob);
        saveEvent = saver_;
        lastStore.store(GetTickCount64());
        available.store(1);
        return ERROR_SUCCESS;
    } catch (...) {
        if (loaded) loaded->Release();
        candidateBlob.reset();
        if (device1) device1->Release();
        return ERROR_NOT_ENOUGH_MEMORY;
    }
}

void asar::pipelines::CommitPipelineLibrary() noexcept {
    if (!library || saveThread) return;
    stopSaver.store(false);
    saveThread = CreateThread(nullptr, 0, saver, nullptr, 0, nullptr);
    if (saveThread) {
        SetThreadPriority(saveThread, THREAD_PRIORITY_LOWEST);
        SetThreadDescription(saveThread, L"AsarNexus pipeline library");
    }
}

void asar::pipelines::RollbackPipelineLibrary() noexcept {
    available.store(0);
    stopSaver.store(true);
    if (saveEvent) SetEvent(saveEvent);
    if (saveThread) {
        if (WaitForSingleObject(saveThread, 5000) != WAIT_OBJECT_0) return;
        CloseHandle(saveThread);
        saveThread = nullptr;
    }
    if (saveEvent) { CloseHandle(saveEvent); saveEvent = nullptr; }
    ID3D12PipelineLibrary* retired{};
    std::unique_ptr<std::vector<unsigned char>> bytes;
    {
        const std::scoped_lock lock(libraryLock);
        retired = library;
        library = nullptr;
        bytes = std::move(heldBlob);
        dirty.store(false);
    }
    if (retired) retired->Release();
    if (device) { device->Release(); device = nullptr; }
}

bool asar::pipelines::Load(const D3D12_GRAPHICS_PIPELINE_STATE_DESC& desc, const wchar_t* name,
    REFIID iid, void** out) noexcept {
    if (!available.load() || !name || !out) return false;
    bool hit = false;
    try {
        const std::scoped_lock lock(libraryLock);
        if (library) hit = SUCCEEDED(library->LoadGraphicsPipeline(name, &desc, iid, out)) && *out;
    } catch (...) { hit = false; }
    if (hit) hits.fetch_add(1); else { misses.fetch_add(1); if (out) *out = nullptr; }
    return hit;
}

void asar::pipelines::Store(const wchar_t* name, void* pipeline) noexcept {
    if (!available.load() || !name || !pipeline) return;
    ID3D12PipelineState* state{};
    auto* object = static_cast<IUnknown*>(pipeline);
    if (FAILED(object->QueryInterface(__uuidof(ID3D12PipelineState), reinterpret_cast<void**>(&state))) || !state) {
        refused.fetch_add(1);
        return;
    }
    bool ok = false;
    try {
        const std::scoped_lock lock(libraryLock);
        if (library && library->GetSerializedSize() < MaxLibraryBytes)
            ok = SUCCEEDED(library->StorePipeline(name, state));
    } catch (...) { ok = false; }
    state->Release();
    if (!ok) { refused.fetch_add(1); return; }
    stored.fetch_add(1);
    dirty.store(true);
    lastStore.store(GetTickCount64());
}

bool asar::pipelines::Available() noexcept { return available.load() != 0; }

asar::pipelines::Status asar::pipelines::ObservePipelineLibrary() noexcept {
    const auto opened = available.load();
    return {
        opened, supported.load(), opened,
        hits.load(), misses.load(), stored.load(), refused.load(), saveErrors.load(),
        librarySize.load(), saves.load(),
    };
}

std::string asar::pipelines::PipelineLibraryEvidence() {
    const auto status = ObservePipelineLibrary();
    char text[512]{};
    if (sprintf_s(text,
            "{\"available\":%u,\"supported\":%u,\"loaded\":%u,\"hits\":%llu,\"misses\":%llu,"
            "\"stored\":%llu,\"refused\":%llu,\"saves\":%llu,\"saveErrors\":%llu,\"bytes\":%llu,\"problem\":\"%s\"}",
            status.available, status.supported, status.loaded,
            static_cast<unsigned long long>(status.hits), static_cast<unsigned long long>(status.misses),
            static_cast<unsigned long long>(status.stored), static_cast<unsigned long long>(status.refused),
            static_cast<unsigned long long>(status.saves), static_cast<unsigned long long>(status.saveErrors),
            static_cast<unsigned long long>(status.size), problem.load()) <= 0) return "{}";
    return text;
}

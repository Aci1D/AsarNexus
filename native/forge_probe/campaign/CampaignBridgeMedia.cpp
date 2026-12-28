#include "CampaignBridgeMedia.h"
#include "CampaignBridgeTelemetry.h"
#include "CampaignAudioRegistration.h"
#include "CampaignDialogueBanks.h"
#include "CampaignMovies.h"
#include <array>
#include <cstring>
#include <vector>

namespace asar::campaign {
namespace {

struct AudioWorkerArgs {
    unsigned char* image{};
    AudioProbeState* state{};
};

AudioWorkerArgs gAudioArgs{};

template<typename T>
bool readMem(const void* address, T& value) noexcept {
    SIZE_T returned{};
    return ReadProcessMemory(GetCurrentProcess(), address, &value, sizeof(T), &returned) && returned == sizeof(T);
}

void loadAudio(unsigned char* image, AudioProbeState& s) noexcept {
    uintptr_t manager{}, type{};
    if (!readMem(image + 0x5a3c200, manager) || !manager ||
        !readMem(reinterpret_cast<void*>(manager + 16), type) || type != reinterpret_cast<uintptr_t>(image + 0x33eeb30)) {
        s.fault.store(ERROR_INVALID_STATE);
        s.phase.store(3);
        return;
    }
    uint32_t id{};
    const auto result = reinterpret_cast<int(__fastcall*)(void*, const wchar_t*, uint32_t*, int)>(image + asar::AudioLoadRva)(
        reinterpret_cast<void*>(manager + 16), L"h5solo-campaign.pck", &id, -1);
    s.packageId.store(id);
    s.result.store(static_cast<uint32_t>(result));
    if (!asar::AudioPackageRegistered(static_cast<uint32_t>(result))) {
        s.fault.store(ERROR_INVALID_DATA);
        s.phase.store(3);
        RecordBridgeEvent("audio.package-rejected", L"sound/win/h5solo-campaign.pck", static_cast<DWORD>(result));
        return;
    }
    using Select = uint32_t(__fastcall*)(void*, const wchar_t*);
    const auto languageResult = asar::SelectCampaignAudioEnglish(manager + 16, id,
        [](uintptr_t address, auto& value) { return readMem(reinterpret_cast<void*>(address), value); },
        [image](uintptr_t package, const wchar_t* language) {
            return reinterpret_cast<Select>(image + asar::AudioLanguageRva)(reinterpret_cast<void*>(package), language);
        });
    s.languageResult.store(languageResult);
    const bool ready = languageResult == asar::AudioSuccess;
    s.fault.store(ready ? 0u : ERROR_INVALID_DATA);
    RecordBridgeEvent(ready ? "audio.package-english-selected" : "audio.package-language-rejected",
        L"sound/win/h5solo-campaign.pck", ready ? 0u : languageResult);
    if (ready) asar::StartCampaignDialogueBanks();
    s.phase.store(ready ? 4u : 3u);
}

DWORD WINAPI audioWorker(void*) {
    __try {
        loadAudio(gAudioArgs.image, *gAudioArgs.state);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        gAudioArgs.state->fault.store(GetExceptionCode());
        gAudioArgs.state->phase.store(3);
    }
    return 0;
}

DWORD installMovieRouterIatPatch(
    BridgeOpenFn expectedOpen,
    BridgeOpenFn replacementOpen,
    uint32_t& outStamp,
    uint32_t& outImageBytes,
    uint32_t& outImportRva) {
    const auto decoder = GetModuleHandleW(L"bink2winrt_x64.uni10.dll");
    if (!decoder) return ERROR_MOD_NOT_FOUND;
    wchar_t hostPath[32768]{}, decoderPath[32768]{};
    if (!GetModuleFileNameW(nullptr, hostPath, 32768) || !GetModuleFileNameW(decoder, decoderPath, 32768))
        return ERROR_INVALID_NAME;
    std::wstring expected(hostPath);
    const auto slash = expected.find_last_of(L'\\');
    if (slash == std::wstring::npos) return ERROR_INVALID_NAME;
    expected.resize(slash + 1);
    expected += L"bink2winrt_x64.uni10.dll";
    if (_wcsicmp(expected.c_str(), decoderPath)) return ERROR_ACCESS_DENIED;
    auto* bytes = reinterpret_cast<unsigned char*>(decoder);
    IMAGE_DOS_HEADER dos{};
    if (!readMem(bytes, dos) || dos.e_magic != IMAGE_DOS_SIGNATURE || dos.e_lfanew < 0 || dos.e_lfanew > 65536)
        return ERROR_BAD_EXE_FORMAT;
    IMAGE_NT_HEADERS64 header{};
    if (!readMem(bytes + dos.e_lfanew, header) || header.Signature != IMAGE_NT_SIGNATURE ||
        header.FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 || header.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
        header.OptionalHeader.SizeOfImage > 16 * 1024 * 1024) {
        return ERROR_BAD_EXE_FORMAT;
    }
    const auto size = header.OptionalHeader.SizeOfImage;
    auto within = [size](uint64_t at, uint64_t count) { return at < size && count <= size - at; };
    const auto directory = header.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!directory.Size || !within(directory.VirtualAddress, directory.Size) || directory.Size > 65536)
        return ERROR_BAD_EXE_FORMAT;
    void** slot{};
    for (uint32_t offset = 0; offset + sizeof(IMAGE_IMPORT_DESCRIPTOR) <= directory.Size; offset += sizeof(IMAGE_IMPORT_DESCRIPTOR)) {
        IMAGE_IMPORT_DESCRIPTOR entry{};
        if (!readMem(bytes + directory.VirtualAddress + offset, entry)) return ERROR_NOACCESS;
        if (!entry.Name) break;
        if (!entry.OriginalFirstThunk || !entry.FirstThunk) return ERROR_BAD_EXE_FORMAT;
        for (uint32_t i = 0; i < 4096; ++i) {
            const auto source = entry.OriginalFirstThunk + i * 8ull, target = entry.FirstThunk + i * 8ull;
            if (!within(source, 8) || !within(target, 8)) return ERROR_BAD_EXE_FORMAT;
            IMAGE_THUNK_DATA64 thunk{};
            if (!readMem(bytes + source, thunk)) return ERROR_NOACCESS;
            if (!thunk.u1.AddressOfData) break;
            if (IMAGE_SNAP_BY_ORDINAL64(thunk.u1.Ordinal)) continue;
            if (!within(thunk.u1.AddressOfData, 2 + sizeof("CreateFile2"))) return ERROR_BAD_EXE_FORMAT;
            char name[sizeof("CreateFile2")]{};
            SIZE_T count{};
            if (!ReadProcessMemory(GetCurrentProcess(), bytes + thunk.u1.AddressOfData + 2, name, sizeof(name), &count) || count != sizeof(name))
                return ERROR_NOACCESS;
            if (memcmp(name, "CreateFile2", sizeof(name))) continue;
            if (slot) return ERROR_DUP_NAME;
            slot = reinterpret_cast<void**>(bytes + target);
        }
    }
    void* expectedVoid = reinterpret_cast<void*>(expectedOpen);
    void* current{};
    if (!slot || !readMem(slot, current) || current != expectedVoid || expectedVoid != GetProcAddress(GetModuleHandleW(L"kernelbase.dll"), "CreateFile2"))
        return ERROR_REVISION_MISMATCH;
    DWORD previous{}, ignored{};
    if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &previous)) return GetLastError();
    const bool changed = InterlockedCompareExchangePointer(slot, reinterpret_cast<void*>(replacementOpen), expectedVoid) == expectedVoid;
    const bool restored = VirtualProtect(slot, sizeof(void*), previous, &ignored) != 0;
    if (!changed || !restored) {
        const auto error = restored ? ERROR_BUSY : GetLastError();
        if (changed && VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &ignored)) {
            InterlockedCompareExchangePointer(slot, expectedVoid, reinterpret_cast<void*>(replacementOpen));
            VirtualProtect(slot, sizeof(void*), previous, &ignored);
        }
        return error;
    }
    outStamp = header.FileHeader.TimeDateStamp;
    outImageBytes = size;
    outImportRva = static_cast<uint32_t>(reinterpret_cast<unsigned char*>(slot) - bytes);
    RecordBridgeEvent("movie.router-installed", L"bink/*.bk2");
    return ERROR_SUCCESS;
}

} // namespace

DWORD ReadMovieInputFromHandle(HANDLE assetHandle, uint64_t assetSize, const wchar_t* path, asar::MovieInput& out) {
    const auto input = ReOpenFile(assetHandle, GENERIC_READ, FILE_SHARE_READ, FILE_FLAG_SEQUENTIAL_SCAN);
    if (input == INVALID_HANDLE_VALUE) return GetLastError();
    std::array<unsigned char, 3120> header{};
    DWORD bytes{};
    const auto ok = ReadFile(input, header.data(), static_cast<DWORD>(header.size()), &bytes, nullptr);
    const auto error = GetLastError();
    CloseHandle(input);
    if (!ok) return error;
    asar::movie::Metadata metadata{};
    if (!asar::movie::ReadMetadata(std::span(header).first(bytes), assetSize, metadata)) return ERROR_INVALID_DATA;
    std::string name;
    for (size_t i = 0; path[i] != 0; ++i) name.push_back(static_cast<char>(path[i]));
    out = {std::move(name), metadata};
    return ERROR_SUCCESS;
}

DWORD HandleAudioProbe(
    ProbeFrame& frame,
    unsigned char* image,
    bool active,
    HANDLE packagePck,
    HANDLE dialogueFile,
    uint64_t dialogueSize,
    AudioProbeState& state) {
    if (!active || frame.requested > 1 || packagePck == INVALID_HANDLE_VALUE || dialogueFile == INVALID_HANDLE_VALUE)
        return ERROR_NOT_READY;
    if (frame.requested == 1) {
        constexpr unsigned char loader[]{0x4c,0x8b,0xdc,0x49,0x89,0x5b,0x08,0x49,0x89,0x6b,0x10,0x49,0x89,0x73,0x18,0x49,0x89,0x7b,0x20,0x41,0x56,0x48,0x83,0xec,0x70};
        constexpr unsigned char accepted[]{0x8b,0xd0,0x83,0xf8,0x01,0x74,0x05,0x83,0xf8,0x16,0x75,0x3b};
        constexpr unsigned char list[]{0x48,0x8b,0x9a,0x50,0x06,0x00,0x00};
        constexpr unsigned char selector[]{0x40,0x53,0x48,0x83,0xec,0x20,0x33,0xc0,0x48,0x8b,0xd9,0x66,0x89,0x41,0x08,0x48,0x8b,0x49,0x10};
        constexpr unsigned char languageMissing[]{0xb8,0x16,0x00,0x00,0x00,0x48,0x83,0xc4,0x20,0x5b,0xc3};
        if (memcmp(image + asar::AudioLoadRva, loader, sizeof(loader)) ||
            memcmp(image + 0xa3f9ba, accepted, sizeof(accepted)) || memcmp(image + 0xa3f8ba, list, sizeof(list)) ||
            memcmp(image + asar::AudioLanguageRva, selector, sizeof(selector)) ||
            memcmp(image + 0xaaf330, languageMissing, sizeof(languageMissing))) {
            return ERROR_REVISION_MISMATCH;
        }
        if (state.phase.load()) return ERROR_ALREADY_INITIALIZED;
        if (dialogueSize < 44 || dialogueSize > 44 + 128 * 4) return ERROR_INVALID_DATA;
        const auto file = ReOpenFile(dialogueFile, GENERIC_READ, FILE_SHARE_READ, 0);
        if (file == INVALID_HANDLE_VALUE) return GetLastError();
        std::vector<unsigned char> bytes(static_cast<size_t>(dialogueSize));
        DWORD read{};
        const auto readOk = ReadFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr);
        CloseHandle(file);
        uint32_t version{}, count{};
        memcpy(&version, bytes.data() + 4, 4);
        memcpy(&count, bytes.data() + 8, 4);
        if (!readOk || read != bytes.size() || memcmp(bytes.data(), "H5DA", 4) || version != 1 || count > 128 || bytes.size() != 44 + count * 4ull)
            return ERROR_INVALID_DATA;
        std::vector<uint32_t> banks;
        for (uint32_t i = 0; i < count; ++i) {
            uint32_t bank{};
            memcpy(&bank, bytes.data() + 44 + i * 4, 4);
            if (!bank || bank == UINT32_MAX || (!banks.empty() && bank <= banks.back())) return ERROR_INVALID_DATA;
            banks.push_back(bank);
        }
        if (!asar::ConfigureCampaignDialogueBanks(banks)) return ERROR_REVISION_MISMATCH;
        uint32_t expected{};
        if (!state.phase.compare_exchange_strong(expected, 1)) return ERROR_ALREADY_INITIALIZED;
        gAudioArgs = {image, &state};
        const auto worker = CreateThread(nullptr, 0, audioWorker, nullptr, 0, nullptr);
        if (!worker) { state.fault.store(GetLastError()); state.phase.store(3); } else CloseHandle(worker);
    }
    const auto dialogue = asar::ObserveCampaignDialogueBanks();
    if (state.phase.load() == 4 || state.phase.load() == 2) {
        if (dialogue.fault) { state.fault.store(dialogue.fault); state.phase.store(3); }
        else state.phase.store(dialogue.loaded == dialogue.required ? 2u : 4u);
    }
    const auto data = BuildAudioStatusJson(state.phase.load(), state.fault.load(), state.result.load(), state.packageId.load(), state.languageResult.load());
    memcpy(frame.bytes, data.data(), data.size());
    frame.returned = static_cast<uint32_t>(data.size());
    return 0;
}

DWORD HandleMovieProbe(
    ProbeFrame& frame,
    bool active,
    bool hasIntroMovie,
    BridgeOpenFn expectedOpen,
    BridgeOpenFn replacementOpen,
    MovieProbeState& state) {
    if (!active || frame.requested > 1 || !hasIntroMovie) return ERROR_NOT_READY;
    if (frame.requested == 1) {
        uint32_t expected{};
        if (!state.phase.compare_exchange_strong(expected, 1)) return ERROR_ALREADY_INITIALIZED;
        uint32_t stamp{}, imgBytes{}, rva{};
        const auto error = installMovieRouterIatPatch(expectedOpen, replacementOpen, stamp, imgBytes, rva);
        state.stamp.store(stamp);
        state.imageBytes.store(imgBytes);
        state.importRva.store(rva);
        state.fault.store(error);
        state.phase.store(error ? 3u : 2u);
    }
    const auto data = BuildMovieStatusJson(state.phase.load(), state.fault.load(), state.opens.load(),
        state.stamp.load(), state.imageBytes.load(), state.importRva.load());
    memcpy(frame.bytes, data.data(), data.size());
    frame.returned = static_cast<uint32_t>(data.size());
    return 0;
}

} // namespace asar::campaign

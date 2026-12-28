#include "NativeTests.h"

#include "AbiContracts.h"
#include "ImageProfiles.h"
#include "ForgeProbeModulePolicy.h"
#include "GpuResourceObservation.h"
#include "NativePatchSet.h"
#include "PerfOverlay.h"
#include "RemoteCallPlmGuard.h"

#include <array>
#include <cstring>
#include <limits>
#include <string_view>
#include <thread>

namespace {
struct MappedModule {
    HMODULE value;
    explicit MappedModule(const std::filesystem::path& path, DWORD flags = DONT_RESOLVE_DLL_REFERENCES)
        : value(LoadLibraryExW(path.c_str(), nullptr, flags)) {
        check(value != nullptr, "Load local build product");
    }
    ~MappedModule() { FreeLibrary(value); }
    MappedModule(const MappedModule&) = delete;
    MappedModule& operator=(const MappedModule&) = delete;
};

void checkExports(HMODULE module, std::initializer_list<const char*> names) {
    IMAGE_NT_HEADERS64 headers{};
    check(asar::profiles::ReadAmd64Pe(module, headers), "AMD64 build product");
    const auto& section = headers.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
    check(section.VirtualAddress != 0 && section.Size >= sizeof(IMAGE_EXPORT_DIRECTORY), "PE export directory");
    const auto* exports = reinterpret_cast<const IMAGE_EXPORT_DIRECTORY*>(
        reinterpret_cast<const unsigned char*>(module) + section.VirtualAddress);
    check(exports->NumberOfNames == names.size(), "Exact named export count");
    for (const char* name : names) check(GetProcAddress(module, name) != nullptr, name);
}

void testDredOptIn() {
    constexpr wchar_t variable[] = L"ASARNEXUS_ENABLE_DRED";
    wchar_t previous[32768]{};
    SetLastError(ERROR_SUCCESS);
    const auto length = GetEnvironmentVariableW(variable, previous, static_cast<DWORD>(std::size(previous)));
    const auto error = GetLastError();
    check(length < std::size(previous) && (length || error == ERROR_SUCCESS || error == ERROR_ENVVAR_NOT_FOUND),
        "Read the original DRED environment setting");
    struct RestoreEnvironment {
        const wchar_t* name;
        const wchar_t* value;
        ~RestoreEnvironment() { SetEnvironmentVariableW(name, value); }
    } restore{variable, !length && error == ERROR_ENVVAR_NOT_FOUND ? nullptr : previous};

    for (const wchar_t* value : {static_cast<const wchar_t*>(nullptr), L"", L"0", L"01", L"1 ", L"true"}) {
        check(SetEnvironmentVariableW(variable, value), "Set DRED opt-in negative fixture");
        check(!asar::ShouldEnableDredFromEnvironment(), "DRED stays off without the exact opt-in value");
    }
    check(SetEnvironmentVariableW(variable, L"1"), "Set DRED opt-in positive fixture");
    check(asar::ShouldEnableDredFromEnvironment(), "DRED is enabled for the exact value 1");
}

void testCommittedResourceObservation() {
    static HRESULT nativeStatus;
    static unsigned nativeCalls, observerReads, captureCalls;
    static asar::GpuObservation recorded;
    nativeCalls = observerReads = captureCalls = 0;
    const asar::CommittedCreate create = [](ID3D12Device*, const D3D12_HEAP_PROPERTIES*, D3D12_HEAP_FLAGS,
        const D3D12_RESOURCE_DESC*, D3D12_RESOURCE_STATES, const D3D12_CLEAR_VALUE*, REFIID, void**) -> HRESULT {
        ++nativeCalls;
        SetLastError(ERROR_NOT_READY);
        return nativeStatus;
    };
    const auto currentObserver = []() noexcept -> asar::CaptureGpu {
        ++observerReads;
        return [](const asar::GpuObservation* observation) -> DWORD {
            ++captureCalls;
            recorded = *observation;
            SetLastError(ERROR_INVALID_DATA);
            return ERROR_SUCCESS;
        };
    };

    for (const HRESULT expected : {S_OK, S_FALSE, E_OUTOFMEMORY}) {
        nativeStatus = expected;
        const auto status = asar::ObserveCommittedResource(create, currentObserver, nullptr, nullptr,
            D3D12_HEAP_FLAG_NONE, nullptr, D3D12_RESOURCE_STATE_COMMON, nullptr, __uuidof(ID3D12Resource), nullptr, nullptr);
        check(GetLastError() == ERROR_NOT_READY && status == expected, "Preserve resource creation HRESULT and last error");
        const unsigned expectedCalls = FAILED(expected) ? 1 : 0;
        check(observerReads == expectedCalls && captureCalls == expectedCalls,
            "Read and call the GPU observer only on resource creation failure");
    }
    check(nativeCalls == 3 && recorded.operation == 1 && recorded.status == E_OUTOFMEMORY,
        "Invoke the original once per call and report the original failure");
}

void checkImageProfiles() {
    using namespace asar::profiles;
    alignas(IMAGE_NT_HEADERS64) std::array<unsigned char, 4096> bytes{};
    auto& dos = *reinterpret_cast<IMAGE_DOS_HEADER*>(bytes.data());
    dos.e_magic = IMAGE_DOS_SIGNATURE;
    dos.e_lfanew = 128;
    auto& nt = *reinterpret_cast<IMAGE_NT_HEADERS64*>(bytes.data() + dos.e_lfanew);
    nt.Signature = IMAGE_NT_SIGNATURE;
    nt.FileHeader.Machine = IMAGE_FILE_MACHINE_AMD64;
    nt.FileHeader.SizeOfOptionalHeader = sizeof(IMAGE_OPTIONAL_HEADER64);
    nt.OptionalHeader.Magic = IMAGE_NT_OPTIONAL_HDR64_MAGIC;
    for (const auto identity : {kForgeExe, kForgeXboxWrapperDll, kForgeServiceLinkDll,
        kForgeNetProtocolDll, kLocalDsExe, kLocalDsServiceLink, kLocalDsNetProtocol}) {
        nt.FileHeader.TimeDateStamp = identity.timeDateStamp;
        nt.OptionalHeader.SizeOfImage = identity.sizeOfImage;
        check(MatchesAmd64Pe(bytes.data(), identity), "Exact PE identity");
        ++nt.FileHeader.TimeDateStamp;
        check(!MatchesAmd64Pe(bytes.data(), identity), "Fingerprint mismatch");
    }
    nt.FileHeader.TimeDateStamp = kForgeExe.timeDateStamp;
    nt.OptionalHeader.SizeOfImage = kForgeExe.sizeOfImage;
    nt.FileHeader.Machine = IMAGE_FILE_MACHINE_I386;
    check(!MatchesAmd64Pe(bytes.data(), kForgeExe), "Reject x86");
    nt.FileHeader.Machine = 0;
    check(!MatchesAmd64Pe(bytes.data(), kForgeExe), "Reject zero machine");
    nt.FileHeader.Machine = IMAGE_FILE_MACHINE_AMD64;
    nt.OptionalHeader.Magic = 0;
    check(!MatchesAmd64Pe(bytes.data(), kForgeExe), "Reject zero magic");
}

void checkPatchRollback() {
    SYSTEM_INFO info{};
    GetSystemInfo(&info);
    struct Reservation {
        unsigned char* data;
        ~Reservation() { if (data) VirtualFree(data, 0, MEM_RELEASE); }
    } pages{static_cast<unsigned char*>(
        VirtualAlloc(nullptr, 2ull * info.dwPageSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE))};
    check(pages.data != nullptr, "Allocate patch fixture");
    auto* second = pages.data + info.dwPageSize;
    constexpr unsigned char before[]{0x90, 0x90, 0x90, 0x90, 0x90};
    memcpy(pages.data, before, sizeof(before));
    memcpy(second, before, sizeof(before));

    asar::NativePatchSet patches;
    check(patches.AllocateNear(pages.data) == ERROR_SUCCESS, "Allocate relays");
    const unsigned char wrong[]{1, 2, 3, 4, 5};
    check(patches.Redirect(pages.data, wrong, second) == ERROR_REVISION_MISMATCH && patches.sites.empty(),
        "Changed leading bytes leave no staged patches");
    check(patches.Redirect(pages.data, before, second) == ERROR_SUCCESS &&
        patches.Redirect(second, before, pages.data) == ERROR_SUCCESS &&
        patches.Seal() == ERROR_SUCCESS, "Stage two patches");
    DWORD old{};
    check(VirtualProtect(second, info.dwPageSize, PAGE_READONLY, &old), "Protect second site");
    check(patches.Commit() == ERROR_NOACCESS, "Commit faults at the second site");
    check(patches.Rollback() == ERROR_SUCCESS && !memcmp(pages.data, before, sizeof(before)) &&
        !memcmp(second, before, sizeof(before)), "Restore first site without writing the second");
    check(VirtualProtect(second, info.dwPageSize, old, &old) &&
        patches.Commit() == ERROR_SUCCESS && pages.data[0] == 0xe9 &&
        patches.Rollback() == ERROR_SUCCESS && pages.data[0] == 0x90, "Retry and roll back");

    // NativePatchSet::Pointer safely rejects unreadable memory via SEH and ExchangeInstruction swaps atomically.
    {
        asar::NativePatchSet pointerPatches;
        auto* unreadable = reinterpret_cast<void**>(static_cast<uintptr_t>(0x1000));
        check(pointerPatches.Pointer(unreadable, pages.data, second) == ERROR_NOACCESS,
            "NativePatchSet::Pointer returns ERROR_NOACCESS on unreadable slot");
        uint64_t slotValue = 0x1122334455667788ull;
        memcpy(pages.data + 64, &slotValue, sizeof(slotValue));
        check(asar::NativePatchSet::ExchangeInstruction(
                pages.data + 64, 8, slotValue, 0x8877665544332211ull) == ERROR_SUCCESS,
            "NativePatchSet::ExchangeInstruction swaps 8-byte instruction safely");
        uint64_t updated{};
        memcpy(&updated, pages.data + 64, sizeof(updated));
        check(updated == 0x8877665544332211ull, "ExchangeInstruction wrote new 8-byte value");
    }
}

void checkPlm() {
    bool remoteCalled{};
    const asar::PlmPackageOps ops{
        [](const wchar_t*, int32_t* state, void*) noexcept -> HRESULT {
            *state = static_cast<int32_t>(asar::PlmExecutionState::Suspended);
            return S_OK;
        }, nullptr, nullptr, nullptr};
    uint32_t request[4]{};
    std::vector<unsigned char> reply;
    const auto error = asar::GuardedRemoteCall(nullptr, 0, request, sizeof(request), &reply,
        L"offline-fixture", &ops,
        [](HANDLE, uintptr_t, const void*, size_t, std::vector<unsigned char>*, void* context) -> DWORD {
            *static_cast<bool*>(context) = true;
            return ERROR_SUCCESS;
        }, &remoteCalled);
    DWORD frameError{};
    if (reply.size() == sizeof(request)) memcpy(&frameError, reply.data() + 12, sizeof(frameError));
    check(!remoteCalled && error == ERROR_PROCESS_IS_PROTECTED && frameError == ERROR_PROCESS_IS_PROTECTED,
        "Suspended package never reaches the remote call");

    // Terminated package must also fail closed with ERROR_PROCESS_ABORTED without invoking remote call.
    remoteCalled = false;
    const asar::PlmPackageOps terminatedOps{
        [](const wchar_t*, int32_t* state, void*) noexcept -> HRESULT {
            *state = static_cast<int32_t>(asar::PlmExecutionState::Terminated);
            return S_OK;
        }, nullptr, nullptr, nullptr};
    reply.clear();
    const auto termError = asar::GuardedRemoteCall(nullptr, 0, request, sizeof(request), &reply,
        L"offline-fixture", &terminatedOps,
        [](HANDLE, uintptr_t, const void*, size_t, std::vector<unsigned char>*, void* context) -> DWORD {
            *static_cast<bool*>(context) = true;
            return ERROR_SUCCESS;
        }, &remoteCalled);
    frameError = 0;
    if (reply.size() == sizeof(request)) memcpy(&frameError, reply.data() + 12, sizeof(frameError));
    check(!remoteCalled && termError == ERROR_PROCESS_ABORTED && frameError == ERROR_PROCESS_ABORTED,
        "Terminated package never reaches the remote call");
}

void checkPerfOverlay() {
    check(asar::abi::IsProbeOpcode(50u) && asar::abi::IsProbeOpcode(51u), "Opcodes 50/51 enabled in ABI");
    asar::PerfOverlayOptions opts{};
    check(sizeof(opts) == 16 && asar::ValidPerfOverlayOptions(opts), "Default PerfOverlayOptions valid (Off+F4)");
    opts.mode = 3;
    check(!asar::ValidPerfOverlayOptions(opts), "Reject mode > 2");
    opts.mode = 1;
    opts.toggleKey = 0x41; // 'A'
    check(!asar::ValidPerfOverlayOptions(opts), "Reject non-F1..F12 toggleKey");
    opts.toggleKey = 0;
    check(asar::ValidPerfOverlayOptions(opts), "Allow toggleKey=0 (None)");
    opts.toggleKey = 0x70;
    check(asar::ValidPerfOverlayOptions(opts), "Allow VK_F1");
    opts.toggleKey = 0x7B;
    check(asar::ValidPerfOverlayOptions(opts), "Allow VK_F12");
    opts.reserved0 = 1;
    check(!asar::ValidPerfOverlayOptions(opts), "Reject non-zero reserved0");
    opts.reserved0 = 0;
    opts.reserved1 = 1;
    check(!asar::ValidPerfOverlayOptions(opts), "Reject non-zero reserved1");
    opts.reserved1 = 0;
    opts.magic = 0x12345678u;
    check(!asar::ValidPerfOverlayOptions(opts), "Reject bad magic");

    opts = asar::PerfOverlayOptions{};
    check(asar::ConfigurePerfOverlay(opts) == ERROR_SUCCESS, "Configure Off + F4");
    check(asar::ShouldTogglePerfOverlayKey(0x73u) && !asar::ShouldTogglePerfOverlayKey(0x74u), "F4 hotkey match");
    check(asar::CurrentPerfOverlayMode() == 0u &&
        asar::CyclePerfOverlayMode() == 1u &&
        asar::CyclePerfOverlayMode() == 2u &&
        asar::CyclePerfOverlayMode() == 0u, "3-state F4 cycle 0->1->2->0");

    opts.toggleKey = 0;
    check(asar::ConfigurePerfOverlay(opts) == ERROR_SUCCESS && !asar::ShouldTogglePerfOverlayKey(0x73u) &&
        !asar::ShouldTogglePerfOverlayKey(0u), "Disabled toggleKey never triggers");

    // Formatting: solo, coop with/without SERVER, no INPUT, NaN guard.
    asar::PerfOverlayLines lines{};
    asar::PerfTelemetrySample sample{112.4f, 4.2f, 3.1f, 5.4f, 16.5f, true, false};
    asar::FormatPerfOverlayLines(0, sample, lines);
    check(lines.line1[0] == '\0' && !lines.hasLine2, "Mode 0 produces empty lines");
    asar::FormatPerfOverlayLines(1, sample, lines);
    check(std::string_view(lines.line1) == "FPS 112" && !lines.hasLine2, "Mode 1 renders FPS only");
    asar::FormatPerfOverlayLines(2, sample, lines);
    check(std::string_view(lines.line1) == "FPS 112" && lines.hasLine2 &&
        std::string_view(lines.line2) == "SIM 4.2ms | REN 3.1ms | GPU 5.4ms | PVS ON" &&
        std::string_view(lines.line2).find("SERVER") == std::string_view::npos &&
        std::string_view(lines.line2).find("INPUT") == std::string_view::npos,
        "Solo FullTelemetry omits SERVER and INPUT");
    sample.coopActive = true;
    sample.pvs = false;
    asar::FormatPerfOverlayLines(2, sample, lines);
    check(std::string_view(lines.line2) == "SIM 4.2ms | REN 3.1ms | GPU 5.4ms | PVS OFF | SERVER 16.5ms",
        "Co-op FullTelemetry appends SERVER when > 0.05ms and PVS OFF");
    sample.serverMs = 0.01f;
    asar::FormatPerfOverlayLines(2, sample, lines);
    check(std::string_view(lines.line2).find("SERVER") == std::string_view::npos,
        "Co-op SERVER <= 0.05ms is trimmed");
    sample.fps = std::numeric_limits<float>::quiet_NaN();
    sample.simMs = std::numeric_limits<float>::infinity();
    asar::FormatPerfOverlayLines(2, sample, lines);
    check(std::string_view(lines.line1) == "FPS 0" &&
        std::string_view(lines.line2).starts_with("SIM 0.0ms"), "Non-finite telemetry sanitized to 0");

    // op 50 & op 51 frame handling without Forge image.
    ProbeFrame frame{};
    frame.magic = kProbeFrameMagic;
    frame.version = kProbeFrameVersion;
    frame.operation = 50;
    frame.requested = sizeof(asar::PerfOverlayOptions);
    asar::PerfOverlayOptions reqOpts{};
    reqOpts.mode = 2;
    reqOpts.toggleKey = 0x73;
    memcpy(frame.bytes, &reqOpts, sizeof(reqOpts));
    check(asar::PerfOverlayRequest(frame, nullptr) == ERROR_SUCCESS && frame.returned > 0, "op 50 configures overlay");
    frame.operation = 51;
    frame.requested = 0;
    frame.returned = 0;
    check(asar::PerfOverlayRequest(frame, nullptr) == ERROR_SUCCESS && frame.returned > 0, "op 51 returns JSON");
    const std::string_view json(reinterpret_cast<const char*>(frame.bytes), frame.returned);
    check(json.find("\"configured\":true") != std::string_view::npos &&
        json.find("\"mode\":2") != std::string_view::npos &&
        json.find("\"toggleKey\":115") != std::string_view::npos, "op 51 JSON reflects configured state");
    frame.requested = 4;
    check(asar::PerfOverlayRequest(frame, nullptr) == ERROR_INVALID_PARAMETER, "op 51 rejects non-zero requested");

    // Sparse virtual Forge PE image for PreparePerfOverlay / Commit / Rollback verification.
    struct SparseImage {
        unsigned char* base{};
        ~SparseImage() { if (base) VirtualFree(base, 0, MEM_RELEASE); }
    } img{static_cast<unsigned char*>(VirtualAlloc(nullptr, 0x01D00000u, MEM_RESERVE, PAGE_NOACCESS))};
    check(img.base != nullptr, "Reserve sparse PE image for PerfOverlay patch test");
    const auto commitWrite = [&](uint32_t rva, const void* src, size_t len) {
        const uintptr_t start = reinterpret_cast<uintptr_t>(img.base + rva) & ~0xFFFull;
        const uintptr_t end = (reinterpret_cast<uintptr_t>(img.base + rva + len) + 0xFFFull) & ~0xFFFull;
        check(VirtualAlloc(reinterpret_cast<void*>(start), end - start, MEM_COMMIT, PAGE_READWRITE) != nullptr,
            "Commit sparse PE page");
        memcpy(img.base + rva, src, len);
    };
    alignas(IMAGE_NT_HEADERS64) std::array<unsigned char, 4096> hdr{};
    auto& dos = *reinterpret_cast<IMAGE_DOS_HEADER*>(hdr.data());
    dos.e_magic = IMAGE_DOS_SIGNATURE;
    dos.e_lfanew = 128;
    auto& nt = *reinterpret_cast<IMAGE_NT_HEADERS64*>(hdr.data() + dos.e_lfanew);
    nt.Signature = IMAGE_NT_SIGNATURE;
    nt.FileHeader.Machine = IMAGE_FILE_MACHINE_AMD64;
    nt.FileHeader.TimeDateStamp = asar::profiles::kForgeExe.timeDateStamp;
    nt.FileHeader.SizeOfOptionalHeader = sizeof(IMAGE_OPTIONAL_HEADER64);
    nt.OptionalHeader.Magic = IMAGE_NT_OPTIONAL_HDR64_MAGIC;
    nt.OptionalHeader.SizeOfImage = asar::profiles::kForgeExe.sizeOfImage;
    commitWrite(0, hdr.data(), hdr.size());

    struct GuardSeed { uint32_t rva; uint8_t n; unsigned char b[12]; };
    constexpr GuardSeed kSeeds[]{
        {0x15CF050u, 9, {0x48, 0x8B, 0xC4, 0x41, 0x56, 0x48, 0x83, 0xEC, 0x60}},
        {0x15CF25Fu, 5, {0xE8, 0x7C, 0x4A, 0xFA, 0xFF}},
        {0x1573CE0u, 5, {0xE9, 0x7B, 0x35, 0x55, 0xFF}},
        {0x0AC7260u, 3, {0xC2, 0x00, 0x00}},
        {0x1569070u, 10, {0x48, 0x89, 0x4C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x30}},
        {0x0AB5400u, 11, {0x48, 0x8D, 0x05, 0x99, 0x44, 0x96, 0x02, 0x48, 0x89, 0x01, 0xC3}},
        {0x0AB7640u, 6, {0x40, 0x53, 0x48, 0x83, 0xEC, 0x20}},
        {0x0AB76F0u, 10, {0x48, 0x8D, 0x05, 0x19, 0x24, 0x96, 0x02, 0x48, 0x89, 0x01}},
        {0x0AB7130u, 8, {0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x33, 0xC0}},
        {0x0AB7160u, 4, {0x89, 0x51, 0x24, 0xC3}},
        {0x0AB6EB0u, 8, {0x41, 0xB0, 0x01, 0xE9, 0x08, 0x00, 0x00, 0x00}},
        {0x0AB7180u, 7, {0x48, 0x83, 0xEC, 0x28, 0x0F, 0x10, 0x02}},
        {0x0AB6850u, 9, {0x40, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x48, 0x8B, 0xD9}},
        {0x1C77C50u, 5, {0xE9, 0x8B, 0x1E, 0x8B, 0xFF}},
        {0x0AB6DE0u, 10, {0x48, 0x85, 0xD2, 0x74, 0x5E, 0x44, 0x0F, 0xBF, 0x4A, 0x02}},
        {0x1569390u, 5, {0xE9, 0x9B, 0xC4, 0x54, 0xFF}},
        {0x0AB52D9u, 7, {0xC7, 0x43, 0x4C, 0x00, 0x00, 0x80, 0x3F}},
        {0x0AB686Eu, 10, {0xF3, 0x0F, 0x59, 0x73, 0x4C, 0xE8, 0xD8, 0x22, 0x00, 0x00}},
    };
    for (const auto& s : kSeeds) commitWrite(s.rva, s.b, s.n);

    // Mutated render/scale ABI guards must fail PreparePerfOverlay cleanly.
    for (const uint32_t rva : {0x1573CE0u, 0x0AB52D9u, 0x0AB686Eu}) {
        const unsigned char saved = img.base[rva];
        img.base[rva] = static_cast<unsigned char>(saved ^ 0xFFu);
        asar::NativePatchSet badPatches;
        check(badPatches.AllocateNear(img.base) == ERROR_SUCCESS, "Allocate near for negative guard test");
        check(asar::PreparePerfOverlay(img.base, badPatches) == ERROR_REVISION_MISMATCH && badPatches.sites.empty(),
            "Mutated PerfOverlay guard byte is rejected");
        img.base[rva] = saved;
    }

    asar::NativePatchSet patches;
    check(patches.AllocateNear(img.base) == ERROR_SUCCESS, "Allocate near for PerfOverlay patch");
    check(asar::PreparePerfOverlay(img.base, patches) == ERROR_SUCCESS && patches.sites.size() == 1 &&
        patches.Seal() == ERROR_SUCCESS, "PreparePerfOverlay stages single 0x15CF25F call redirect");
    check(patches.Commit() == ERROR_SUCCESS && img.base[0x15CF25Fu] == 0xE8, "Commit writes rel32 CALL at 0x15CF25F");
    asar::CommitPerfOverlay();
    asar::RollbackPerfOverlay();
    check(patches.Rollback() == ERROR_SUCCESS &&
        memcmp(img.base + 0x15CF25Fu, kSeeds[1].b, 5) == 0, "Rollback restores original 0x15CF25F call bytes");
    asar::ConfigurePerfOverlay(asar::PerfOverlayOptions{});
}
}

void TestPeAndPatchSafety(const std::filesystem::path& products) {
    checkImageProfiles();
    checkPatchRollback();
    checkPlm();
    checkPerfOverlay();
    testDredOptIn();
    testCommittedResourceObservation();
    using asar::ForgeProbeModuleMatch;
    constexpr std::wstring_view staged = LR"(C:\profile\AsarNexus.ForgeProbe.3de47550284f473b.dll)";
    check(asar::MatchForgeProbeModule(L"ASARNEXUS.FORGEPROBE.3DE47550284F473B.DLL",
        LR"(c:\profile\AsarNexus.ForgeProbe.3de47550284f473b.dll)", staged) == ForgeProbeModuleMatch::Expected,
        "Same-version warm attach reuses the staged ForgeProbe");
    check(asar::MatchForgeProbeModule(L"AsarNexus.ForgeProbe.3d9586c8ab249d1f.dll",
        LR"(C:\profile\AsarNexus.ForgeProbe.3d9586c8ab249d1f.dll)", staged) == ForgeProbeModuleMatch::RestartRequired,
        "A different versioned ForgeProbe prevents a second load");
    check(asar::MatchForgeProbeModule(L"AsarNexus.ForgeProbe.dll",
        LR"(C:\legacy\AsarNexus.ForgeProbe.dll)", staged) == ForgeProbeModuleMatch::RestartRequired &&
        asar::MatchForgeProbeModule(L"AsarNexus.Diagnostics.dll", L"AsarNexus.Diagnostics.dll", staged) ==
            ForgeProbeModuleMatch::Unrelated, "Only the ForgeProbe module family participates in the restart gate");
    const auto config = ActiveBuildConfigDir();
    const auto native = products / L"injector" / config;
    MappedModule diagnostics(native / L"AsarNexus.Diagnostics.dll");
    checkExports(diagnostics.value, {"AsarInitializeGame", "AsarInitialize", "AsarCaptureProcessExit",
        "AsarRecordGameEvent", "AsarGetFreeTypeGuardState", "AsarStopTelemetry", "AsarGetPlmSuspendState",
        "AsarIsInPlmSuspendWindow", "AsarClearPlmSuspendWindow", "AsarEnableDeviceRemovedExtendedData",
        "AsarObserveGpuCall", "AsarCaptureGraphicsPipeline", "AsarCaptureMaterialBank",
        "AsarWriteDiagnosticEvent", "AsarCaptureEngineEvent"});
    MappedModule shaderTools(native / L"AsarNexus.ShaderTools.dll");
    checkExports(shaderTools.value, {"AsarShaderHash", "AsarShaderOpen", "AsarShaderClose", "AsarShaderValidateSession"});
    {
        MappedModule ds(products / L"bin" / config / L"AsarNexus.DsProbe.dll");
        checkExports(ds.value, {"AsarLocalDsInitializeEarly", "DsProbeReportCounter"});
    }
    MappedModule forge(native / L"AsarNexus.ForgeProbe.dll", 0);
    checkExports(forge.value, {"AsarProbe", "AsarStartProbePipe", "AsarProbeDisplayContract",
        "AsarMaterialPinStreamingState", "H5Registry"});
    const auto probe = reinterpret_cast<DWORD(WINAPI*)(ProbeFrame*) noexcept>(GetProcAddress(forge.value, "AsarProbe"));
    ProbeFrame frame{};
    frame.magic = kProbeFrameMagic;
    frame.version = kProbeFrameVersion;
    for (uint32_t op : {4u, 21u, 25u, 28u, 29u, 33u, 43u, 44u, 45u, 46u, 47u, 48u}) {
        check(!asar::abi::IsProbeOpcode(op), "Retired opcode rejected by ABI predicate");
        frame.operation = op;
        check(probe(&frame) == ERROR_NOT_SUPPORTED && frame.returned == 0, "Retired opcode is refused");
    }
    frame.operation = 39;
    frame.requested = 12;
    for (uint32_t action = 5; action <= 37; ++action) {
        if (action > 25 && action != 32 && action != 33) continue;
        check(!asar::abi::IsCoopAction(action), "Retired action rejected by ABI predicate");
        memcpy(frame.bytes + 8, &action, sizeof(action));
        check(probe(&frame) == ERROR_NOT_SUPPORTED, "Retired action is refused");
    }
    const uint32_t aslp = 0x504c5341;
    frame.requested = 192;
    memcpy(frame.bytes, &aslp, sizeof(aslp));
    check(probe(&frame) == ERROR_NOT_SUPPORTED, "Legacy ASLP frame is refused");

    // Package identity refusals on op 23, op 12, op 50, and op 51 must also sync frame.error to ERROR_ACCESS_DENIED.
    for (uint32_t op : {23u, 12u, 50u, 51u}) {
        frame = {};
        frame.magic = kProbeFrameMagic;
        frame.version = kProbeFrameVersion;
        frame.operation = op;
        check(probe(&frame) == ERROR_ACCESS_DENIED && frame.error == ERROR_ACCESS_DENIED,
            "Package identity denial writes ERROR_ACCESS_DENIED to frame.error");
    }

    // InjectorHost --activate-localds accepts both 4-arg and 5-arg forms (does not return invalid-arguments=2).
    const auto injector = native / L"AsarNexus.InjectorHost.exe";
    const auto runInjector = [&](const std::wstring& args, std::string& stdoutText, std::string& stderrText) -> DWORD {
        SECURITY_ATTRIBUTES sa{sizeof(sa), nullptr, TRUE};
        HANDLE outRead{}, outWrite{}, errRead{}, errWrite{};
        check(CreatePipe(&outRead, &outWrite, &sa, 0) && CreatePipe(&errRead, &errWrite, &sa, 0), "Create injector pipes");
        TestHandle outR(outRead), errR(errRead);
        check(SetHandleInformation(outR, HANDLE_FLAG_INHERIT, 0) && SetHandleInformation(errR, HANDLE_FLAG_INHERIT, 0), "Pipe inherit");
        STARTUPINFOW si{};
        si.cb = sizeof(si);
        si.dwFlags = STARTF_USESTDHANDLES;
        si.hStdOutput = outWrite;
        si.hStdError = errWrite;
        si.hStdInput = INVALID_HANDLE_VALUE;
        PROCESS_INFORMATION pi{};
        std::wstring cmd = L"\"" + injector.wstring() + L"\" " + args;
        {
            TestHandle outW(outWrite), errW(errWrite);
            check(CreateProcessW(injector.c_str(), cmd.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi),
                "Launch InjectorHost CLI test");
        }
        TestHandle proc(pi.hProcess), th(pi.hThread);
        const auto drain = [](HANDLE h, std::string& dst) {
            char buf[512];
            DWORD got{};
            while (ReadFile(h, buf, sizeof(buf), &got, nullptr) && got) dst.append(buf, got);
        };
        // Drain stderr concurrently so filling the stderr pipe buffer can never deadlock on stdout.
        std::jthread errDrainer([&] { drain(errR, stderrText); });
        drain(outR, stdoutText);
        errDrainer.join();
        check(WaitForSingleObject(proc, 5000) == WAIT_OBJECT_0, "InjectorHost CLI exit");
        DWORD code = 99;
        check(GetExitCodeProcess(proc, &code), "InjectorHost exit code");
        return code;
    };
    {
        std::string out5, err5;
        const auto code5 = runInjector(
            L"--activate-localds Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server 00000000000000000000000000000000 -offline-extra",
            out5, err5);
        check(code5 == 1 && out5.find("\"kind\":\"localds.activate\"") != std::string::npos &&
            out5.find("\"stage\":\"session\"") != std::string::npos,
            "InjectorHost --activate-localds accepts 5 arguments without returning exit code 2");

        std::string out6, err6;
        const auto code6 = runInjector(
            L"--activate-localds Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server 00000000000000000000000000000000 a b",
            out6, err6);
        check(code6 == 2 && err6.find("invalid-arguments") != std::string::npos,
            "InjectorHost --activate-localds still rejects invalid 6th argument");

        std::string outAck, errAck;
        const auto codeAck = runInjector(
            L"--activate-localds Microsoft.Halo5LocalDS_8wekyb3d8bbwe!halo5server 00000000000000000000000000000000 \"-server -lan\" --handoff-ack",
            outAck, errAck);
        check(codeAck == 1 && outAck.find("\"kind\":\"localds.activate\"") != std::string::npos &&
            outAck.find("\"ownershipTransferred\":false") != std::string::npos &&
            outAck.find("\"terminatedByHelper\":false") != std::string::npos,
            "InjectorHost --activate-localds accepts --handoff-ack and reports handoff flags");

        std::string outW32BadArgs, errW32BadArgs;
        const auto codeW32Bad = runInjector(L"--init-localds-win32 123 456", outW32BadArgs, errW32BadArgs);
        check(codeW32Bad == 2 && errW32BadArgs.find("invalid-arguments") != std::string::npos,
            "InjectorHost --init-localds-win32 rejects wrong arg count with exit code 2");

        std::string outW32Dead, errW32Dead;
        const auto codeW32Dead = runInjector(
            L"--init-localds-win32 999999999 123456 C:\\missing\\AsarNexus.DsProbe.dll C:\\missing\\vfs.cfg C:\\missing\\halo5server.exe",
            outW32Dead, errW32Dead);
        check(codeW32Dead == 1 &&
            outW32Dead.find("\"kind\":\"localds.win32.init\"") != std::string::npos &&
            outW32Dead.find("\"ok\":false") != std::string::npos &&
            outW32Dead.find("\"attachPath\":\"win32-suspended-early-init\"") != std::string::npos,
            "InjectorHost --init-localds-win32 returns structured JSON failure on invalid PID");
    }

    // Verify DsProbe DllMain is inert under contaminated env and AsarLocalDsInitializeEarly fails closed.
    {
        SetEnvironmentVariableW(L"ASARNEXUS_DS_VFS_CFG", L"C:\\nonexistent\\invalid_vfs.cfg");
        SetEnvironmentVariableW(L"ASARNEXUS_DS_REPORT", L"1");
        SetEnvironmentVariableW(L"ASARNEXUS_DSL_MODE", L"invalid-mode");
        const HMODULE liveDs = LoadLibraryW((products / L"bin" / config / L"AsarNexus.DsProbe.dll").c_str());
        SetEnvironmentVariableW(L"ASARNEXUS_DS_VFS_CFG", nullptr);
        SetEnvironmentVariableW(L"ASARNEXUS_DS_REPORT", nullptr);
        SetEnvironmentVariableW(L"ASARNEXUS_DSL_MODE", nullptr);
        check(liveDs != nullptr, "DsProbe DllMain must not auto-start or fail under contaminated ASARNEXUS_DS_* environment");
        const auto earlyInit = reinterpret_cast<DWORD(WINAPI*)(LPVOID)>(GetProcAddress(liveDs, "AsarLocalDsInitializeEarly"));
        check(earlyInit != nullptr, "DsProbe exports AsarLocalDsInitializeEarly");
        check(earlyInit(nullptr) == ERROR_INVALID_PARAMETER &&
            earlyInit(const_cast<wchar_t*>(L"")) == ERROR_INVALID_PARAMETER &&
            earlyInit(const_cast<wchar_t*>(L"C:\\nonexistent\\missing_vfs.cfg")) == ERROR_INVALID_DATA,
            "AsarLocalDsInitializeEarly rejects null/empty cfg and non-LocalDS PE stamp with non-zero errors");
        FreeLibrary(liveDs);
    }
}

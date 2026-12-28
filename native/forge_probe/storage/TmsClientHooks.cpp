#include "TmsClientHooks.h"
#include "CampaignBootstrapInternal.h"
#include "CampaignMenuGraphPatcher.h"
#include "ForgeImageProfile.h"
#include "TmsLocalStore.h"
#include <atomic>
#include <chrono>
#include <cstring>
#include <string>
#include <vector>

namespace asar::storage {
namespace {

constexpr uint32_t kFreeUntrackedIatRva = 0x32837D0u;
constexpr uint32_t kAllocUntrackedIatRva = 0x32837D8u;
constexpr uint32_t kIatSlotRvas[4] = {0x32846C8u, 0x32846D0u, 0x32846E8u, 0x32846F0u};
constexpr const char* kWrapperExports[4] = {
    "?TitleStorageManager_SaveBuffer@XboxLiveServicesEngineInterface@XboxLiveServicesWrapper@i343@@QEAAXPEB_W0PEAEJW4eSaveGameType@@AEBV?$function@$$A6AX_NW4eSaveGameType@@@Z@std@@@Z",
    "?TitleStorageManager_LoadBuffer@XboxLiveServicesEngineInterface@XboxLiveServicesWrapper@i343@@QEAAXPEB_WJAEBV?$function@$$A6AXJPEAX_K@Z@std@@@Z",
    "?TitleStorageManager_DeleteContainerByName@XboxLiveServicesEngineInterface@XboxLiveServicesWrapper@i343@@QEAAXPEB_W@Z",
    "?TMS_GetTitleStorageSaveGameMetadata@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SAXAEBV?$tuple@_N@std@@V?$function@$$A6AXV?$STLVector@USaveGameMetadata@XboxLiveServicesWrapper@i343@@V?$STLAllocParams@$00$04@3@V?$STLAllocator@USaveGameMetadata@XboxLiveServicesWrapper@i343@@V?$STLAllocParams@$00$04@3@@3@@i343@@@Z@6@@Z",
};

using SaveBufferFn = void(__fastcall*)(void* engine, const wchar_t* name, const wchar_t* displayName, uint8_t* data, long length, int saveType, const void* cb);
using LoadBufferFn = void(__fastcall*)(void* engine, const wchar_t* name, unsigned int maxLen, const void* cb);
using DeleteContainerFn = void(__fastcall*)(void* engine, const wchar_t* name);
using GetMetadataFn = void(__fastcall*)(const void* tupleBool, const void* cb);

SRWLOCK configLock = SRWLOCK_INIT;
TmsHooksConfig activeConfig{};
std::atomic<uint16_t> lockedModeAtomic{static_cast<uint16_t>(TmsClientMode::Unknown)};
std::atomic<uint32_t> iatMaskAtomic{0};
std::atomic<void*> originals[4]{};
TmsDirtySlots dirtySlots{};
std::atomic<uint32_t> metadataCallCount{0}, loadCallCount{0}, deleteCallCount{0}, passthroughCallCount{0};
uint64_t lastSaveEpochMs{};
TmsMainThreadRefreshState gMainThreadRefresh{};

// Verified Forge 1.194.6192.2 RVAs & prologues for main-thread local TMS refresh + optional remount:
//   0x1C718F0 GetController(int) -> controller*, 0x1C6C770 IsProfileReadOnly(profile*) -> bool,
//   0x1C72E80 GetWritableProfile(controller*) -> profile*, 0x1C58920 RefreshTmsMetadata(profile*, uint8_t),
//   0x1DDDD50 DispatchCampaignUiEventByIndex(int) -> uintptr_t (6 == goto_campaign_solo).
constexpr uint32_t kGetControllerRva = 0x1C718F0u, kIsProfileReadOnlyRva = 0x1C6C770u;
constexpr uint32_t kGetWritableProfileRva = 0x1C72E80u, kRefreshTmsMetadataRva = 0x1C58920u;
constexpr uint32_t kGotoCampaignSoloRva = 0x1DDDD50u;
constexpr uint32_t kUiTransitionBusyRva = 0x2147EC0u;
constexpr unsigned char kGetControllerBytes[] = {0x40, 0x53, 0x48, 0x83, 0xec, 0x20, 0x48, 0x63, 0xd9, 0xe8, 0xb2, 0xf2, 0xff, 0xff};
constexpr unsigned char kIsProfileReadOnlyBytes[] = {0x0f, 0xb7, 0x41, 0x0a, 0x66, 0xc1, 0xe8, 0x0a, 0x24, 0x01, 0xc3};
constexpr unsigned char kGetWritableProfileBytes[] = {0x48, 0x89, 0x5c, 0x24, 0x08, 0x57, 0x48, 0x83, 0xec, 0x30, 0x48, 0x8d, 0x79, 0x08};
constexpr unsigned char kRefreshTmsMetadataBytes[] = {
    0x48, 0x8b, 0xc4, 0x57, 0x48, 0x81, 0xec, 0x90, 0x00, 0x00, 0x00, 0x48, 0xc7, 0x40, 0x88, 0xfe, 0xff, 0xff, 0xff};
constexpr unsigned char kGotoCampaignSoloPrologueBytes[] = {
    0x48, 0x89, 0x5c, 0x24, 0x10, 0x48, 0x89, 0x7c, 0x24, 0x18, 0x55, 0x48, 0x8b, 0xec};
constexpr unsigned char kGotoCampaignSoloBodyBytes[] = {
    0x48, 0x83, 0xec, 0x40, 0x48, 0x8b, 0x05, 0xb7, 0xd7, 0x9d, 0x02, 0x48, 0x33, 0xc4, 0x48, 0x89, 0x45, 0xf8};

bool executableAddress(const void* address) noexcept {
    MEMORY_BASIC_INFORMATION memory{};
    return address && VirtualQuery(address, &memory, sizeof(memory)) &&
        memory.State == MEM_COMMIT && !(memory.Protect & (PAGE_GUARD | PAGE_NOACCESS)) &&
        (memory.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY));
}

bool safeBytesEqual(const unsigned char* address, const unsigned char* expected, size_t size) noexcept {
    __try { return memcmp(address, expected, size) == 0; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool safeReadBytes(const unsigned char* address, unsigned char* dst, size_t size) noexcept {
    __try { memcpy(dst, address, size); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool verifyGotoCampaignSoloEntry(const unsigned char* base) noexcept {
    const unsigned char* entry = base + kGotoCampaignSoloRva;
    if (!safeBytesEqual(entry + sizeof(kGotoCampaignSoloPrologueBytes),
        kGotoCampaignSoloBodyBytes, sizeof(kGotoCampaignSoloBodyBytes))) return false;
    if (safeBytesEqual(entry, kGotoCampaignSoloPrologueBytes, sizeof(kGotoCampaignSoloPrologueBytes))) return true;
    // PrepareCoopReturnDispatchHook redirects bytes 0..13 via NativePatchSet::Redirect
    // (E9 <rel32> + 9x 0x90 -> FF 25 stub) and forwards eventIndex 6 untouched.
    static constexpr unsigned char kRedirectPadNops[9] = {0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90};
    static constexpr unsigned char kIndirectJumpPrefix[6] = {0xff, 0x25, 0x00, 0x00, 0x00, 0x00};
    unsigned char head[5]{};
    if (!safeReadBytes(entry, head, sizeof(head)) || head[0] != 0xe9 ||
        !safeBytesEqual(entry + 5, kRedirectPadNops, sizeof(kRedirectPadNops))) return false;
    int32_t rel{};
    memcpy(&rel, head + 1, sizeof(rel));
    const auto* stub = reinterpret_cast<const unsigned char*>(
        reinterpret_cast<uintptr_t>(entry + 5) + static_cast<intptr_t>(rel));
    return executableAddress(stub) && safeBytesEqual(stub, kIndirectJumpPrefix, sizeof(kIndirectJumpPrefix));
}

bool refreshTmsMetadataSeh(unsigned char* base) noexcept {
    using GetControllerFn = uintptr_t(__fastcall*)(int);
    using IsProfileReadOnlyFn = bool(__fastcall*)(uintptr_t);
    using GetWritableProfileFn = uintptr_t(__fastcall*)(uintptr_t);
    using RefreshTmsMetadataFn = void(__fastcall*)(uintptr_t, uint8_t);
    __try {
        const auto controller = reinterpret_cast<GetControllerFn>(base + kGetControllerRva)(0);
        if (!controller) return false;
        if (reinterpret_cast<IsProfileReadOnlyFn>(base + kIsProfileReadOnlyRva)(controller + 8)) return false;
        const auto profile = reinterpret_cast<GetWritableProfileFn>(base + kGetWritableProfileRva)(controller);
        if (!profile) return false;
        reinterpret_cast<RefreshTmsMetadataFn>(base + kRefreshTmsMetadataRva)(profile, 1u);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool isReadyToRemountTheaterLobby(unsigned char* base) noexcept {
    if (!base || asar::campaign::GetMenuPatchPhase() < 4) return false;
    try {
        if (asar::campaign::BootstrapValue<uint32_t>(reinterpret_cast<uintptr_t>(base) + 0x6415d98) != 0) return false;
        const auto menu = asar::campaign::BootstrapInspect();
        if (menu.name != asar::campaign::BootstrapMenuHash("theater_lobby") ||
            !asar::campaign::BootstrapScreenReady(menu.screen)) return false;

        const auto* busyEntry = base + kUiTransitionBusyRva;
        DWORD64 imageBase{};
        const auto* fn = RtlLookupFunctionEntry(reinterpret_cast<DWORD64>(busyEntry), &imageBase, nullptr);
        if (!fn || imageBase != reinterpret_cast<DWORD64>(base) ||
            fn->BeginAddress != kUiTransitionBusyRva || !executableAddress(busyEntry)) return false;
        using UiTransitionBusyFn = bool(__fastcall*)();
        return !reinterpret_cast<UiTransitionBusyFn>(busyEntry)();
    } catch (...) {
        return false;
    }
}

bool invokeGotoCampaignSoloSeh(unsigned char* base) noexcept {
    using GotoCampaignSoloFn = uintptr_t(__fastcall*)(int);
    __try { (void)reinterpret_cast<GotoCampaignSoloFn>(base + kGotoCampaignSoloRva)(6); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool validProductionImage(unsigned char* base) noexcept {
    if (!asar::VerifyForgePeHeaders(base)) return false;
    __try {
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
        return nt->OptionalHeader.Magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC &&
            nt->OptionalHeader.AddressOfEntryPoint == asar::kForgeEntryPoint;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool safeReadSlot(void* const* slot, void*& value) noexcept {
    __try { value = *slot; return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool safeReadCString(const wchar_t* src, wchar_t* dst, size_t maxChars) noexcept {
    if (!src || !maxChars) return false;
    __try {
        size_t i = 0;
        while (i + 1 < maxChars && src[i] != 0) { dst[i] = src[i]; ++i; }
        dst[i] = 0;
        return src[i] == 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        dst[0] = 0;
        return false;
    }
}

struct MetadataCallArgs { void* funcBytes; ForgeSaveMetadataVectorAbi* vec; };
bool callMetadataCbSeh(MetadataCallArgs* args) noexcept {
    __try {
        auto* bytes = static_cast<unsigned char*>(args->funcBytes);
        if (!bytes) return true;
        void* impl = *reinterpret_cast<void**>(bytes + 0x38);
        if (impl) {
            void** vt = *reinterpret_cast<void***>(impl);
            reinterpret_cast<void(__fastcall*)(void*, ForgeSaveMetadataVectorAbi*)>(vt[2])(impl, args->vec);
        }
        void* implAfter = *reinterpret_cast<void**>(bytes + 0x38);
        if (implAfter) {
            void** vtAfter = *reinterpret_cast<void***>(implAfter);
            reinterpret_cast<void(__fastcall*)(void*, bool)>(vtAfter[4])(implAfter, implAfter != bytes);
            *reinterpret_cast<void**>(bytes + 0x38) = nullptr;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

struct LoadCallArgs { const void* funcBytes; long length; void* data; size_t size; };
bool callLoadCbSeh(LoadCallArgs* args) noexcept {
    __try {
        const auto* bytes = static_cast<const unsigned char*>(args->funcBytes);
        if (!bytes) return true;
        void* impl = *reinterpret_cast<void* const*>(bytes + 0x38);
        if (!impl) return true;
        void** vt = *reinterpret_cast<void***>(impl);
        long len = args->length;
        void* ptr = args->data;
        size_t sz = args->size;
        reinterpret_cast<void(__fastcall*)(void*, long*, void**, size_t*)>(vt[2])(impl, &len, &ptr, &sz);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

struct SaveCallArgs { const void* funcBytes; bool ok; int saveType; };
bool callSaveCbSeh(SaveCallArgs* args) noexcept {
    __try {
        const auto* bytes = static_cast<const unsigned char*>(args->funcBytes);
        if (!bytes) return true;
        void* impl = *reinterpret_cast<void* const*>(bytes + 0x38);
        if (!impl) return true;
        void** vt = *reinterpret_cast<void***>(impl);
        uint8_t okByte = args->ok ? 1u : 0u;
        int st = args->saveType;
        reinterpret_cast<void(__fastcall*)(void*, uint8_t*, int*)>(vt[2])(impl, &okByte, &st);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

bool tryCaptureLocalConfig(uint64_t& outXuid, std::wstring& outRoot) noexcept {
    AcquireSRWLockShared(&configLock);
    const bool valid = activeConfig.lockedMode == TmsClientMode::LocalOnly &&
        activeConfig.expectedXuid != 0 && activeConfig.localRoot[0] != L'\0';
    outXuid = valid ? activeConfig.expectedXuid : 0;
    if (valid) outRoot.assign(activeConfig.localRoot);
    ReleaseSRWLockShared(&configLock);
    return valid;
}

bool tryResolveLocalCoopSlot(
    const wchar_t* name, uint64_t& xuid, std::wstring& root, int& slotId, const wchar_t*& relW) noexcept {
    wchar_t nameBuf[512]{};
    return tryCaptureLocalConfig(xuid, root) &&
        safeReadCString(name, nameBuf, 512) &&
        TryNormalizeCoopSlotName(nameBuf, &slotId, &relW, nullptr);
}

void __fastcall hookSaveBuffer(
    void* engine, const wchar_t* name, const wchar_t* displayName,
    uint8_t* data, long length, int saveType, const void* cb) noexcept {
    uint64_t xuid = 0; std::wstring root; int slotId = 0; const wchar_t* relW = nullptr;
    if (tryResolveLocalCoopSlot(name, xuid, root, slotId, relW)) {
        bool ok = false;
        if (data && length > 0 && static_cast<size_t>(length) <= kMaxLocalBlobBytes) {
            wchar_t dispBuf[4096]{};
            const std::string dispUtf8 = safeReadCString(displayName, dispBuf, 4096)
                ? WideToUtf8(dispBuf) : std::string("{}");
            if (WriteLocalSlotAtomic(root.c_str(), xuid, relW, data, static_cast<size_t>(length), dispUtf8)) {
                const auto epochMs = static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::milliseconds>(
                    std::chrono::system_clock::now().time_since_epoch()).count());
                AcquireSRWLockExclusive(&configLock);
                if (activeConfig.expectedXuid == xuid && _wcsicmp(activeConfig.localRoot, root.c_str()) == 0) {
                    dirtySlots.MarkSaved(static_cast<unsigned>(slotId - 5));
                    lastSaveEpochMs = epochMs;
                }
                ReleaseSRWLockExclusive(&configLock);
                ok = true;
            }
        }
        SaveCallArgs args{cb, ok, saveType};
        (void)callSaveCbSeh(&args);
        return;
    }
    passthroughCallCount.fetch_add(1, std::memory_order_acq_rel);
    auto* orig = reinterpret_cast<SaveBufferFn>(originals[0].load(std::memory_order_acquire));
    if (orig) orig(engine, name, displayName, data, length, saveType, cb);
    else { SaveCallArgs args{cb, false, saveType}; (void)callSaveCbSeh(&args); }
}

void __fastcall hookLoadBuffer(void* engine, const wchar_t* name, unsigned int maxLen, const void* cb) noexcept {
    uint64_t xuid = 0; std::wstring root; int slotId = 0; const wchar_t* relW = nullptr;
    if (tryResolveLocalCoopSlot(name, xuid, root, slotId, relW)) {
        loadCallCount.fetch_add(1, std::memory_order_acq_rel);
        std::vector<uint8_t> bytes;
        (void)ReadLocalSlotBytes(root.c_str(), xuid, relW, maxLen, bytes);
        LoadCallArgs args{cb, bytes.empty() ? 0L : static_cast<long>(bytes.size()),
            bytes.empty() ? nullptr : bytes.data(), bytes.size()};
        (void)callLoadCbSeh(&args);
        return;
    }
    passthroughCallCount.fetch_add(1, std::memory_order_acq_rel);
    auto* orig = reinterpret_cast<LoadBufferFn>(originals[1].load(std::memory_order_acquire));
    if (orig) orig(engine, name, maxLen, cb);
    else { LoadCallArgs args{cb, 0L, nullptr, 0}; (void)callLoadCbSeh(&args); }
}

void __fastcall hookDeleteContainer(void* engine, const wchar_t* name) noexcept {
    uint64_t xuid = 0; std::wstring root; int slotId = 0; const wchar_t* relW = nullptr;
    if (tryResolveLocalCoopSlot(name, xuid, root, slotId, relW)) {
        deleteCallCount.fetch_add(1, std::memory_order_acq_rel);
        DeleteLocalSlotFiles(root.c_str(), xuid, relW);
        return;
    }
    passthroughCallCount.fetch_add(1, std::memory_order_acq_rel);
    auto* orig = reinterpret_cast<DeleteContainerFn>(originals[2].load(std::memory_order_acquire));
    if (orig) orig(engine, name);
}

bool resolveNativeAllocators(NativeAllocUntrackedFn& outAlloc, NativeFreeUntrackedFn& outFree) noexcept {
    auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    if (!validProductionImage(base)) return false;
    void* allocPtr = nullptr; void* freePtr = nullptr;
    if (!safeReadSlot(reinterpret_cast<void* const*>(base + kAllocUntrackedIatRva), allocPtr) ||
        !safeReadSlot(reinterpret_cast<void* const*>(base + kFreeUntrackedIatRva), freePtr) ||
        !executableAddress(allocPtr) || !executableAddress(freePtr)) return false;
    outAlloc = reinterpret_cast<NativeAllocUntrackedFn>(allocPtr);
    outFree = reinterpret_cast<NativeFreeUntrackedFn>(freePtr);
    return true;
}

void __fastcall hookGetMetadata(const void* tupleBool, void* cb) noexcept {
    uint64_t xuid = 0; std::wstring root;
    if (tryCaptureLocalConfig(xuid, root)) {
        metadataCallCount.fetch_add(1, std::memory_order_acq_rel);
        auto items = EnumerateLocalSlotMetadata(root.c_str(), xuid);
        ForgeSaveMetadataVectorAbi vec{};
        NativeAllocUntrackedFn allocFn = nullptr; NativeFreeUntrackedFn freeFn = nullptr;
        if (!items.empty() && resolveNativeAllocators(allocFn, freeFn)) {
            (void)BuildNativeMetadataVector(items, allocFn, freeFn, vec);
        }
        MetadataCallArgs args{cb, &vec};
        (void)callMetadataCbSeh(&args);
        DestroyNativeMetadataVector(vec, freeFn);
        return;
    }
    passthroughCallCount.fetch_add(1, std::memory_order_acq_rel);
    auto* orig = reinterpret_cast<GetMetadataFn>(originals[3].load(std::memory_order_acquire));
    if (orig) orig(tupleBool, cb);
    else { ForgeSaveMetadataVectorAbi emptyVec{}; MetadataCallArgs args{cb, &emptyVec}; (void)callMetadataCbSeh(&args); }
}

void* hookTargetFor(size_t i) noexcept {
    switch (i) {
    case 0: return reinterpret_cast<void*>(&hookSaveBuffer);
    case 1: return reinterpret_cast<void*>(&hookLoadBuffer);
    case 2: return reinterpret_cast<void*>(&hookDeleteContainer);
    default: return reinterpret_cast<void*>(&hookGetMetadata);
    }
}

DWORD resolveIatSlots(void** outSlots[4], const void* outTargets[4], bool pinModules) noexcept {
    auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    if (!validProductionImage(base)) return ERROR_REVISION_MISMATCH;
    auto* wrapper = GetModuleHandleW(L"XboxLiveServicesWrapperLib_Release_UWP.dll");
    if (!wrapper) return ERROR_MOD_NOT_FOUND;
    for (size_t i = 0; i < 4; ++i) {
        const auto proc = GetProcAddress(wrapper, kWrapperExports[i]);
        if (!proc) return ERROR_PROC_NOT_FOUND;
        outSlots[i] = reinterpret_cast<void**>(base + kIatSlotRvas[i]);
        outTargets[i] = reinterpret_cast<const void*>(proc);
    }
    if (pinModules) {
        if (const auto pinHook = NativePatchSet::PinModuleFor(hookTargetFor(0))) return pinHook;
        if (const auto pinWrapper = NativePatchSet::PinModuleFor(outTargets[0])) return pinWrapper;
    }
    return ERROR_SUCCESS;
}

DWORD ensureIatHooksInstalled() noexcept {
    if (iatMaskAtomic.load(std::memory_order_acquire) == 0xFu) return ERROR_SUCCESS;
    void** slots[4]{}; const void* expected[4]{};
    if (const auto err = resolveIatSlots(slots, expected, true)) return err;
    uint32_t currentMask = iatMaskAtomic.load(std::memory_order_acquire);
    for (size_t i = 0; i < 4; ++i) {
        if (currentMask & (1u << i)) continue;
        void* current{};
        if (!safeReadSlot(slots[i], current)) return ERROR_INVALID_ACCESS;
        if (current == hookTargetFor(i)) { currentMask |= (1u << i); continue; }
        if (current != expected[i]) return ERROR_REVISION_MISMATCH;
        originals[i].store(const_cast<void*>(expected[i]), std::memory_order_release);
        const auto err = NativePatchSet::ExchangeInstruction(
            slots[i], sizeof(uint64_t),
            reinterpret_cast<uint64_t>(expected[i]),
            reinterpret_cast<uint64_t>(hookTargetFor(i)));
        if (err) { iatMaskAtomic.store(currentMask, std::memory_order_release); return err; }
        currentMask |= (1u << i);
    }
    iatMaskAtomic.store(currentMask, std::memory_order_release);
    return ERROR_SUCCESS;
}

} // namespace

DWORD ConfigureTmsHooksAndMode(
    TmsClientMode mode, uint64_t expectedXuid, std::span<const wchar_t> localRoot,
    bool triggerRecheck, bool clearDirtyFlags) noexcept {
    size_t rootLen = 0;
    if (const auto validErr = ValidateTmsConfigureArgs(mode, expectedXuid, localRoot, &rootLen)) return validErr;
    if (const auto err = ensureIatHooksInstalled()) return err;
    AcquireSRWLockExclusive(&configLock);
    if (clearDirtyFlags || activeConfig.expectedXuid != expectedXuid ||
        wcslen(activeConfig.localRoot) != rootLen ||
        _wcsnicmp(activeConfig.localRoot, localRoot.data(), rootLen) != 0) dirtySlots.mask = 0;
    activeConfig.lockedMode = TmsClientMode::LocalOnly;
    activeConfig.expectedXuid = expectedXuid;
    wmemcpy(activeConfig.localRoot, localRoot.data(), rootLen);
    activeConfig.localRoot[rootLen] = L'\0';
    lockedModeAtomic.store(static_cast<uint16_t>(TmsClientMode::LocalOnly), std::memory_order_release);
    ReleaseSRWLockExclusive(&configLock);
    if (triggerRecheck) {
        if (const auto err = InvokeForceRecheckTms(false)) return err;
    }
    return ERROR_SUCCESS;
}

DWORD PrepareTmsHooksTransaction(unsigned char* image, NativePatchSet& patches) noexcept {
    if (!image) return ERROR_INVALID_PARAMETER;
    if (!validProductionImage(image)) return ERROR_SUCCESS;
    void** slots[4]{}; const void* expected[4]{};
    if (const auto err = resolveIatSlots(slots, expected, true)) return err;
    for (size_t i = 0; i < 4; ++i) {
        void* current{};
        if (!safeReadSlot(slots[i], current)) return ERROR_INVALID_ACCESS;
        if (current == hookTargetFor(i)) continue;
        if (current != expected[i]) return ERROR_REVISION_MISMATCH;
        originals[i].store(const_cast<void*>(expected[i]), std::memory_order_release);
        if (const auto err = patches.Pointer(slots[i], expected[i], hookTargetFor(i))) return err;
    }
    return ERROR_SUCCESS;
}

void CommitTmsHooksTransaction(unsigned char* image) noexcept {
    if (validProductionImage(image)) {
        iatMaskAtomic.store(0xFu, std::memory_order_release);
    }
}

void RollbackTmsHooksTransaction() noexcept { iatMaskAtomic.store(0u, std::memory_order_release); }
void RequestProfileTmsRefresh(bool remountIfOnTheater) noexcept { gMainThreadRefresh.Request(remountIfOnTheater); }
DWORD InvokeForceRecheckTms(bool remountIfOnTheater) noexcept { RequestProfileTmsRefresh(remountIfOnTheater); return ERROR_SUCCESS; }

void ServiceTmsClientMainThread() noexcept {
    if (!gMainThreadRefresh.HasPendingWork()) return;
    auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    if (!validProductionImage(base) ||
        !safeBytesEqual(base + kGetControllerRva, kGetControllerBytes, sizeof(kGetControllerBytes)) ||
        !safeBytesEqual(base + kIsProfileReadOnlyRva, kIsProfileReadOnlyBytes, sizeof(kIsProfileReadOnlyBytes)) ||
        !safeBytesEqual(base + kGetWritableProfileRva, kGetWritableProfileBytes, sizeof(kGetWritableProfileBytes)) ||
        !safeBytesEqual(base + kRefreshTmsMetadataRva, kRefreshTmsMetadataBytes, sizeof(kRefreshTmsMetadataBytes))) {
        gMainThreadRefresh.ClearAll();
        return;
    }
    (void)gMainThreadRefresh.Tick(
        GetTickCount64(),
        [base]() noexcept { return refreshTmsMetadataSeh(base); },
        [base]() noexcept {
            return isReadyToRemountTheaterLobby(base) && verifyGotoCampaignSoloEntry(base) && invokeGotoCampaignSoloSeh(base);
        });
}

void FillTmsEventReply(TmsClientEventReply& reply, uint32_t ackSlots, uint32_t through) noexcept {
    reply = {};
    reply.magic = TmsClientMagic;
    reply.version = TmsClientVersion;
    reply.iatInstalledMask = iatMaskAtomic.load(std::memory_order_acquire);
    reply.error = ERROR_SUCCESS;
    if (ackSlots) {
        AcquireSRWLockExclusive(&configLock);
        dirtySlots.Acknowledge(ackSlots, through);
    } else {
        AcquireSRWLockShared(&configLock);
    }
    reply.mode = static_cast<uint16_t>(activeConfig.lockedMode);
    reply.configuredXuid = activeConfig.expectedXuid;
    reply.dirtySlotMask = dirtySlots.mask;
    reply.saveCalls = dirtySlots.saveCalls;
    reply.lastSaveEpochMs = lastSaveEpochMs;
    if (ackSlots) ReleaseSRWLockExclusive(&configLock);
    else ReleaseSRWLockShared(&configLock);
    reply.metadataCalls = metadataCallCount.load(std::memory_order_acquire);
    reply.loadCalls = loadCallCount.load(std::memory_order_acquire);
    reply.deleteCalls = deleteCallCount.load(std::memory_order_acquire);
    reply.passthroughCalls = passthroughCallCount.load(std::memory_order_acquire);
    reply.recheckCalls = gMainThreadRefresh.RefreshCount();
    reply.remountCalls = gMainThreadRefresh.RemountCount();
}

TmsClientMode CurrentLockedTmsMode() noexcept {
    return static_cast<TmsClientMode>(lockedModeAtomic.load(std::memory_order_acquire));
}

} // namespace asar::storage

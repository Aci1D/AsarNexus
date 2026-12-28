#include "CoopHandoffObserver.h"
#include "CoopSessionDocumentBoundary.h"
#include "ForgeImageProfile.h"
#include "CoopGameSessionGrant.h"
#include "NativePatchSet.h"
#include <array>
#include <atomic>
#include <cstring>

namespace {
constexpr uint32_t kRouteInitializingGateRva = 0x50B48C4u;
constexpr uint32_t kSlotRvas[3] = {0x3284678u, 0x3284670u, 0x3284648u};
constexpr const char* kWrapperExports[3] = {
    "?GameSession_JoinGameSessionDocument@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SAXAEBV?$tuple@PEBDPEBDPEBD@std@@V?$function@$$A6AX_N@Z@6@@Z",
    "?GameSession_LeaveGameSessionDocument@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SAXAEBV?$tuple@PEBDPEBDPEBD@std@@V?$function@$$A6AX_N@Z@6@@Z",
    "?GameSession_GetCorrelationId@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SAXAEBV?$tuple@PEBDPEBDPEBD@std@@V?$function@$$A6AXV?$STLStringWithAllocator@_WV?$STLAllocParams@$00$0DD@@i343@@V?$STLAllocator@_WV?$STLAllocParams@$00$0DD@@i343@@@2@@i343@@@Z@6@@Z",
};
constexpr const char* kLocalCampaignTemplate = "asarnexus-local-campaign";
constexpr size_t kEventRingCapacity = CoopSessionDocumentBoundaryMaxEvents;

using DocHookFn = void(__fastcall*)(const char* const* tuplePtr, void* func) noexcept;

SRWLOCK stateLock = SRWLOCK_INIT;
SRWLOCK ringLock = SRWLOCK_INIT;
uint32_t pendingOp{};
bool hasPendingOp{};
uint32_t installedMask{};
DWORD lastError{};
uint32_t serviceThreadId{};
std::atomic<void*> originals[3]{};

CoopSessionDocumentEvent eventRing[kEventRingCapacity]{};
uint64_t eventSequence{};
LONG64 localJoinCompletedCount{};
LONG64 localLeaveCompletedCount{};
LONG64 localCorrelationCompletedCount{};
LONG64 forwardedJoinCount{};
LONG64 forwardedLeaveCount{};
LONG64 forwardedCorrelationCount{};
LONG64 forwardedGrantedCount{};
LONG64 callbackFaultCount{};

template <size_t N>
bool copyBoundedCString(const char* src, char (&dst)[N], bool& exactFit) noexcept {
    dst[0] = 0;
    exactFit = false;
    if (!src) return false;
    __try {
        size_t i = 0;
        while (i + 1 < N && src[i] != 0) {
            dst[i] = src[i];
            ++i;
        }
        dst[i] = 0;
        exactFit = (src[i] == 0);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        dst[0] = 0;
        exactFit = false;
        return false;
    }
}

bool readReversedTuple(const char* const* tuplePtr,
                       char (&scid)[64], bool& scidFit,
                       char (&templ)[128], bool& templFit,
                       char (&sessionName)[224], bool& sessionFit) noexcept {
    scid[0] = 0;
    templ[0] = 0;
    sessionName[0] = 0;
    scidFit = templFit = sessionFit = false;
    if (!tuplePtr) return false;

    const char* rawSession = nullptr;
    const char* rawTemplate = nullptr;
    const char* rawScid = nullptr;
    __try {
        // MSVC x64 std::tuple<const char*, const char*, const char*> stores
        // members in reverse declaration order: [0]=sessionName, [1]=template, [2]=scid.
        rawSession = tuplePtr[0];
        rawTemplate = tuplePtr[1];
        rawScid = tuplePtr[2];
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }

    const bool okSession = copyBoundedCString(rawSession, sessionName, sessionFit);
    const bool okTemplate = copyBoundedCString(rawTemplate, templ, templFit);
    const bool okScid = copyBoundedCString(rawScid, scid, scidFit);
    return okSession && okTemplate && okScid;
}

bool completeLocalCallback(uint32_t kind, void* func) noexcept {
    if (!func) return true;
    __try {
        auto* bytes = static_cast<unsigned char*>(func);
        void* impl = *reinterpret_cast<void**>(bytes + 0x38);
        if (!impl) return true;
        void** vt = *reinterpret_cast<void***>(impl);
        if (kind == CoopSessionDocumentKindCorrelationId) {
            struct EmptyForgeWString {
                wchar_t buf[8]{};
                uint64_t size{0};
                uint64_t capacity{7};
            } empty{};
            static_assert(sizeof(EmptyForgeWString) == 32);
            reinterpret_cast<void(__fastcall*)(void*, EmptyForgeWString*)>(vt[2])(impl, &empty);
        } else {
            const bool result = false;
            reinterpret_cast<void(__fastcall*)(void*, const bool*)>(vt[2])(impl, &result);
        }

        // x64 MSVC passes std::function by value on caller stack; callee owns
        // destroying the active _Impl_base via vtable[4](impl, deallocate).
        void* implAfter = *reinterpret_cast<void**>(bytes + 0x38);
        if (implAfter) {
            void** vtAfter = *reinterpret_cast<void***>(implAfter);
            reinterpret_cast<void(__fastcall*)(void*, bool)>(vtAfter[4])(implAfter, implAfter != func);
            *reinterpret_cast<void**>(bytes + 0x38) = nullptr;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void recordEvent(uint32_t kind, bool localCompleted,
                 const char* scid, const char* templ, const char* sessionName) noexcept {
    AcquireSRWLockExclusive(&ringLock);
    const auto nextSeq = ++eventSequence;
    auto& slot = eventRing[(nextSeq - 1) % kEventRingCapacity];
    slot = {};
    slot.sequence = nextSeq;
    slot.kind = kind;
    slot.localCompleted = localCompleted ? 1u : 0u;
    if (scid) strncpy_s(slot.scid, sizeof(slot.scid), scid, _TRUNCATE);
    if (templ) strncpy_s(slot.templateName, sizeof(slot.templateName), templ, _TRUNCATE);
    if (sessionName) strncpy_s(slot.sessionName, sizeof(slot.sessionName), sessionName, _TRUNCATE);
    ReleaseSRWLockExclusive(&ringLock);
}

template <size_t Index, uint32_t Kind>
void __fastcall hookEntry(const char* const* tuplePtr, void* func) noexcept {
    char scid[64]{};
    char templ[128]{};
    char sessionName[224]{};
    bool scidFit = false;
    bool templFit = false;
    bool sessionFit = false;
    const bool tupleReadable = readReversedTuple(
        tuplePtr, scid, scidFit, templ, templFit, sessionName, sessionFit);

    const bool granted = tupleReadable && scidFit && templFit && sessionFit &&
        IsLocalGrantedSessionDocumentTuple(scid, templ, sessionName);
    const bool localTemplate = tupleReadable && templFit &&
        _stricmp(templ, kLocalCampaignTemplate) == 0;
    const bool handleLocally = granted || localTemplate;

    recordEvent(Kind, handleLocally, scid, templ, sessionName);

    if (handleLocally) {
        if constexpr (Kind == CoopSessionDocumentKindJoin) {
            InterlockedIncrement64(&localJoinCompletedCount);
        } else if constexpr (Kind == CoopSessionDocumentKindLeave) {
            InterlockedIncrement64(&localLeaveCompletedCount);
        } else {
            InterlockedIncrement64(&localCorrelationCompletedCount);
        }
        if (!completeLocalCallback(Kind, func)) {
            InterlockedIncrement64(&callbackFaultCount);
        }
        return;
    }

    if constexpr (Kind == CoopSessionDocumentKindJoin) {
        InterlockedIncrement64(&forwardedJoinCount);
    } else if constexpr (Kind == CoopSessionDocumentKindLeave) {
        InterlockedIncrement64(&forwardedLeaveCount);
    } else {
        InterlockedIncrement64(&forwardedCorrelationCount);
    }
    if (granted) {
        InterlockedIncrement64(&forwardedGrantedCount);
    }

    auto* original = reinterpret_cast<DocHookFn>(originals[Index].load(std::memory_order_acquire));
    if (original) {
        original(tuplePtr, func);
    } else if (!completeLocalCallback(Kind, func)) {
        InterlockedIncrement64(&callbackFaultCount);
    }
}

void* hookAddressFor(size_t index) noexcept {
    switch (index) {
    case 0: return reinterpret_cast<void*>(&hookEntry<0, CoopSessionDocumentKindJoin>);
    case 1: return reinterpret_cast<void*>(&hookEntry<1, CoopSessionDocumentKindLeave>);
    default: return reinterpret_cast<void*>(&hookEntry<2, CoopSessionDocumentKindCorrelationId>);
    }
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

DWORD resolveSlotsAndTargets(void** outSlots[3], const void* outTargets[3], bool pinModules) noexcept {
    auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    if (!validProductionImage(base)) return ERROR_REVISION_MISMATCH;
    auto* wrapper = GetModuleHandleW(L"XboxLiveServicesWrapperLib_Release_UWP.dll");
    if (!wrapper) return ERROR_MOD_NOT_FOUND;

    for (size_t i = 0; i < 3; ++i) {
        const auto proc = GetProcAddress(wrapper, kWrapperExports[i]);
        if (!proc) return ERROR_PROC_NOT_FOUND;
        outSlots[i] = reinterpret_cast<void**>(base + kSlotRvas[i]);
        outTargets[i] = reinterpret_cast<const void*>(proc);
    }

    if (pinModules) {
        if (const auto pinHook = asar::NativePatchSet::PinModuleFor(hookAddressFor(0)))
            return pinHook;
        if (const auto pinWrapper = asar::NativePatchSet::PinModuleFor(outTargets[0]))
            return pinWrapper;
    }
    return ERROR_SUCCESS;
}

bool safeReadSlot(void* const* slot, void*& value) noexcept {
    __try {
        value = *slot;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

uint32_t sampleInitializingGate() noexcept {
    auto* base = reinterpret_cast<const unsigned char*>(GetModuleHandleW(nullptr));
    if (!validProductionImage(const_cast<unsigned char*>(base))) return 0;
    __try {
        return base[kRouteInitializingGateRva];
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

DWORD installBoundary() noexcept {
    if (installedMask == 7) return ERROR_SUCCESS;
    if (installedMask != 0) return ERROR_INVALID_STATE;

    void** slots[3]{};
    const void* expected[3]{};
    if (const auto err = resolveSlotsAndTargets(slots, expected, true))
        return err;

    for (size_t i = 0; i < 3; ++i) {
        void* current{};
        if (!safeReadSlot(slots[i], current)) return ERROR_INVALID_ACCESS;
        if (current != expected[i]) return ERROR_REVISION_MISMATCH;
    }

    for (size_t i = 0; i < 3; ++i) {
        originals[i].store(const_cast<void*>(expected[i]), std::memory_order_release);
    }

    for (size_t i = 0; i < 3; ++i) {
        const auto err = asar::NativePatchSet::ExchangeInstruction(
            slots[i], sizeof(uint64_t),
            reinterpret_cast<uint64_t>(expected[i]),
            reinterpret_cast<uint64_t>(hookAddressFor(i)));
        if (err) {
            for (size_t j = i; j > 0; --j) {
                const size_t idx = j - 1;
                (void)asar::NativePatchSet::ExchangeInstruction(
                    slots[idx], sizeof(uint64_t),
                    reinterpret_cast<uint64_t>(hookAddressFor(idx)),
                    reinterpret_cast<uint64_t>(expected[idx]));
            }
            installedMask = 0;
            return err;
        }
        installedMask |= (1u << i);
    }
    return ERROR_SUCCESS;
}

DWORD uninstallBoundary() noexcept {
    if (installedMask == 0) return ERROR_SUCCESS;

    void** slots[3]{};
    const void* expected[3]{};
    if (const auto err = resolveSlotsAndTargets(slots, expected, false))
        return err;

    DWORD firstError = ERROR_SUCCESS;
    for (size_t i = 0; i < 3; ++i) {
        if ((installedMask & (1u << i)) == 0) continue;
        void* current{};
        if (!safeReadSlot(slots[i], current)) {
            if (!firstError) firstError = ERROR_INVALID_ACCESS;
            continue;
        }
        auto* orig = originals[i].load(std::memory_order_acquire);
        if (!orig) orig = const_cast<void*>(expected[i]);
        if (current == hookAddressFor(i)) {
            const auto err = asar::NativePatchSet::ExchangeInstruction(
                slots[i], sizeof(uint64_t),
                reinterpret_cast<uint64_t>(hookAddressFor(i)),
                reinterpret_cast<uint64_t>(orig));
            if (err) {
                if (!firstError) firstError = err;
                continue;
            }
        }
        installedMask &= ~(1u << i);
    }
    return firstError;
}

void fillObservation(CoopSessionDocumentBoundaryObservation& out, uint64_t afterSequence,
                     bool pendingLocked, uint32_t pendingOpLocked,
                     uint32_t maskLocked, DWORD errorLocked, uint32_t threadLocked) noexcept {
    memset(&out, 0, sizeof(out));
    out.size = sizeof(out);
    out.version = CoopSessionDocumentBoundaryVersion;
    out.error = errorLocked;
    out.serviceThread = threadLocked;
    // Keep zero as the settled observation even while uninstall (command 0)
    // is queued. Other commands already have a nonzero operation value.
    out.pending = pendingLocked ? (pendingOpLocked ? pendingOpLocked : 2u) : 0u;
    out.installedMask = maskLocked;
    out.routeInitializingGate = sampleInitializingGate();
    out.localJoinCompleted = static_cast<uint64_t>(InterlockedCompareExchange64(&localJoinCompletedCount, 0, 0));
    out.localLeaveCompleted = static_cast<uint64_t>(InterlockedCompareExchange64(&localLeaveCompletedCount, 0, 0));
    out.localCorrelationCompleted = static_cast<uint64_t>(InterlockedCompareExchange64(&localCorrelationCompletedCount, 0, 0));
    out.forwardedJoin = static_cast<uint64_t>(InterlockedCompareExchange64(&forwardedJoinCount, 0, 0));
    out.forwardedLeave = static_cast<uint64_t>(InterlockedCompareExchange64(&forwardedLeaveCount, 0, 0));
    out.forwardedCorrelation = static_cast<uint64_t>(InterlockedCompareExchange64(&forwardedCorrelationCount, 0, 0));
    out.forwardedGranted = static_cast<uint64_t>(InterlockedCompareExchange64(&forwardedGrantedCount, 0, 0));
    out.callbackFaults = static_cast<uint64_t>(InterlockedCompareExchange64(&callbackFaultCount, 0, 0));

    const auto counts = ReadCoopHandoffObserverCounts();
    out.dedicatedJoinEnter = counts.dedicatedJoinEnter;
    out.coreEndpointEnter = counts.coreEndpointEnter;
    out.endpointResult = counts.endpointResult;
    out.udpJoinStarted = counts.udpJoinStarted;
    out.lastEndpointSessionByte = counts.lastEndpointSessionByte;
    out.lastEndpointResultAl = counts.lastEndpointResultAl;

    AcquireSRWLockShared(&ringLock);
    out.sequence = eventSequence;
    if (eventSequence > afterSequence) {
        const auto firstAvailable = eventSequence > kEventRingCapacity ? eventSequence - kEventRingCapacity + 1 : 1ULL;
        const auto startSeq = (afterSequence + 1 > firstAvailable) ? afterSequence + 1 : firstAvailable;
        for (auto seq = startSeq; seq <= eventSequence && out.eventCount < kEventRingCapacity; ++seq) {
            out.events[out.eventCount++] = eventRing[(seq - 1) % kEventRingCapacity];
        }
    }
    ReleaseSRWLockShared(&ringLock);
}
} // namespace

void ServiceCoopSessionDocumentBoundary() noexcept {
    AcquireSRWLockExclusive(&stateLock);
    serviceThreadId = GetCurrentThreadId();
    if (hasPendingOp) {
        if (pendingOp == CoopSessionDocumentBoundaryInstallFlag) {
            lastError = installBoundary();
        } else {
            lastError = uninstallBoundary();
        }
        hasPendingOp = false;
        pendingOp = 0;
    }
    ReleaseSRWLockExclusive(&stateLock);
}

DWORD CoopSessionDocumentBoundaryRequest(ProbeFrame& frame) noexcept {
    if (frame.requested != sizeof(CoopSessionDocumentBoundaryCommand))
        return ERROR_INVALID_PARAMETER;
    CoopSessionDocumentBoundaryCommand command{};
    memcpy(&command, frame.bytes, sizeof(command));
    if (command.size != sizeof(command) ||
        command.version != CoopSessionDocumentBoundaryVersion ||
        command.action != CoopSessionDocumentBoundaryAction ||
        command.flags > CoopSessionDocumentBoundaryObserveFlag)
        return ERROR_INVALID_PARAMETER;
    if (command.flags != CoopSessionDocumentBoundaryObserveFlag && command.afterSequence != 0)
        return ERROR_INVALID_PARAMETER;

    AcquireSRWLockShared(&ringLock);
    const auto currentSeq = eventSequence;
    ReleaseSRWLockShared(&ringLock);
    if (command.flags == CoopSessionDocumentBoundaryObserveFlag && command.afterSequence > currentSeq)
        return ERROR_INVALID_PARAMETER;

    CoopSessionDocumentBoundaryObservation observation{};
    AcquireSRWLockExclusive(&stateLock);
    DWORD cmdError{};
    if (command.flags == CoopSessionDocumentBoundaryInstallFlag) {
        if (hasPendingOp) cmdError = ERROR_BUSY;
        else if (installedMask) cmdError = ERROR_ALREADY_INITIALIZED;
        else {
            hasPendingOp = true;
            pendingOp = CoopSessionDocumentBoundaryInstallFlag;
            lastError = ERROR_SUCCESS;
        }
    } else if (command.flags == CoopSessionDocumentBoundaryUninstallFlag) {
        if (hasPendingOp && pendingOp == CoopSessionDocumentBoundaryUninstallFlag) {
            cmdError = ERROR_BUSY;
        } else {
            hasPendingOp = true;
            pendingOp = CoopSessionDocumentBoundaryUninstallFlag;
            lastError = ERROR_SUCCESS;
        }
    }
    fillObservation(observation, command.afterSequence,
                    hasPendingOp, pendingOp, installedMask,
                    cmdError ? cmdError : lastError, serviceThreadId);
    ReleaseSRWLockExclusive(&stateLock);

    memcpy(frame.bytes, &observation, sizeof(observation));
    frame.returned = sizeof(observation);
    return ERROR_SUCCESS;
}

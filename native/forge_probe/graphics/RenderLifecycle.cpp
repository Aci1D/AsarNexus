#include "RenderLifecycle.h"
#include "BankDependencyPreparation.h"
#include "RenderGate.h"
#include "BankPostDispatch.h"
#include "GraphicsSettingsDispatch.h"
#include "CampaignRequestIdentity.h"
#include "CampaignBootstrap.h"
#include <atomic>
#include <cstring>
#include <array>
#include <vector>
#include <intrin.h>
#include <cstdio>

// Resource ownership was checked against the immutable Forge image captured
// by forge_research.py. The TLS query and paired acquire/release operate on
// frame channel 3. No OS thread suspension is used during resource callbacks.
namespace {
unsigned char* image{};
using Callback = uint64_t(__fastcall*)(uint64_t);
using OwnsFrame = bool(__fastcall*)(uint32_t);
using AcquireFrame = void*(__fastcall*)(uint32_t);
using ReleaseFrame = void(__fastcall*)(uint32_t);
using EnqueueMaterial = void(__fastcall*)(uintptr_t);
OwnsFrame ownsFrame{}; AcquireFrame acquireFrame{}; ReleaseFrame releaseFrame{};
EnqueueMaterial enqueueMaterial{};
Callback prepare{}, reload{}, release{};
asar::BankPostDispatch posts;
std::atomic<uint32_t> unownedReleases{};
// The native entry reads RCX only. RDX is overwritten before use, and the
// final tail call is the void resource-instance release at 0x110A200.
using Swap = void(__fastcall*)(uint32_t*);
Swap originalSwap{};
std::atomic<uint32_t> callbacks{}, completed{}, acquired{}, active{};
std::atomic<uint32_t> pending{}, published{}, blocked{}, fault{};
std::atomic<uint32_t> dependencyBatches{}, dependencyKeys{};
std::atomic<uint32_t> referencedBankKeys{}, rootlessBankKeys{};
// Keep the verified publication barrier. Record an overdue publication once,
// but do not clear its roots or permit rendering merely because time passed.
// The lock/resource wait must be diagnosed independently of this safety rule.
constexpr uint64_t PermitWaitLimitMs = 2000;
std::atomic<uint64_t> pendingSince{};
std::atomic<uint32_t> permitTimeout{};
bool pendingTimeoutRecorded{}; // protected by publicationLock
// Read-only classification of the first pre-load pool walk. These are the
// counters that separate "the replacement root was not there yet" from "the
// walk rejected a bank that was there".
SRWLOCK publicationLock = SRWLOCK_INIT;
using TryFrame = BOOL(WINAPI*)(LPCRITICAL_SECTION);
TryFrame originalTry{};
LPCRITICAL_SECTION frameSection{};
struct Publication { uint32_t handle; uintptr_t root; };
std::array<Publication, 256> publications{};
uint32_t publicationCount{};
std::array<asar::PrePromotedShaderBank, 256> prePromotedBanks{};
uint32_t prePromotedCount{};
bool shaderCycleOpen{};
template<typename T> bool read(const void* address, T& value) {
    SIZE_T returned{}; return address && ReadProcessMemory(GetCurrentProcess(), address, &value, sizeof(value), &returned) && returned == sizeof(value);
}
enum class BankPhase : uint32_t { PreEnter, PreLeave, PostQueued, PostEnter, PostLeave, RetireEnter, RetireLeave };
struct BankObservation {
    asar::CampaignObservationIdentity request;
    uint64_t tick{}, sequence{}, argument{}, nativeFence{}, nextSignal{}, completedFence{}, retireBatches{};
    uintptr_t currentBegin{}, currentEnd{}, retiredBegin{}, retiredEnd{}, row{};
    uint32_t tid{}, phase{}, reads{}, pending{}, queued{};
};
SRWLOCK observationLock = SRWLOCK_INIT;
std::array<BankObservation, 256> observations{};
uint32_t observationBegin{}, observationCount{};
uint64_t observationSequence{};
std::atomic<uint64_t> observationsLost{};
void observeBank(BankPhase phase, uint64_t argument, uint32_t* row = nullptr) noexcept {
    // No allocation, engine call, file write or waiting on the renderer.
    // Fence fields are sampled native cache values, never proof of last submit.
    const auto incoming = GetLastError();
    if (!TryAcquireSRWLockExclusive(&observationLock)) { ++observationsLost; SetLastError(incoming); return; }
    if (observationCount == observations.size()) ++observationsLost;
    else {
        auto& sample = observations[(observationBegin + observationCount) % observations.size()];
        sample = {};
        (void)asar::TryObserveCampaignIdentity(sample.request);
        ++observationCount;
        sample.tick = GetTickCount64(); sample.tid = GetCurrentThreadId(); sample.sequence = ++observationSequence;
        sample.phase = static_cast<uint32_t>(phase); sample.argument = argument; sample.row = reinterpret_cast<uintptr_t>(row);
        sample.pending = pending.load();
        const auto deferred = posts.deferred.load(), flushed = posts.flushed.load();
        sample.queued = deferred >= flushed ? deferred - flushed : 0;
        std::array<uintptr_t, 2> current{}, retired{};
        std::array<uint64_t, 3> fence{};
        if (read(image + 0x61b0318, current)) { sample.currentBegin = current[0]; sample.currentEnd = current[1]; sample.reads |= 1; }
        if (read(image + 0x61b0380, retired)) { sample.retiredBegin = retired[0]; sample.retiredEnd = retired[1]; sample.reads |= 2; }
        // 0x6141c40 is the queue object, not a pointer to a queue. +328 is
        // ID3D12Fence*, +336 next signal value, +344 cached GetCompletedValue.
        if (read(image + 0x6141c40 + 328, fence)) { sample.nativeFence = fence[0]; sample.nextSignal = fence[1]; sample.completedFence = fence[2]; sample.reads |= 4; }
        if (read(image + 0x6141c40 + 472, sample.retireBatches)) sample.reads |= 8;
    }
    ReleaseSRWLockExclusive(&observationLock); SetLastError(incoming);
}
struct Pool { uintptr_t storage; uint32_t count; };
bool pool(Pool& result) {
    unsigned char* metadata{}; uint64_t stride{};
    return read(image + 0x5f20768, metadata) && metadata && read(metadata + 0x20, stride) && stride == 88 &&
        read(metadata + 0x4c, result.count) && result.count > 0 && result.count <= 0x15400 &&
        read(metadata + 0x58, result.storage) && result.storage;
}
// The native pre-load callback (15c8270) builds a set of bank asset/checksum
// pairs at 61b0330, then asks the resource manager to read every set member.
// Its material list resolves the currently published bank, so it misses the
// alternate bank during a module replacement. Register that bank before the
// native pre-load, while the update thread can still service resource reads.
// Otherwise post-load's 29f6f20 can wait for a read while holding frame 3.
using BankIdentity = asar::BankDependencyKey;
bool readDependency(uintptr_t address, void* target, size_t count) {
    SIZE_T returned{};
    return address && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), target, count, &returned) && returned == count;
}
// Both functions are called with publicationLock held exclusively.
void markPublicationPending() noexcept {
    if (!pending.load()) { pendingSince.store(GetTickCount64()); pendingTimeoutRecorded = false; }
    pending.store(1);
}
bool recordPublication(uint32_t handle, uintptr_t root) noexcept {
    uint32_t slot{};
    while (slot < publicationCount && publications[slot].handle != handle) ++slot;
    if (slot == publications.size()) { fault.store(ERROR_NOT_ENOUGH_QUOTA); return false; }
    if (slot == publicationCount) ++publicationCount;
    publications[slot] = {handle, root};
    return true;
}
DWORD referencedDependencies(const Pool& assets, std::vector<BankIdentity>& keys, uint32_t& rootless,
    const std::vector<unsigned char>& rows, asar::PrePromotedShaderBank* promoted, size_t& promotedCount,
    std::vector<uintptr_t>& toEnqueue) {
    const auto section = reinterpret_cast<LPCRITICAL_SECTION>(image + 0x61b0340);
    EnterCriticalSection(section);
    DWORD result{};
    __try {
        const auto base = reinterpret_cast<uintptr_t>(image);
        const asar::BankDependencyPool dependencyPool{assets.storage, assets.count};
        const auto* currentEnd = std::remove_if(promoted, promoted + promotedCount, [&](const auto& bank) {
            return !asar::IsCurrentPrePromotedShaderBank(base, dependencyPool, readDependency, bank);
        });
        promotedCount = static_cast<size_t>(currentEnd - promoted);
        result = asar::CollectReferencedBankDependencies(base, dependencyPool, readDependency, keys, rootless);
        if (!result && promotedCount) {
            result = asar::CollectPersistentMaterialsForPromotedBanks(base, dependencyPool, rows.data(), rows.size(),
                readDependency, promoted, promotedCount, toEnqueue);
        }
    } __finally { LeaveCriticalSection(section); }
    return result;
}
using InsertBank = void*(__fastcall*)(void*, void*, bool, const BankIdentity*, bool);
bool registerDependencies(const std::vector<BankIdentity>& keys) {
    bool valid = true;
    auto section = reinterpret_cast<LPCRITICAL_SECTION>(image + 0x61b0340);
    EnterCriticalSection(section);
    __try {
        for (const auto& key : keys) {
            uintptr_t result[2]{};
            reinterpret_cast<InsertBank>(image + 0x15c6f50)(image + 0x61b0330, result, false, &key, false);
            BankIdentity actual{};
            if (!result[0] || !read(reinterpret_cast<void*>(result[0] + 0x20), actual) ||
                actual.asset != key.asset || actual.checksum != key.checksum) { valid = false; break; }
        }
    } __finally { LeaveCriticalSection(section); }
    return valid;
}
void prepareDependencies(asar::PrePromotedShaderBank* promoted, size_t promotedCount) noexcept {
    try {
        Pool assets{};
        if (!pool(assets)) { fault.store(ERROR_INVALID_DATA); return; }
        std::vector<unsigned char> rows(assets.count * 88ull); SIZE_T returned{};
        if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(assets.storage), rows.data(), rows.size(), &returned) || returned != rows.size()) {
            fault.store(ERROR_NOACCESS); return;
        }
        std::vector<BankIdentity> keys;
        std::vector<uintptr_t> toEnqueue;
        uint32_t rootless{};
        const auto referencesError = referencedDependencies(assets, keys, rootless, rows, promoted, promotedCount, toEnqueue);
        // Stage 7 owns these validated roots through preparation. Keep the
        // publication lock separate from the native material-list lock.
        AcquireSRWLockExclusive(&publicationLock);
        for (size_t i = 0; i < promotedCount; ++i) {
            const auto& bank = promoted[i];
            if (!bank.root) continue;
            markPublicationPending();
            if (!recordPublication(bank.handle, bank.root)) break;
        }
        ReleaseSRWLockExclusive(&publicationLock);
        if (referencesError) { fault.store(referencesError); return; }
        referencedBankKeys += static_cast<uint32_t>(keys.size()); rootlessBankKeys += rootless;
        for (uint32_t i = 0; i < assets.count; ++i) {
            const auto row = rows.data() + i * 88ull; uint32_t handle{}; unsigned char* alternate{};
            memcpy(&handle, row, 4); memcpy(&alternate, row + 8, 8);
            if (handle == UINT32_MAX || (handle >> 15) != i || !alternate) continue;
            unsigned char* root{}; const void* type{}; uint32_t rootHandle{};
            // A replacement can have an identity before its root is allocated.
            // Match the reference lifecycle: identify the bank from its current
            // root first, then use the replacement root when no current root exists.
            // The dependency key below still names the replacement asset/checksum.
            memcpy(&root, row + 0x28, sizeof(root));
            const bool currentRootSelected = root != nullptr;
            if (!root && !read(alternate + 0x28, root)) { fault.store(ERROR_NOACCESS); return; }
            if (!root) continue;
            if (!read(root, type)) { fault.store(ERROR_NOACCESS); return; }
            if (type != image + 0x3624758) continue;
            uintptr_t currentAlternate{}, selectedRoot{}; uint32_t currentHandle{};
            BankIdentity key{};
            if (!read(root + 12, rootHandle) || rootHandle != handle ||
                !read(reinterpret_cast<void*>(assets.storage + i * 88ull), currentHandle) || currentHandle != handle ||
                !read(reinterpret_cast<void*>(assets.storage + i * 88ull + 8), currentAlternate) || currentAlternate != reinterpret_cast<uintptr_t>(alternate) ||
                !read(currentRootSelected ? reinterpret_cast<void*>(assets.storage + i * 88ull + 0x28) : alternate + 0x28, selectedRoot) ||
                selectedRoot != reinterpret_cast<uintptr_t>(root) ||
                !read(alternate + 0x10, key) || !key.asset || key.asset == UINT64_MAX || !key.checksum) {
                fault.store(ERROR_INVALID_DATA); return;
            }
            if (std::find(keys.begin(), keys.end(), key) != keys.end()) continue;
            if (keys.size() == publications.size()) { fault.store(ERROR_NOT_ENOUGH_QUOTA); return; }
            keys.push_back(key);
        }
        for (size_t i = 0; i < promotedCount; ++i) {
            const auto& key = promoted[i].key;
            if (std::find(keys.begin(), keys.end(), key) != keys.end()) continue;
            if (keys.size() == publications.size()) { fault.store(ERROR_NOT_ENOUGH_QUOTA); return; }
            keys.push_back(key);
        }
        if (!registerDependencies(keys)) { fault.store(ERROR_INVALID_DATA); return; }
        // The engine takes the material-list lock and owns vector allocation.
        for (auto mats : toEnqueue) enqueueMaterial(mats);
        ++dependencyBatches; dependencyKeys += static_cast<uint32_t>(keys.size());
    } catch (...) { fault.store(ERROR_NOT_ENOUGH_MEMORY); }
}
void capturePublication() noexcept {
    AcquireSRWLockExclusive(&publicationLock);
    markPublicationPending();
    try {
        Pool assets{};
        if (!pool(assets)) { fault.store(ERROR_INVALID_DATA); ReleaseSRWLockExclusive(&publicationLock); return; }
        std::vector<unsigned char> rows(assets.count * 88ull); SIZE_T returned{};
        if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(assets.storage), rows.data(), rows.size(), &returned) || returned != rows.size()) {
            fault.store(ERROR_NOACCESS); ReleaseSRWLockExclusive(&publicationLock); return;
        }
        for (uint32_t i = 0; i < assets.count; ++i) {
            const auto row = rows.data() + i * 88ull; uint32_t handle{}; unsigned char* alternate{};
            memcpy(&handle, row, 4); memcpy(&alternate, row + 8, 8);
            if (handle == UINT32_MAX || (handle >> 15) != i || !alternate) continue;
            unsigned char* root{}; const void* type{}; uint32_t rootHandle{};
            if (!read(alternate + 0x28, root)) { fault.store(ERROR_NOACCESS); break; }
            // Other pending resource kinds may not have allocated their roots.
            // They do not participate in shader-bank publication yet.
            if (!root) continue;
            if (!read(root, type)) { fault.store(ERROR_NOACCESS); break; }
            // Only shader-bank replacements participate in this renderer gate.
            if (type != image + 0x3624758) continue;
            if (!read(root + 12, rootHandle) || rootHandle != handle) { fault.store(ERROR_INVALID_DATA); break; }
            if (!recordPublication(handle, reinterpret_cast<uintptr_t>(root))) break;
        }
    } catch (...) { fault.store(ERROR_NOT_ENOUGH_MEMORY); }
    ReleaseSRWLockExclusive(&publicationLock);
}
bool publicationReady() {
    if (fault.load() || active.load()) return false;
    Pool assets{}; uintptr_t accelerated{};
    if (!pool(assets) || !read(image + 0x6c0b500, accelerated)) { fault.store(ERROR_NOACCESS); return false; }
    for (uint32_t i = 0; i < publicationCount; ++i) {
        const auto expected = publications[i]; const auto index = expected.handle >> 15;
        uint32_t handle{}; uintptr_t root{}, fast{};
        if (index >= assets.count || !read(reinterpret_cast<void*>(assets.storage + index * 88ull), handle) ||
            !read(reinterpret_cast<void*>(assets.storage + index * 88ull + 0x28), root)) { fault.store(ERROR_INVALID_DATA); return false; }
        if (handle != expected.handle || root != expected.root) return false;
        if (accelerated && (!read(reinterpret_cast<void*>(accelerated + index * 8ull), fast) || fast != expected.root)) return false;
    }
    return true;
}
BOOL WINAPI permitFrame(LPCRITICAL_SECTION section) {
    if (section == frameSection && asar::HasPendingGraphicsSettingsWork()) asar::ServiceGraphicsSettings(/*onRenderFrame=*/true);
    const auto incoming = GetLastError(); bool permit = true;
    if (section == frameSection && _ReturnAddress() == image + 0x683a3a && pending.load()) {
        AcquireSRWLockExclusive(&publicationLock);
        const asar::FrameGateFacts facts{ true, publicationReady(),
            GetTickCount64() - pendingSince.load(), PermitWaitLimitMs };
        switch (asar::DecideFramePermit(facts)) {
        case asar::FramePermit::Permit:
            publicationCount = 0; pending.store(0); ++published; break;
        case asar::FramePermit::WaitExpired:
            // A missing/faulted/active bank remains unsafe even after the limit.
            if (!pendingTimeoutRecorded) { pendingTimeoutRecorded = true; ++permitTimeout; }
            permit = false; ++blocked; break;
        case asar::FramePermit::Deny:
            permit = false; ++blocked; break;
        }
        ReleaseSRWLockExclusive(&publicationLock);
    }
    SetLastError(incoming); return permit ? originalTry(section) : FALSE;
}
void beginPost() { ++active; capturePublication(); }
void endPost() { --active; }
bool ownsPostFrame() { return ownsFrame(3); }
void acquirePostFrame() { acquireFrame(3); ++acquired; }
void releasePostFrame() { releaseFrame(3); }
volatile unsigned char* stagedView() {
    uint32_t index{};
    uintptr_t slot{};
    const auto slots = reinterpret_cast<const uintptr_t*>(__readgsqword(0x58));
    if (!image || !slots || !read(image + 0x5f1d56c, index) || index >= 1088 || !read(slots + index, slot) || !slot)
        return nullptr;
    return reinterpret_cast<volatile unsigned char*>(slot + 0x13a6);
}
uint64_t __fastcall nativePost(uint64_t argument) {
    observeBank(BankPhase::PostEnter, argument);
    const auto result = reload(argument); const auto returned = GetLastError(); ++completed;
    observeBank(BankPhase::PostLeave, argument); SetLastError(returned); return result;
}
void runDeferred(bool unowned = false) {
    const asar::BankPostDispatch::Operations op{ownsPostFrame, acquirePostFrame, releasePostFrame, stagedView, beginPost, endPost, nativePost};
    posts.flush(op, unowned);
}
void __fastcall swapIn(uint32_t* row) {
    runDeferred();
    const auto incoming = GetLastError();
    AcquireSRWLockShared(&publicationLock);
    const bool outsideCycle = !shaderCycleOpen;
    ReleaseSRWLockShared(&publicationLock);
    Pool assets{};
    asar::PrePromotedShaderBank captured{};
    if (row && outsideCycle && pool(assets) &&
        asar::TryInspectPrePromotedShaderBank(reinterpret_cast<uintptr_t>(image), {assets.storage, assets.count},
            readDependency, reinterpret_cast<uintptr_t>(row), captured)) {
        AcquireSRWLockExclusive(&publicationLock);
        if (!shaderCycleOpen) {
            uint32_t slot{};
            while (slot < prePromotedCount && prePromotedBanks[slot].handle != captured.handle) ++slot;
            if (slot == prePromotedBanks.size()) fault.store(ERROR_NOT_ENOUGH_QUOTA);
            else {
                if (slot == prePromotedCount) ++prePromotedCount;
                prePromotedBanks[slot] = captured;
            }
        }
        ReleaseSRWLockExclusive(&publicationLock);
    }
    SetLastError(incoming);
    originalSwap(row);
}
uint64_t protectedCallback(Callback original, uint64_t argument, bool unowned = false) {
    const auto incoming = GetLastError();
    const bool owned = unowned || ownsFrame(3);
    if (!owned) { acquireFrame(3); ++acquired; }
    ++active;
    if (original == reload) capturePublication();
    uint64_t result{}; DWORD returned{};
    __try { SetLastError(incoming); result = original(argument); returned = GetLastError(); ++completed; }
    __finally { --active; if (!owned) releaseFrame(3); }
    SetLastError(returned); return result;
}
uint64_t __fastcall reloadCallback(uint64_t argument) {
    const auto incoming = GetLastError(); ++callbacks;
    if (posts.enqueue(argument)) { observeBank(BankPhase::PostQueued, argument); SetLastError(incoming); return 0; }
    observeBank(BankPhase::PostEnter, argument); SetLastError(incoming);
    const auto result = protectedCallback(reload, argument); const auto returned = GetLastError();
    observeBank(BankPhase::PostLeave, argument); SetLastError(returned); return result;
}
uint64_t __fastcall releaseCallback(uint64_t argument) {
    const auto incoming = GetLastError(); ++callbacks;
    const bool unowned = _ReturnAddress() == image + 0x2a05d19;
    if (unowned) ++unownedReleases;
    runDeferred(unowned); observeBank(BankPhase::RetireEnter, argument); SetLastError(incoming);
    const auto result = protectedCallback(release, argument, unowned); const auto returned = GetLastError();
    AcquireSRWLockExclusive(&publicationLock);
    shaderCycleOpen = false;
    prePromotedCount = 0;
    ReleaseSRWLockExclusive(&publicationLock);
    observeBank(BankPhase::RetireLeave, argument); SetLastError(returned); return result;
}
uint64_t __fastcall prepareCallback(uint64_t argument) {
    const auto incoming = GetLastError();
    observeBank(BankPhase::PreEnter, argument);
    std::array<asar::PrePromotedShaderBank, 256> promoted{};
    AcquireSRWLockExclusive(&publicationLock);
    const auto promotedCount = prePromotedCount;
    std::copy_n(prePromotedBanks.begin(), promotedCount, promoted.begin());
    prePromotedCount = 0;
    shaderCycleOpen = true;
    ReleaseSRWLockExclusive(&publicationLock);
    prepareDependencies(promoted.data(), promotedCount);
    ++callbacks;
    SetLastError(incoming);
    const auto result = prepare(argument);
    const auto returned = GetLastError();
    ++completed;
    observeBank(BankPhase::PreLeave, argument); SetLastError(returned); return result;
}
bool signature(uint32_t rva, const unsigned char* bytes, size_t count) {
    return !memcmp(image + rva, bytes, count);
}
}
DWORD asar::PrepareRenderLifecycle(unsigned char* candidate) noexcept {
    image = candidate;
    constexpr unsigned char own[] = {0x8b,0x15,0xe6,0xed,0x83,0x05,0x65,0x48,0x8b,0x04,0x25,0x58,0,0,0,0x48,0x63,0xc9};
    constexpr unsigned char acquire[] = {0x40,0x53,0x48,0x83,0xec,0x20,0x48,0x63,0xd9,0x48,0x8d,0x05,0x40,0xd6,0x21,0x05,0x48,0x69,0xcb,0x40,0x1d,0,0};
    constexpr unsigned char relinquish[] = {0x65,0x48,0x8b,0x04,0x25,0x58,0,0,0,0x48,0x63,0xd1,0x8b,0x0d,0x9a,0xeb,0x83,0x05};
    if (!image || !signature(0x6de780, own, sizeof(own)) || !signature(0x6de730, acquire, sizeof(acquire)) ||
        !signature(0x6de9c0, relinquish, sizeof(relinquish))) return ERROR_REVISION_MISMATCH;
    constexpr unsigned char swap[] = {0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x74,0x24,0x10,0x48,0x89,0x7c,0x24,0x18,0x41,0x56,0x48,0x83,0xec,0x20};
    constexpr unsigned char staged[] = {0x41,0x8b,0xdf,0x49,0x03,0x1e,0xc6,0x03,0x01,0xe8,0x8f,0xfd,0xff,0xff,0xc6,0x03,0x00};
    constexpr unsigned char unload[] = {0xc6,0x06,0x01,0xb1,0x01,0x41,0xff,0xd0,0x90,0x88,0x1e};
    if (!signature(RenderSwapRva, swap, sizeof(swap)) || !signature(0x29efea3, staged, sizeof(staged)) ||
        !signature(0x2a05d11, unload, sizeof(unload))) return ERROR_REVISION_MISMATCH;
    constexpr unsigned char pre[] = {0x4c,0x8b,0xdc,0x56,0x57,0x41,0x56,0x48,0x83,0xec,0x70};
    constexpr unsigned char insert[] = {0x41,0x56,0x48,0x83,0xec,0x40,0x48,0xc7,0x44,0x24,0x30,0xfe,0xff,0xff,0xff};
    constexpr unsigned char request[] = {0xe8,0xbf,0x93,0x45,0x01};
    constexpr unsigned char references[] = {0x48,0x8b,0x0b,0x48,0x83,0xc1,0x68,0xba,0x62,0x73,0x74,0x6d,0xe8,0x8f,0x63,0x42,0x01};
    constexpr unsigned char materialList[] = {0x48,0x8b,0x1d,0x63,0x80,0xbe,0x04,0x48,0x8b,0x3d,0x64,0x80,0xbe,0x04};
    if (!signature(0x15c8270, pre, sizeof(pre)) || !signature(0x15c6f50, insert, sizeof(insert)) ||
        !signature(0x15c837c, request, sizeof(request)) || !signature(0x15c82d0, references, sizeof(references)) ||
        !signature(0x15c82ae, materialList, sizeof(materialList))) return ERROR_REVISION_MISMATCH;
    DWORD64 enqueueBase{};
    const auto* enqueueFn = RtlLookupFunctionEntry(reinterpret_cast<DWORD64>(image + 0x15c7a60), &enqueueBase, nullptr);
    if (!enqueueFn || enqueueBase != reinterpret_cast<DWORD64>(image) || enqueueFn->BeginAddress != 0x15c7a60 ||
        enqueueFn->EndAddress != 0x15c7c06) return ERROR_REVISION_MISMATCH;
    enqueueMaterial = reinterpret_cast<EnqueueMaterial>(image + 0x15c7a60);
    prepare = reinterpret_cast<Callback>(image + 0x15c8270);
    reload = reinterpret_cast<Callback>(image + 0x15c7c10); release = reinterpret_cast<Callback>(image + 0x15c7760);
    if (*reinterpret_cast<Callback*>(image + 0x6cb5848) != prepare || *reinterpret_cast<Callback*>(image + 0x6cb5850) != reload ||
        *reinterpret_cast<Callback*>(image + 0x6cb5858) != release) return ERROR_INVALID_STATE;
    ownsFrame = reinterpret_cast<OwnsFrame>(image + 0x6de780);
    acquireFrame = reinterpret_cast<AcquireFrame>(image + 0x6de730);
    releaseFrame = reinterpret_cast<ReleaseFrame>(image + 0x6de9c0);
    // API-set imports may resolve directly to ntdll's implementation instead of
    // the Kernel32 forwarding entry. Preserve the exact resolved method.
    const auto win32Try = reinterpret_cast<TryFrame>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "TryEnterCriticalSection"));
    const auto rtlTry = reinterpret_cast<TryFrame>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlTryEnterCriticalSection"));
    originalTry = *reinterpret_cast<TryFrame*>(image + 0x3284d00);
    unsigned char* manager{}; unsigned char mode{}; Pool assets{};
    constexpr unsigned char tryCall[] = {0x48,0x83,0xec,0x28,0xff,0x15,0xc6,0x12,0xc0,0x02,0x85,0xc0};
    if (!originalTry || (originalTry != win32Try && originalTry != rtlTry) || !signature(0x683a30, tryCall, sizeof(tryCall)) ||
        !read(image + 0x58fbd80 + 3 * 0x1d40 + 0xc8, manager) || !manager || !read(manager + 0x80, mode) || mode || !pool(assets)) return ERROR_INVALID_STATE;
    frameSection = reinterpret_cast<LPCRITICAL_SECTION>(manager + 0x40);
    AcquireSRWLockExclusive(&publicationLock);
    prePromotedCount = 0;
    shaderCycleOpen = false;
    ReleaseSRWLockExclusive(&publicationLock);
    // The probe stays inert unless ASAR_BANK_PROBE names a log file, and it is
    // only armed after the revision and pool checks above succeed.
    return ERROR_SUCCESS;
}
void asar::CommitRenderLifecycle() noexcept {
    InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x3284d00), reinterpret_cast<void*>(&permitFrame));
    InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x6cb5850), reinterpret_cast<void*>(&reloadCallback));
    InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x6cb5858), reinterpret_cast<void*>(&releaseCallback));
    InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x6cb5848), reinterpret_cast<void*>(&prepareCallback));
}
DWORD asar::RollbackRenderLifecycle() noexcept {
    if (!image || !prepare || !reload || !release || !originalTry) return ERROR_INVALID_STATE;
    InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x6cb5848), reinterpret_cast<void*>(prepare));
    InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x6cb5850), reinterpret_cast<void*>(reload));
    InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x6cb5858), reinterpret_cast<void*>(release));
    InterlockedExchangePointer(reinterpret_cast<void**>(image + 0x3284d00), reinterpret_cast<void*>(originalTry));
    // Prepare reset publication state before suspension. The callbacks never ran on failed install.
    return ERROR_SUCCESS;
}
asar::RenderLifecycleState asar::ObserveRenderLifecycle() noexcept {
    AcquireSRWLockShared(&publicationLock); const auto expected = publicationCount; ReleaseSRWLockShared(&publicationLock);
    return {callbacks.load(), completed.load(), acquired.load(), active.load(), pending.load(), expected, published.load(), blocked.load(), fault.load(), dependencyBatches.load(), dependencyKeys.load(),
        permitTimeout.load(), referencedBankKeys.load(), rootlessBankKeys.load(), posts.deferred.load(), posts.flushed.load(), posts.fallback.load(), posts.queued(), unownedReleases.load()};
}

void asar::JournalRenderLifecycle() noexcept {
    const auto incoming = GetLastError();
    std::array<BankObservation, 32> batch{}; uint32_t count{};
    if (TryAcquireSRWLockExclusive(&observationLock)) {
        while (count < batch.size() && observationCount) {
            batch[count++] = observations[observationBegin]; observationBegin = (observationBegin + 1) % observations.size(); --observationCount;
        }
        ReleaseSRWLockExclusive(&observationLock);
    }
    constexpr const char* phases[]{"pre-enter", "pre-leave", "post-queued", "post-enter", "post-leave", "retire-enter", "retire-leave"};
    for (uint32_t i = 0; i < count; ++i) {
        const auto& s = batch[i]; char line[1536]{};
        const auto bytes = sprintf_s(line,
            "{\"event\":\"render.bank-lifecycle\",\"phase\":\"%s\",\"tick\":%llu,\"tid\":%u,\"sequence\":%llu,\"argument\":%llu,\"row\":%llu,\"readMask\":%u,\"currentBegin\":%llu,\"currentEnd\":%llu,\"retiredBegin\":%llu,\"retiredEnd\":%llu,\"nativeFence\":%llu,\"sampledNextSignal\":%llu,\"sampledCompletedFence\":%llu,\"sampledRetireBatches\":%llu,\"publicationPending\":%u,\"sampledUnflushedPosts\":%u,\"observationsLost\":%llu}",
            phases[s.phase], s.tick, s.tid, s.sequence, s.argument, static_cast<uint64_t>(s.row), s.reads,
            static_cast<uint64_t>(s.currentBegin), static_cast<uint64_t>(s.currentEnd), static_cast<uint64_t>(s.retiredBegin), static_cast<uint64_t>(s.retiredEnd),
            s.nativeFence, s.nextSignal, s.completedFence, s.retireBatches, s.pending, s.queued, observationsLost.load());
        if (bytes > 0) CampaignRecordTransition(line, static_cast<uint32_t>(bytes), &s.request);
    }
    SetLastError(incoming);
}

asar::RenderSwapPatch::~RenderSwapPatch() {
    if (!committed && stub) { if (registered) RtlDeleteFunctionTable(reinterpret_cast<RUNTIME_FUNCTION*>(stub + 128)); VirtualFree(stub, 0, MEM_RELEASE); }
}
DWORD asar::PrepareRenderSwapPatch(unsigned char* candidate, RenderSwapPatch& p) noexcept {
    if (candidate != image || p.stub) return ERROR_INVALID_STATE;
    DWORD64 base{};
    auto native = RtlLookupFunctionEntry(reinterpret_cast<DWORD64>(image + RenderSwapRva), &base, nullptr);
    if (!native || base != reinterpret_cast<DWORD64>(image) || native->BeginAddress != RenderSwapRva || native->EndAddress != 0x29efccf)
        return ERROR_REVISION_MISMATCH;
    p.stub = static_cast<unsigned char*>(VirtualAlloc(nullptr, 256, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    if (!p.stub) return GetLastError();
    memcpy(p.original, image + RenderSwapRva, RenderSwapBytes); memcpy(p.stub, p.original, RenderSwapBytes);
    const unsigned char indirect[] = {0xff,0x25,0,0,0,0};
    memcpy(p.stub + RenderSwapBytes, indirect, 6);
    auto resume = reinterpret_cast<uintptr_t>(image + RenderSwapRva + RenderSwapBytes); memcpy(p.stub + RenderSwapBytes + 6, &resume, 8);
    memset(p.patch, 0x90, sizeof(p.patch)); memcpy(p.patch, indirect, 6);
    auto target = reinterpret_cast<uintptr_t>(&swapIn); memcpy(p.patch + 6, &target, 8);
    // The copied prologue needs its native unwind codes for exceptions in the
    // detour. This prologue has no exception handler or chained unwind record.
    const auto info = image + native->UnwindData;
    if (info[0] != 1 || info[1] != RenderSwapBytes) return ERROR_REVISION_MISMATCH;
    const size_t bytes = 4 + ((static_cast<size_t>(info[2]) + 1) & ~size_t(1)) * 2;
    if (bytes > 128 - 64) return ERROR_REVISION_MISMATCH;
    memcpy(p.stub + 64, info, bytes); p.unwind = {0, static_cast<DWORD>(RenderSwapBytes + 14), 64};
    memcpy(p.stub + 128, &p.unwind, sizeof(p.unwind));
    if (!RtlAddFunctionTable(reinterpret_cast<RUNTIME_FUNCTION*>(p.stub + 128), 1, reinterpret_cast<DWORD64>(p.stub))) return ERROR_INVALID_DATA;
    p.registered = true;
    DWORD previous{}; if (!VirtualProtect(p.stub, 256, PAGE_EXECUTE_READ, &previous)) return GetLastError();
    FlushInstructionCache(GetCurrentProcess(), p.stub, 256); return ERROR_SUCCESS;
}
bool asar::RenderLifecycleUnchanged(const RenderSwapPatch& p) noexcept {
    return !memcmp(image + RenderSwapRva, p.original, RenderSwapBytes) &&
        *reinterpret_cast<Callback*>(image + 0x6cb5848) == prepare &&
        *reinterpret_cast<Callback*>(image + 0x6cb5850) == reload &&
        *reinterpret_cast<Callback*>(image + 0x6cb5858) == release &&
        *reinterpret_cast<TryFrame*>(image + 0x3284d00) == originalTry;
}
void asar::CommitRenderSwapPatch(RenderSwapPatch& p) noexcept {
    originalSwap = reinterpret_cast<Swap>(p.stub);
    memcpy(image + RenderSwapRva, p.patch, RenderSwapBytes);
    FlushInstructionCache(GetCurrentProcess(), image + RenderSwapRva, RenderSwapBytes); p.committed = true;
}
DWORD asar::RollbackRenderSwapPatch(RenderSwapPatch& p) noexcept {
    if (!image || !p.stub) return ERROR_INVALID_STATE;
    if (!p.committed) return ERROR_SUCCESS;
    memcpy(image + RenderSwapRva, p.original, RenderSwapBytes);
    FlushInstructionCache(GetCurrentProcess(), image + RenderSwapRva, RenderSwapBytes);
    p.committed = false;
    originalSwap = nullptr;
    // Destructor frees stub + unwind once committed is false.
    return ERROR_SUCCESS;
}

#include "MaterialPinStreaming.h"
#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <span>

#ifdef ASAR_TEST_MATERIAL_PIN_STREAMING
extern "C" { asar::pinstreaming::State AsarMaterialPinStreamingState{}; }
#else
extern "C" { __declspec(dllexport) asar::pinstreaming::State AsarMaterialPinStreamingState{}; }
#endif

namespace asar::pinstreaming {
namespace {
using Objects = void(__fastcall*)(uintptr_t);
using Lock = uintptr_t(__fastcall*)(uintptr_t, void*);
using Unlock = void(__fastcall*)(uintptr_t, uint32_t, uint32_t);
using Add = void(__fastcall*)(uintptr_t, const uint32_t*);
using EnumVariantMaterials = void(__fastcall*)(const void*, int32_t, void*);

struct Entry {
    Objects objects{};
    Lock lock{};
    Unlock unlock{};
    Add add{};
    EnumVariantMaterials enumVariantMaterials{};
} entry;

// The guard points to the stored lock value. The unlock entry takes that value.
struct Guard { uintptr_t lock; uint8_t held; };

uintptr_t base{};
volatile LONG live{};      // the patch transaction has committed
volatile LONG inside{};    // prevent overlapping prediction callbacks
constexpr size_t MaxPinSnapshot = 512;
constexpr size_t MaxNativeFramePinSnapshot = 8192;
constexpr unsigned ReportInterval = 600;
constexpr uint32_t BitmapGroup = 0x6269746d;
constexpr uint32_t ModelGroup = 0x686c6d74;
constexpr uint32_t RenderModelGroup = 0x6d6f6465;
unsigned noAddCallbacks{};

inline void storeU32(uint32_t& field, uint32_t value) noexcept {
    InterlockedExchange(reinterpret_cast<volatile LONG*>(&field), static_cast<LONG>(value));
}
inline uint32_t loadU32(const uint32_t& field) noexcept {
    return static_cast<uint32_t>(InterlockedCompareExchange(
        reinterpret_cast<volatile LONG*>(const_cast<uint32_t*>(&field)), 0, 0));
}
inline uint64_t addU64(uint64_t& field, uint64_t delta) noexcept {
    return static_cast<uint64_t>(InterlockedExchangeAdd64(
        reinterpret_cast<volatile LONG64*>(&field), static_cast<LONG64>(delta))) + delta;
}
inline void storeU64(uint64_t& field, uint64_t value) noexcept {
    InterlockedExchange64(reinterpret_cast<volatile LONG64*>(&field), static_cast<LONG64>(value));
}
inline uint64_t loadU64(const uint64_t& field) noexcept {
    return static_cast<uint64_t>(InterlockedCompareExchange64(
        reinterpret_cast<volatile LONG64*>(const_cast<uint64_t*>(&field)), 0, 0));
}

bool copyOut(uintptr_t address, void* destination, size_t bytes) noexcept {
    if (!address) return false;
    __try { memcpy(destination, reinterpret_cast<const void*>(address), bytes); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
template<class T> bool read(uintptr_t address, T& value) noexcept {
    return copyOut(address, &value, sizeof(T));
}

struct PinnedDefinition {
    uint32_t tag{};
    int32_t variantIndex{-1};
    bool operator==(const PinnedDefinition&) const = default;
};

// In-order traversal of the native red-black tree. Only scalar keys outlive the lock.
size_t snapshotDefinitions(uintptr_t head, PinnedDefinition (&out)[MaxPinSnapshot], bool& stopped) noexcept {
    uintptr_t node{};
    if (!head || !read(head + 8, node)) return 0;
    uintptr_t stack[64]{};
    size_t depth = 0, found = 0;
    unsigned visited = 0;
    for (;;) {
        while (node) {
            uint8_t isHead{};
            if (!read(node + 0x19, isHead)) return 0;
            if (isHead) break;
            if (depth == _countof(stack) || visited == WalkLimit) {
                stopped = true;
                return 0;
            }
            stack[depth++] = node;
            ++visited;
            if (!read(node, node)) return 0;
        }
        if (!depth) return found;
        const auto current = stack[--depth];
        int32_t pinCount{};
        if (!read(current + 0x24, pinCount)) return 0;
        if (pinCount > 0 && found < MaxPinSnapshot) {
            if (!read(current + 0x1C, out[found])) return 0;
            ++found;
        }
        if (!read(current + 0x10, node)) return 0;
    }
}

size_t pinnedDefinitions(PinnedDefinition (&out)[MaxPinSnapshot]) noexcept {
    Guard guard{};
    const auto lockSlot = base + PinLockRva;
    uintptr_t lockHandle{};
    if (!read(lockSlot, lockHandle) || !lockHandle) return 0;
    bool stopped = false;
    size_t found = 0;
    __try {
        entry.lock(lockSlot, &guard);
        uintptr_t head{};
        if (guard.held && read(base + PinMapRva, head)) found = snapshotDefinitions(head, out, stopped);
    } __finally {
        if (guard.held) {
            uintptr_t handle{};
            entry.unlock(read(guard.lock, handle) && handle ? handle : lockHandle, 0, 0);
        }
    }
    if (stopped) addU64(AsarMaterialPinStreamingState.walkStops, 1);
    return found;
}

struct TagPoolView {
    uintptr_t storage{};
    uint32_t count{};
};

bool readTagPool(uintptr_t pool, TagPoolView& view) noexcept {
    uint64_t stride{};
    return read(pool + 0x20, stride) && stride == RowBytes &&
        read(pool + 0x4C, view.count) && view.count && view.count <= MaxRows &&
        read(pool + 0x58, view.storage) && view.storage;
}

struct LoadedTagInfo {
    uintptr_t group{}, root{};
};

bool TryInspectLoadedTag(uintptr_t image, uint32_t tag, LoadedTagInfo& out) noexcept {
    uintptr_t fastTable{}, pool{};
    if (tag == UINT32_MAX || !(tag & 0xFFFFu) ||
        !read(image + FastTagTableRva, fastTable) || !fastTable ||
        !read(image + TagPoolRva, pool) || !pool) return false;

    TagPoolView view{};
    const auto index = static_cast<uintptr_t>(tag >> 15);
    if (!readTagPool(pool, view) || index >= view.count) return false;
    const auto row = view.storage + index * RowBytes;
    uint32_t handle{};
    uintptr_t alternate{};
    uint16_t flags{};
    uint8_t loaded{};
    if (!read(row, handle) || handle != tag ||
        !read(row + 0x08, alternate) || alternate ||
        !read(row + 0x50, flags) || (flags & 0xC018u) ||
        !read(row + 0x40, loaded)) return false;
    if (!loaded) {
        int32_t loadState{};
        if (!read(row + 0x3C, loadState) || loadState != 3) return false;
    }

    uintptr_t group{}, root{}, fastRoot{}, published{};
    uint32_t rootHandle{};
    if (!read(row + 0x20, group) || !read(row + 0x28, root) || !root ||
        !read(fastTable + index * sizeof(uintptr_t), fastRoot) || fastRoot != root ||
        !read(root + 0x0C, rootHandle) || rootHandle != tag ||
        !read(image + FastTagTableRva, published) || published != fastTable) return false;
    out = {group, root};
    return true;
}

struct TagGroupTable {
    uintptr_t begin{};
    size_t count{};
};

bool readTagGroups(uintptr_t image, TagGroupTable& groups) noexcept {
    uintptr_t end{};
    if (!read(image + TagGroupsBeginRva, groups.begin) || !groups.begin ||
        !read(image + TagGroupsEndRva, end) || end <= groups.begin) return false;
    const auto bytes = end - groups.begin;
    groups.count = bytes / TagGroupStride;
    return bytes % TagGroupStride == 0 && groups.count <= MaxTagGroups;
}

bool readGroupType(const TagGroupTable& groups, uintptr_t group, uint32_t& type) noexcept {
    if (group < groups.begin) return false;
    const auto offset = group - groups.begin;
    return offset % TagGroupStride == 0 && offset / TagGroupStride < groups.count && read(group + 0x0C, type);
}

bool InheritsObjectGroup(const TagGroupTable& groups, uintptr_t group, uint32_t type) noexcept {
    if (type == ObjectGroup) return true;
    uint32_t parent{};
    if (!read(group + 0x10, parent)) return false;
    for (unsigned depth = 0; depth < MaxGroupParentDepth; ++depth) {
        if (parent == UINT32_MAX) return false;
        if (parent == ObjectGroup) return true;
        size_t i = 0;
        for (; i < groups.count; ++i) {
            const auto row = groups.begin + i * TagGroupStride;
            if (!read(row + 0x0C, type)) return false;
            if (type != parent) continue;
            if (!read(row + 0x10, parent)) return false;
            break;
        }
        if (i == groups.count) return false;
    }
    return false;
}

struct PinCandidates {
    uint32_t tags[MaxExpandedCandidates]{};
    size_t count{}, examined{}, notMaterial{}, notLoaded{};

    void add(uint32_t tag) noexcept {
        auto* end = tags + count;
        if (count < MaxExpandedCandidates && std::find(tags, end, tag) == end)
            tags[count++] = tag;
    }

};

struct VariantCallbackContext {
    uintptr_t image;
    const TagGroupTable& groups;
    PinCandidates& candidates;
};

using VariantHolder = uintptr_t[8];
static_assert(sizeof(VariantHolder) == 64);

uintptr_t* __fastcall copyVariantCallback(const uintptr_t* self, uintptr_t* destination) noexcept {
    if (destination) {
        destination[0] = self[0];
        destination[1] = self[1];
        std::fill_n(destination + 2, 6, uintptr_t{});
    }
    return destination;
}

void __fastcall collectVariantMaterial(const uintptr_t* self, const uint32_t* material) noexcept {
    auto& context = *reinterpret_cast<VariantCallbackContext*>(self[1]);
    LoadedTagInfo info{};
    uint32_t tag{};
    if (!read(reinterpret_cast<uintptr_t>(material), tag) || !TryInspectLoadedTag(context.image, tag, info)) {
        ++context.candidates.notLoaded;
        return;
    }
    uint32_t type{};
    if (!readGroupType(context.groups, info.group, type) || type != MaterialGroup) {
        ++context.candidates.notMaterial;
        return;
    }
    context.candidates.add(tag);
}

void __fastcall destroyVariantCallback(const uintptr_t*, uint8_t) noexcept {}
uintptr_t* __fastcall emptyVariantMove(const uintptr_t*, uintptr_t*) noexcept { return nullptr; }
const void* __fastcall emptyVariantTarget(const uintptr_t*) noexcept { return nullptr; }

struct VariantCallbackVtable {
    uintptr_t* (__fastcall* copy)(const uintptr_t*, uintptr_t*);
    uintptr_t* (__fastcall* move)(const uintptr_t*, uintptr_t*);
    void (__fastcall* invoke)(const uintptr_t*, const uint32_t*);
    const void* (__fastcall* type)(const uintptr_t*);
    void (__fastcall* destroy)(const uintptr_t*, uint8_t);
    const void* (__fastcall* target)(const uintptr_t*);
};
static_assert(sizeof(VariantCallbackVtable) == 6 * sizeof(uintptr_t));
const VariantCallbackVtable kVariantCallbackVtable{
    copyVariantCallback, emptyVariantMove, collectVariantMaterial, emptyVariantTarget,
    destroyVariantCallback, emptyVariantTarget};

void expandObject(uintptr_t image, const TagGroupTable& groups, uintptr_t object, int32_t variantIndex,
    EnumVariantMaterials enumerate, PinCandidates& candidates) noexcept {
    constexpr struct { unsigned offset; uint32_t type; } chain[]{{0xBC, ModelGroup}, {0x2C, RenderModelGroup}};
    auto root = object;
    uint32_t dependency{};
    for (const auto& link : chain) {
        LoadedTagInfo info{};
        if (!read(root + link.offset, dependency) || !TryInspectLoadedTag(image, dependency, info)) {
            ++candidates.notLoaded;
            return;
        }
        uint32_t type{};
        if (!readGroupType(groups, info.group, type) || type != link.type) {
            ++candidates.notMaterial;
            return;
        }
        root = info.root;
    }

    // Forge has already tried to resolve the default variant before storing -1.
    // Use the render model's dependencies without traversing the object or hlmt.
    if (variantIndex == -1) {
        candidates.add(dependency);
        return;
    }

    VariantCallbackContext context{image, groups, candidates};
    alignas(16) VariantHolder holder{};
    holder[0] = reinterpret_cast<uintptr_t>(&kVariantCallbackVtable);
    holder[1] = reinterpret_cast<uintptr_t>(&context);
    // The native callee consumes the holder, including its +0x38 pointer.
    holder[7] = reinterpret_cast<uintptr_t>(&holder);
    const auto before = candidates.count;
    __try { enumerate(reinterpret_cast<const void*>(object), variantIndex, holder); }
    __except (EXCEPTION_EXECUTE_HANDLER) { candidates.count = before; }
}

void expandPins(uintptr_t image, std::span<const PinnedDefinition> definitions,
    EnumVariantMaterials enumerate, PinCandidates& candidates) noexcept {
    TagGroupTable groups{};
    if (!readTagGroups(image, groups)) return;
    for (size_t i = 0; i < definitions.size(); ++i) {
        const auto& pin = definitions[i];
        ++candidates.examined;
        const auto previous = definitions.first(i);
        if (std::find(previous.begin(), previous.end(), pin) != previous.end()) continue;

        LoadedTagInfo tag{};
        if (!TryInspectLoadedTag(image, pin.tag, tag)) {
            ++candidates.notLoaded;
            continue;
        }
        uint32_t type{};
        if (!readGroupType(groups, tag.group, type)) {
            ++candidates.notMaterial;
        } else if (type == MaterialGroup || type == BitmapGroup) {
            candidates.add(pin.tag);
        } else if (pin.variantIndex >= -1 && InheritsObjectGroup(groups, tag.group, type)) {
            expandObject(image, groups, tag.root, pin.variantIndex, enumerate, candidates);
        } else {
            ++candidates.notMaterial;
        }
    }
}

struct FramePins {
    uint32_t tags[MaxNativeFramePinSnapshot];
    size_t count{};

    bool listed(uint32_t tag) const noexcept {
        return std::binary_search(tags, tags + count, tag);
    }
};

bool readFramePins(uintptr_t frame, FramePins& result) noexcept {
    uintptr_t bounds[3]{};
    if (!read(frame + 0x18, bounds)) return false;
    const auto [begin, end, capacityEnd] = bounds;
    if (end < begin || capacityEnd < end || (!begin && capacityEnd) ||
        (begin | end | capacityEnd) % alignof(uint32_t) != 0) return false;
    const auto bytes = end - begin;
    result.count = bytes / sizeof(uint32_t);
    if (result.count > MaxNativeFramePinSnapshot) return false;
    if (bytes && !copyOut(begin, result.tags, bytes)) return false;
    std::sort(result.tags, result.tags + result.count);
    return true;
}

size_t appendPins(uintptr_t frame, const PinCandidates& candidates) noexcept {
    if (!candidates.count) return 0;
    FramePins nativePins;
    if (!readFramePins(frame, nativePins)) return 0;

    // Each prediction replaces the previous declaration. Forge owns vector growth
    // and the page and upload budgets for this complete set of keys.
    size_t added = 0;
    for (const auto& tag : std::span{candidates.tags}.first(candidates.count)) {
        if (nativePins.listed(tag)) continue;
        __try { entry.add(frame, &tag); }
        __except (EXCEPTION_EXECUTE_HANDLER) {
            addU64(AsarMaterialPinStreamingState.overflows, 1);
            break;
        }
        ++added;
    }
    return added;
}

void report(bool noAddInterval = false) noexcept {
    auto& state = AsarMaterialPinStreamingState;
    const auto lastPins = loadU32(state.lastPins);
    if (!lastPins) return;
    const auto frames = loadU64(state.frames);
    if (!noAddInterval) {
        const auto reportFrame = loadU64(state.reportFrame);
        if (reportFrame && frames < reportFrame + ReportInterval) return;
        storeU64(state.reportFrame, frames ? frames : 1);
    }
    char line[320]{};
    const auto length = sprintf_s(line,
        "{\"event\":\"render.material-pin-streaming\",\"pins\":%u,\"addedLast\":%u,\"added\":%llu,\"frames\":%llu,\"notMaterial\":%llu,\"notLoaded\":%llu,\"walkStops\":%llu}",
        lastPins, loadU32(state.addedLast), static_cast<unsigned long long>(loadU64(state.added)),
        static_cast<unsigned long long>(frames), static_cast<unsigned long long>(loadU64(state.notMaterial)),
        static_cast<unsigned long long>(loadU64(state.notLoaded)), static_cast<unsigned long long>(loadU64(state.walkStops)));
    if (length <= 0) return;
    using WriteDiag = DWORD(WINAPI*)(const char*, uint32_t);
    static std::atomic<WriteDiag> write{};
    auto fn = write.load(std::memory_order_acquire);
    if (!fn) {
        if (const auto module = GetModuleHandleW(L"AsarNexus.Diagnostics.dll")) {
            fn = reinterpret_cast<WriteDiag>(GetProcAddress(module, "AsarWriteDiagnosticEvent"));
            if (fn) write.store(fn, std::memory_order_release);
        }
    }
    if (fn) (void)fn(line, static_cast<uint32_t>(length));
}

void predictPins(uintptr_t callback) noexcept {
    auto& state = AsarMaterialPinStreamingState;
    uintptr_t frame{};
    if (callback && read(callback + 8, frame) && frame) {
        PinnedDefinition definitions[MaxPinSnapshot]{};
        const auto found = pinnedDefinitions(definitions);
        storeU32(state.lastPins, static_cast<uint32_t>(found));
        for (size_t i = 0; i < found && i < _countof(state.lastTags); ++i)
            storeU32(state.lastTags[i], definitions[i].tag);
        if (!found) {
            storeU32(state.addedLast, 0);
            return;
        }

        PinCandidates candidates{};
        expandPins(base, {definitions, found}, entry.enumVariantMaterials, candidates);
        addU64(state.examined, candidates.examined);
        if (candidates.notLoaded) addU64(state.notLoaded, candidates.notLoaded);
        if (candidates.notMaterial) addU64(state.notMaterial, candidates.notMaterial);

        const auto added = appendPins(frame, candidates);
        storeU32(state.addedLast, static_cast<uint32_t>(added));
        if (added) {
            addU64(state.frames, 1);
            addU64(state.added, added);
            report();
        } else if (++noAddCallbacks == ReportInterval) {
            noAddCallbacks = 0;
            report(true);
        }
    }
}

// Run the native instance walk first. The callback borrows the frame at +8.
void __fastcall predicted(uintptr_t callback) noexcept {
    const auto incoming = GetLastError();
    if (entry.objects) {
        __try { entry.objects(callback); }
        __except (EXCEPTION_EXECUTE_HANDLER) { SetLastError(incoming); return; }
    }
    // Rolled back or never committed: Forge's own walk ran, and nothing else may touch its maps.
    if (!InterlockedCompareExchange(&live, 0, 0)) { SetLastError(incoming); return; }
    if (!base || !entry.add || !entry.lock || !entry.unlock || !entry.enumVariantMaterials) {
        SetLastError(incoming);
        return;
    }
    if (InterlockedExchange(&inside, 1) != 0) { SetLastError(incoming); return; }
    __try {
        predictPins(callback);
    } __finally {
        InterlockedExchange(&inside, 0);
        SetLastError(incoming);
    }
}
} // namespace
} // namespace asar::pinstreaming

DWORD asar::PrepareMaterialPinStreaming(unsigned char* image, NativePatchSet& patches) {
    using namespace asar::pinstreaming;
    if (!image) return ERROR_INVALID_PARAMETER;
    if (live) return ERROR_ALREADY_INITIALIZED;
    const auto at = reinterpret_cast<uintptr_t>(image);
    // The call this replaces must still be Forge's pinned-object walk.
    unsigned char call[5]{};
    if (!copyOut(at + PinnedObjectsCallRva, call, sizeof(call))) return ERROR_INVALID_ADDRESS;
    if (call[0] != 0xe8) return ERROR_REVISION_MISMATCH;
    int32_t relative{};
    memcpy(&relative, call + 1, sizeof(relative));
    if (at + PinnedObjectsCallRva + 5 + static_cast<intptr_t>(relative) != at + PinnedObjectsRva) return ERROR_REVISION_MISMATCH;
    // ... and the walk it chains to, lock/unlock helpers, and Forge's list append
    // must match the signatures verified for this build.
    static constexpr unsigned char objects[16] = {
        0x40, 0x57, 0x48, 0x83, 0xec, 0x40, 0x48, 0xc7, 0x44, 0x24, 0x20, 0xfe, 0xff, 0xff, 0xff, 0x48};
    static constexpr unsigned char append[9] = {0x48, 0x83, 0xc1, 0x18, 0xe9, 0x67, 0x3b, 0x00, 0x00};
    static constexpr unsigned char lockShared[16] = {
        0x40, 0x53, 0x48, 0x83, 0xec, 0x40, 0x33, 0xc0, 0x48, 0x89, 0x0a, 0x48, 0x8b, 0x09, 0x48, 0x8b};
    static constexpr unsigned char unlockShared[16] = {
        0x48, 0x89, 0x5c, 0x24, 0x10, 0x48, 0x89, 0x6c, 0x24, 0x18, 0x57, 0x48, 0x83, 0xec, 0x50, 0x41};
    unsigned char got[16]{};
    if (!copyOut(at + PinnedObjectsRva, got, sizeof(objects)) || memcmp(got, objects, sizeof(objects)))
        return ERROR_REVISION_MISMATCH;
    if (!copyOut(at + AddMaterialRva, got, sizeof(append)) || memcmp(got, append, sizeof(append)))
        return ERROR_REVISION_MISMATCH;
    if (!copyOut(at + LockSharedRva, got, sizeof(lockShared)) || memcmp(got, lockShared, sizeof(lockShared)))
        return ERROR_REVISION_MISMATCH;
    if (!copyOut(at + UnlockRva, got, sizeof(unlockShared)) || memcmp(got, unlockShared, sizeof(unlockShared)))
        return ERROR_REVISION_MISMATCH;
    if (!copyOut(at + EnumObjectVariantMaterialsRva, got, sizeof(EnumObjectVariantMaterialsPrologue)) ||
        memcmp(got, EnumObjectVariantMaterialsPrologue, sizeof(EnumObjectVariantMaterialsPrologue)))
        return ERROR_REVISION_MISMATCH;
    // The tag pool has to be readable: every pin is checked against it.
    uintptr_t pool{};
    if (!read(at + TagPoolRva, pool) || !pool) return ERROR_NOT_READY;
    TagPoolView view{};
    TagGroupTable groups{};
    if (!readTagPool(pool, view) || !readTagGroups(at, groups)) return ERROR_INVALID_DATA;
    if (const auto error = patches.Redirect(image + PinnedObjectsCallRva, call,
            reinterpret_cast<const void*>(&predicted), true)) return error;
    base = at;
    entry.objects = reinterpret_cast<Objects>(at + PinnedObjectsRva);
    entry.lock = reinterpret_cast<Lock>(at + LockSharedRva);
    entry.unlock = reinterpret_cast<Unlock>(at + UnlockRva);
    entry.add = reinterpret_cast<Add>(at + AddMaterialRva);
    entry.enumVariantMaterials = reinterpret_cast<EnumVariantMaterials>(at + EnumObjectVariantMaterialsRva);
    AsarMaterialPinStreamingState.bytes = sizeof(AsarMaterialPinStreamingState);
    storeU32(AsarMaterialPinStreamingState.installed, 0);
    return ERROR_SUCCESS;
}

void asar::CommitMaterialPinStreaming() noexcept {
    using namespace pinstreaming;
    if (!base) return;
    storeU32(AsarMaterialPinStreamingState.installed, 1);
    InterlockedExchange(&live, 1);
}

void asar::RollbackMaterialPinStreaming() noexcept {
    using namespace pinstreaming;
    InterlockedExchange(&live, 0);
    base = 0;
    entry = Entry{};
    noAddCallbacks = 0;
    storeU32(AsarMaterialPinStreamingState.installed, 0);
}

asar::pinstreaming::State asar::ObserveMaterialPinStreaming() noexcept {
    using namespace pinstreaming;
    auto& s = AsarMaterialPinStreamingState;
    asar::pinstreaming::State snap{};
    snap.magic = s.magic;
    snap.version = s.version;
    snap.bytes = s.bytes;
    snap.installed = loadU32(s.installed);
    snap.reserved = loadU32(s.reserved);
    snap.lastPins = loadU32(s.lastPins);
    snap.addedLast = loadU32(s.addedLast);
    snap.pinGeneration = loadU32(s.pinGeneration);
    snap.frames = loadU64(s.frames);
    snap.added = loadU64(s.added);
    snap.examined = loadU64(s.examined);
    snap.notMaterial = loadU64(s.notMaterial);
    snap.notLoaded = loadU64(s.notLoaded);
    snap.overflows = loadU64(s.overflows);
    snap.walkStops = loadU64(s.walkStops);
    snap.reportFrame = loadU64(s.reportFrame);
    for (size_t i = 0; i < _countof(snap.lastTags); ++i) snap.lastTags[i] = loadU32(s.lastTags[i]);
    return snap;
}

std::string asar::MaterialPinStreamingEvidence() {
    const auto state = ObserveMaterialPinStreaming();
    char text[320]{};
    if (sprintf_s(text,
            "{\"installed\":%u,\"pins\":%u,\"addedLast\":%u,\"added\":%llu,\"frames\":%llu,\"examined\":%llu,"
            "\"notMaterial\":%llu,\"notLoaded\":%llu,\"walkStops\":%llu,\"overflows\":%llu}",
            state.installed, state.lastPins, state.addedLast,
            static_cast<unsigned long long>(state.added), static_cast<unsigned long long>(state.frames),
            static_cast<unsigned long long>(state.examined), static_cast<unsigned long long>(state.notMaterial),
            static_cast<unsigned long long>(state.notLoaded), static_cast<unsigned long long>(state.walkStops),
            static_cast<unsigned long long>(state.overflows)) <= 0) return "{}";
    return text;
}

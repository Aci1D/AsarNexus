// Apply and observe Forge's own AI dialogue switches. See AiDialogueSwitch.h.
#include "AiDialogueSwitch.h"
#include "AiVoiceSelection.h"
#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>

namespace {
using namespace asar::aidialogue;

uintptr_t image{};
std::atomic<uint32_t> installed{};
std::atomic<uint32_t> restored{};
Switches before{};
Switches observed{};
uintptr_t observedBlock{};
uint32_t samples{}, contextMisses{}, observedThread{}, changedMask{};
bool armed{};
std::atomic<bool> voiceGuardPrepared{};
std::mutex stateMutex;

bool readBytes(uintptr_t address, void* out, size_t bytes) noexcept {
    if (!address) return false;
    __try { memcpy(out, reinterpret_cast<const void*>(address), bytes); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
bool writeByte(uintptr_t address, uint8_t value) noexcept {
    if (!address) return false;
    __try { *reinterpret_cast<volatile uint8_t*>(address) = value; return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

// The globals block, through the thread-local slot the game itself uses.
uintptr_t globals() noexcept {
    if (!image) return 0;
    uint32_t slot{};
    if (!readBytes(image + SlotRva, &slot, sizeof(slot)) || slot >= 128) return 0;
    uintptr_t teb{};
    __try { teb = static_cast<uintptr_t>(__readgsqword(0x58)); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return 0; }
    uintptr_t block{};
    if (!teb || !readBytes(teb + static_cast<uintptr_t>(slot) * 8, &block, sizeof(block)) || !block) return 0;
    uintptr_t table{};
    if (!readBytes(block + ThreadBlockOffset, &table, sizeof(table)) || !table) return 0;
    return table;
}
}

asar::aidialogue::Switches asar::aidialogue::ReadSwitches(uintptr_t block) noexcept {
    Switches switches;
    if (!block) return switches;
    switches.readable = readBytes(block + DialogueOffset, &switches.dialogue, 1) &&
        readBytes(block + UpdatingOffset, &switches.updating, 1) &&
        readBytes(block + PlayerOffset, &switches.player, 1);
    return switches;
}

uint32_t asar::aidialogue::EnableSwitches(uintptr_t block) noexcept {
    if (!block) return 0;
    uint32_t changed = 0;
    const struct { uint32_t offset; uint8_t value; } items[] = {
        {DialogueOffset, 1}, {UpdatingOffset, 1}, {PlayerOffset, 1}};
    for (const auto& item : items) {
        uint8_t current{};
        if (!readBytes(block + item.offset, &current, 1) || current) continue;
        if (writeByte(block + item.offset, item.value)) ++changed;
    }
    return changed;
}

DWORD asar::PrepareAiDialogue(unsigned char* base) noexcept {
    const std::lock_guard guard(stateMutex);
    if (!base) return ERROR_INVALID_PARAMETER;
    if (image) return ERROR_ALREADY_INITIALIZED;
    // The handler that owns these bytes must still be this build's: `mov edx,[rip+..]` then `mov rax, gs:[0x58]`.
    // These two instructions occupy 15 bytes. The following byte is 0x41
    // (the next instruction's REX prefix), not another zero in the GS operand.
    static constexpr unsigned char prologue[] = {0x8B, 0x15, 0xE6, 0xC9, 0xDF, 0x04, 0x65, 0x48,
                                               0x8B, 0x04, 0x25, 0x58, 0x00, 0x00, 0x00};
    unsigned char got[sizeof(prologue)]{};
    if (!readBytes(reinterpret_cast<uintptr_t>(base) + DialogueHandlerRva, got, sizeof(got))) return ERROR_INVALID_ADDRESS;
    if (memcmp(got, prologue, sizeof(prologue))) return ERROR_REVISION_MISMATCH;
    image = reinterpret_cast<uintptr_t>(base);
    before = {}; observed = {}; observedBlock = 0;
    samples = contextMisses = observedThread = changedMask = 0; armed = false;
    return ERROR_SUCCESS;
}

void asar::CommitAiDialogue(bool apply) noexcept {
    const std::lock_guard guard(stateMutex);
    if (!image) return;
    installed.store(1);
    armed = apply;
}

DWORD asar::PrepareAiVoiceSelection(unsigned char* base, NativePatchSet& patches) {
    // 115BBE0 voice selection, resolver 27F5300 -> nullable object slot +16.
    // Verified from exception-35248: RAX=0 at 115BEE6, reading address A72.
    constexpr unsigned char expected[]{0xe8,0x1a,0x94,0x69,0x01,0x0f,0xb7,0x88,0x72,0x0a,0,0,0x48,0x03,0xc8};
    unsigned char got[sizeof(expected)]{};
    if (!base || !readBytes(reinterpret_cast<uintptr_t>(base)+0x115bee1,got,sizeof(got)) || memcmp(got,expected,sizeof(got))) return ERROR_REVISION_MISMATCH;
    const auto code=aidialogue::VoiceSelectionGuard(reinterpret_cast<uintptr_t>(base)+0x115be70,reinterpret_cast<uintptr_t>(base)+0x115beed);
    const auto entry=patches.Emit(code);
    const auto result=patches.Redirect(base+0x115bee6,std::span(expected).subspan(5,7),entry);
    if (!result) voiceGuardPrepared=true;
    return result;
}

void asar::ServiceAiDialogue() noexcept {
    const std::lock_guard guard(stateMutex);
    if (!image || !installed.load()) return;
    ++samples;
    const auto block = globals();
    auto current = ReadSwitches(block);
    if (!current.readable) {
        // A missing context is not a new level. Keep ownership for a later
        // sample of the same block; rollback still resolves current TLS first.
        ++contextMisses; observed = {};
        return;
    }
    if (block != observedBlock) { before = current; changedMask = 0; observedBlock = block; }
    observedThread = GetCurrentThreadId();
    if (armed) {
        const uint32_t mask = (!current.dialogue ? 1u : 0u) | (!current.updating ? 2u : 0u) | (!current.player ? 4u : 0u);
        restored.fetch_add(EnableSwitches(block));
        current = ReadSwitches(block);
        if (current.readable) changedMask |= mask & ((current.dialogue ? 1u : 0u) | (current.updating ? 2u : 0u) | (current.player ? 4u : 0u));
    }
    observed = current;
}

void asar::RollbackAiDialogue() noexcept {
    const std::lock_guard guard(stateMutex);
    // Never dereference a saved map pointer on the remote probe thread.
    if (image && before.readable && changedMask) {
        const auto block = globals();
        if (block && block == observedBlock) {
            const struct { uint32_t offset; uint8_t value; } items[] = {
                {DialogueOffset, before.dialogue}, {UpdatingOffset, before.updating}, {PlayerOffset, before.player}};
            for (unsigned i = 0; i < 3; ++i)
                if (changedMask & (1u << i)) (void)writeByte(block + items[i].offset, items[i].value);
        }
    }
    restored.store(0);
    installed.store(0);
    image = 0;
    observed = {}; before = {}; observedBlock = 0; changedMask = 0; armed = false;
    voiceGuardPrepared = false;
}

asar::aidialogue::Status asar::ObserveAiDialogue() noexcept {
    const std::lock_guard guard(stateMutex);
    const auto current = observed;
    Status status{installed.load(), current.readable ? 1u : 0u, restored.load(), current.dialogue, current.updating,
        current.player, before.dialogue, before.updating, before.player, samples, contextMisses, observedThread,
        current.readable && current.dialogue && current.updating && current.player ? 1u : 0u};
    return status;
}

std::string asar::AiDialogueEvidence() {
    const auto status = ObserveAiDialogue();
    char text[384]{};
    if (sprintf_s(text,
            "{\"installed\":%u,\"readable\":%u,\"restored\":%u,\"dialogue\":%u,\"updating\":%u,\"player\":%u,"
            "\"before\":[%u,%u,%u],\"samples\":%u,\"contextMisses\":%u,\"thread\":%u,\"ready\":%u,\"voiceSelectionGuard\":%u}",
            status.installed, status.readable, status.restored, status.dialogue, status.updating, status.player,
            status.beforeDialogue, status.beforeUpdating, status.beforePlayer, status.samples, status.contextMisses, status.thread, status.ready,
            status.installed && voiceGuardPrepared ? 1u : 0u) <= 0) return "{}";
    return text;
}

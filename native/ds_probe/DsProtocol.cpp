// Forge 12719 <-> LocalDS 97230. Three permanent, byte-guarded INT3 sites;
// translation is enabled by a host ticket and checked against the live session.
// No diagnostic hooks, socket replacement, join predicate bypass or game-state writes.
#include "DsProbe.h"
#include "DsProtocolTicket.h"
#include <cstring>

namespace dsprobe {
namespace {
struct Site { uintptr_t rva; unsigned char bytes[7]; size_t length; };
constexpr Site sites[] = {
    {0x2818F8D, {0x8b,0x84,0x24,0xa8,0,0,0}, 7},
    {0x250362F, {0x44,0x8b,0x43,0x38}, 4},
    {0x25038D2, {0xe8,0x59,0x49,0xca,0xff}, 5},
};
SRWLOCK gate = SRWLOCK_INIT;
ProtocolTicket current{};
uint64_t lastSequence{};
volatile LONG installed{};
bool anyUnicast{};
template<class T> T read(uintptr_t address) noexcept {
    T value{}; SIZE_T got{};
    ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), &value, sizeof(value), &got);
    return got == sizeof(value) ? value : T{};
}
bool active() noexcept {
    if (!InterlockedCompareExchange(&installed, 0, 0)) return false;
    AcquireSRWLockShared(&gate);
    const auto snapshot = current;
    ReleaseSRWLockShared(&gate);
    uintptr_t gsg{};
    unsigned char id[16]{};
    readSession(&gsg, id);
    return TicketMatchesSession(snapshot, read<uint32_t>(exeBase + 0x6A6A948), gsg, id);
}

bool matchActivePeer(uintptr_t address) noexcept {
    if (!address || !InterlockedCompareExchange(&installed, 0, 0)) return false;
    AcquireSRWLockShared(&gate);
    const auto snapshot = current;
    ReleaseSRWLockShared(&gate);
    if (!snapshot.enabled) return false;

    unsigned char bytes[24]{};
    SIZE_T got{};
    constexpr unsigned char mappedPrefix[12] = {0,0,0,0,0,0,0,0,0,0,0xff,0xff};
    if (!ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), bytes, sizeof(bytes), &got) ||
        got != sizeof(bytes) || memcmp(bytes, mappedPrefix, sizeof(mappedPrefix)) != 0 ||
        bytes[18] != 16 || bytes[19] != 0) return false;
    uintptr_t gsg{};
    unsigned char id[16]{};
    readSession(&gsg, id);
    return TicketAllowsPeer(snapshot, bytes + 12, anyUnicast,
        read<uint32_t>(exeBase + 0x6A6A948), gsg, id);
}
uint64_t readBits(uintptr_t stream, unsigned count) {
    auto& used = *reinterpret_cast<unsigned*>(stream+0x38);
    if (used <= 64 && 64-used >= count) {
        auto& accumulator = *reinterpret_cast<uint64_t*>(stream+0x30);
        const auto result = accumulator >> (64-count); accumulator <<= count; used += count;
        *reinterpret_cast<unsigned*>(stream+0x2c) += count; return result;
    }
    return reinterpret_cast<uint64_t(*)(void*,unsigned)>(exeBase+0x3292980)(reinterpret_cast<void*>(stream),count);
}
LONG CALLBACK handler(EXCEPTION_POINTERS* e) {
    if (e->ExceptionRecord->ExceptionCode != EXCEPTION_BREAKPOINT) return EXCEPTION_CONTINUE_SEARCH;
    const auto address = reinterpret_cast<uintptr_t>(e->ExceptionRecord->ExceptionAddress);
    auto* c = e->ContextRecord;
    if (address == exeBase+0x2818F8D) {
        // Change only server-owned temporary version getter outputs for the exact
        // validated peer profile; the three native checks still execute.
        if (matchActivePeer(c->Rbp) && read<uint16_t>(c->Rdi) == 10 &&
            read<uint32_t>(c->Rdi+4) == 12719 && read<uint32_t>(c->Rdi+8) == 12719 &&
            read<uint32_t>(c->Rdi+12) == 0 && read<uint32_t>(c->Rsp+0xa8) == 97230 &&
            read<uint32_t>(c->Rsp+0x30) == 97230 && read<uint32_t>(c->Rsp+0x34) == 0) {
            *reinterpret_cast<uint32_t*>(c->Rsp+0xa8) = 12719;
            *reinterpret_cast<uint32_t*>(c->Rsp+0x30) = 12719;
        }
        c->Rax = read<uint32_t>(c->Rsp+0xa8); c->Rip = address+7;
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    if (address == exeBase+0x250362F) {
        const auto caller = read<uintptr_t>(c->Rsp+0x28);
        uintptr_t source{};
        if (caller == exeBase+0x2504073 || caller == exeBase+0x2504FE4) source = read<uintptr_t>(c->Rsp+0x38)+4;
        if (caller == exeBase+0x262D872) source = read<uintptr_t>(c->Rsp+0x40)+24;
        // The gateway's RDI holds the source address; this reader saved it at
        // RSP+38 before using RDI for its bit mask (2503540/25080F7).
        if (caller == exeBase+0x25080FC) source = read<uintptr_t>(c->Rsp+0x38);
        if (matchActivePeer(source)) {
            const auto present = readBits(c->Rbx,1);
            if (present) readBits(c->Rbx,8);
        }
        c->R8 = read<uint32_t>(c->Rbx+0x38); c->Rip = address+4;
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    if (address == exeBase+0x25038D2) {
        const auto caller = read<uintptr_t>(c->Rsp+0x28);
        const auto destination = caller == exeBase+0x2630027 ? c->R14+24 : c->Rbx-28;
        if ((caller == exeBase+0x2507D3E || caller == exeBase+0x2630027) && matchActivePeer(destination)) {
            auto& used = *reinterpret_cast<unsigned*>(c->Rbx+0x38);
            if (used < 64) {
                ++*reinterpret_cast<unsigned*>(c->Rbx+0x2c); ++used;
                *reinterpret_cast<uint64_t*>(c->Rbx+0x30) <<= 1;
            } else reinterpret_cast<void(*)(void*,uint64_t,unsigned)>(exeBase+0x3293B70)(reinterpret_cast<void*>(c->Rbx),0,1);
        }
        c->Rax = reinterpret_cast<unsigned(*)()>(exeBase+0x21A8230)(); c->Rip = address+5;
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    return EXCEPTION_CONTINUE_SEARCH;
}
bool liveSessionMatches(uint64_t hostObject, const uint8_t gameId[16]) noexcept {
    if (!hostObject) return false;
    uintptr_t liveGsg{}; unsigned char liveId[16]{};
    readSession(&liveGsg, liveId);
    return liveGsg != 0 && liveGsg == hostObject && !memcmp(liveId, gameId, 16);
}

}
bool installProtocol() noexcept {
    if (!stampMatches(exeBase,asar::profiles::kLocalDsExe)) return false;
    for (const auto& site : sites) if (!bytesMatch(site.rva,site.bytes,site.length)) return false;
    const unsigned char reader[] = {0x48,0x89,0x5c,0x24,0x08}, writer[] = {0x44,0x01,0x41,0x2c};
    const unsigned char clock[] = {0xe9,0xdb,0x37,0xa7,0xfe};
    if (!bytesMatch(0x3292980,reader,sizeof(reader)) || !bytesMatch(0x3293B70,writer,sizeof(writer)) ||
        !bytesMatch(0x21A8230,clock,sizeof(clock))) return false;
    char mode[2]{};
    anyUnicast = GetEnvironmentVariableA("ASARNEXUS_DS_PROTOCOL_ANY_UNICAST", mode, sizeof(mode)) == 1 &&
        mode[0] == '1';
    auto veh = AddVectoredExceptionHandler(1,handler); if (!veh) return false;
    size_t count{};
    for (const auto& site : sites) {
        if (!writeCodeByte(exeBase+site.rva,0xcc)) {
            // Keep VEH registered: a thread can already have trapped.
            for (size_t i=0;i<count;++i) writeCodeByte(exeBase+sites[i].rva,sites[i].bytes[0]);
            return false;
        }
        ++count;
    }
    InterlockedExchange(&installed,1); return true;
}
bool protocolControl(const void* data, size_t bytes) noexcept {
    FILETIME created{}, unused{};
    GetProcessTimes(GetCurrentProcess(), &created, &unused, &unused, &unused);
    const uint64_t creation = (uint64_t(created.dwHighDateTime) << 32) | created.dwLowDateTime;
    const uint32_t pid = GetCurrentProcessId();

    ProtocolTicket parsed{};
    uint64_t sequence{};
    uintptr_t gsg{};
    unsigned char id[16]{};
    readSession(&gsg, id);
    const bool valid = DecodeProtocolTicket(data, bytes, creation, pid, gsg, id, parsed, sequence);

    AcquireSRWLockExclusive(&gate);
    if (!valid || sequence <= lastSequence) {
        current = {};
        ReleaseSRWLockExclusive(&gate);
        return false;
    }
    lastSequence = sequence;
    current = parsed;
    ReleaseSRWLockExclusive(&gate);
    log("protocol control enabled=%u gsg=%llx sequence=%llu peers=%u",
        parsed.enabled, parsed.hostObject, sequence, parsed.peerCount);
    return true;
}
void protocolDisconnect() noexcept {
    AcquireSRWLockExclusive(&gate); current = {}; ReleaseSRWLockExclusive(&gate);
}
uint32_t protocolFlags() noexcept { return (InterlockedCompareExchange(&installed,0,0) ? 0x100u : 0u) | (active() ? 0x200u : 0u); }
void protocolAppliedState(ProtocolAppliedState* out) noexcept {
    if (!out) return;
    *out = {};
    AcquireSRWLockShared(&gate);
    const ProtocolTicket snap = current;
    const uint64_t seq = lastSequence;
    ReleaseSRWLockShared(&gate);
    out->hasAcceptedControl = seq != 0;
    if (!snap.enabled || !liveSessionMatches(snap.hostObject, snap.gameId)) return;
    out->appliedSequence = seq;
    out->hostObject = snap.hostObject;
    memcpy(out->gameId, snap.gameId, 16);
    out->enabled = snap.enabled;
    out->peerCount = snap.peerCount;
    memcpy(out->peerIpv4s, snap.peerIpv4s, sizeof(snap.peerIpv4s));
}
}

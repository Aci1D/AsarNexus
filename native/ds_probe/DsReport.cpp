#include <winsock2.h>
#include <iphlpapi.h>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include "DsProbe.h"
#include "DsControlPipeReader.h"
#include "DsCampaignWonLatch.h"
#include "DsSelectionObserver.h"
#pragma comment(lib, "iphlpapi.lib")
#pragma comment(lib, "ws2_32.lib")
namespace dsprobe {
namespace {
constexpr uint64_t kHostPregameUpdateRva = 0x254C6F0;
constexpr uint64_t kHostPregameUpdateResumeRva = 0x254C6F2;
constexpr uint64_t kMainLoopRva = 0x0BCA7C0;
constexpr uint64_t kMainLoopResumeRva = 0x0BCA7CF;
constexpr uint64_t kSimPausedRva = 0x12AFE60;
constexpr uint64_t kGameWonGetRva = 0x12D1D40;
constexpr uint64_t kGameGlobalsTlsIndexRva = 0x6618120;
constexpr uint64_t kGameGlobalsModeOffset = 0x8;
constexpr uint64_t kGameGlobalsWonOffset = 0x56758;
constexpr uint64_t kScenarioNameRva = 0x6106168;
constexpr uint64_t kMapStateRva = 0x6106164;
constexpr uint64_t kScnrRva = 0x60F2E68;
constexpr uint64_t kWorldRva = 0x6A6CFF8;
constexpr uint64_t kTickEntriesRva = 0x6A6A0A8;
constexpr uint64_t kFrameRequestedRva = 0x6618118;
constexpr uint64_t kFrameExecutedRva = 0x6618114;
constexpr uint64_t kLifecycleRva = 0x6A6A948;
constexpr uint64_t kHostObjectRva = 0x6A6CDF0 + 0x48;
constexpr uint32_t kExpectedMapId = 158432;
char g_expectedMap[260] = "levels/campaignworld030/w3_halsey/w3_halsey";
SRWLOCK g_expectedMapLock = SRWLOCK_INIT;

using MainLoopFn = uint64_t(__fastcall*)(uint64_t, uint64_t, uint64_t, uint64_t);
using SimPausedFn = uint8_t(__fastcall*)();

volatile LONG64 g_updateCount = 0;
volatile LONG g_simPaused = 0;
DsCampaignWonLatch g_latchedCampaignWon;
struct MainThreadTickSnapshot {
    bool valid{};
    uint64_t scnr{}, world{}, hostObject{};
    uint32_t zones{}, worldState{}, lifecycle{}, next{};
    uint8_t transition{};
    uint8_t gameId[16]{};
    bool campaignWon{};
};
SRWLOCK g_tickSnapshotLock = SRWLOCK_INIT;
MainThreadTickSnapshot g_tickSnapshot{};
MainLoopFn g_origMainLoop = nullptr;
SimPausedFn g_simPausedFn = nullptr;
uint8_t* g_base = nullptr;
uint64_t g_qpcFrequency = 0;
bool ReadMem(uint64_t address, void* target, size_t size) {
  if (!address || !target || !size) return false;
  SIZE_T read = 0;
  return ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), target, size, &read) && read == size;
}

bool ReadMem(const void* address, void* target, size_t size) {
  return ReadMem(reinterpret_cast<uint64_t>(address), target, size);
}

template <typename T>
bool ReadValue(uint64_t address, T& value) {
  return ReadMem(address, &value, sizeof(value));
}

template <typename T>
bool ReadValue(const void* address, T& value) {
  return ReadMem(address, &value, sizeof(value));
}

uint64_t NowQpc() {
  LARGE_INTEGER value{};
  QueryPerformanceCounter(&value);
  return static_cast<uint64_t>(value.QuadPart);
}

bool Udp1343Owned(uint32_t pid) {
  DWORD size = 0;
  GetExtendedUdpTable(nullptr, &size, FALSE, AF_INET, UDP_TABLE_OWNER_PID, 0);
  if (GetLastError() != ERROR_INSUFFICIENT_BUFFER || size == 0) return false;
  auto* buffer = static_cast<unsigned char*>(malloc(size));
  if (!buffer) return false;
  bool owned = false;
  if (GetExtendedUdpTable(buffer, &size, FALSE, AF_INET, UDP_TABLE_OWNER_PID, 0) == NO_ERROR) {
    auto* table = reinterpret_cast<PMIB_UDPTABLE_OWNER_PID>(buffer);
    for (DWORD i = 0; i < table->dwNumEntries; ++i) {
      const auto& row = table->table[i];
      if (row.dwOwningPid == pid && ntohs(static_cast<u_short>(row.dwLocalPort)) == 1343) {
        owned = true;
        break;
      }
    }
  }
  free(buffer);
  return owned;
}

int CollectUdpPorts(uint32_t pid, uint16_t* ports, int maxPorts) {
  int count = 0;
  DWORD size = 0;
  DWORD code = GetExtendedUdpTable(nullptr, &size, FALSE, AF_INET, UDP_TABLE_OWNER_PID, 0);
  if (code == ERROR_INSUFFICIENT_BUFFER && size > 0) {
    auto* buffer = static_cast<unsigned char*>(malloc(size));
    if (buffer) {
      code = GetExtendedUdpTable(buffer, &size, FALSE, AF_INET, UDP_TABLE_OWNER_PID, 0);
      if (code == NO_ERROR) {
        auto* table = reinterpret_cast<PMIB_UDPTABLE_OWNER_PID>(buffer);
        for (DWORD i = 0; i < table->dwNumEntries && count < maxPorts; ++i) {
          if (table->table[i].dwOwningPid == pid) {
            ports[count++] = ntohs(static_cast<u_short>(table->table[i].dwLocalPort));
          }
        }
      }
      free(buffer);
    }
  }
  return count;
}

void NormalizeMap(char* text) {
  for (char* p = text; *p; ++p) {
    if (*p == '\\') *p = '/';
    if (*p >= 'A' && *p <= 'Z') *p = static_cast<char>(*p - 'A' + 'a');
  }
}

MainThreadTickSnapshot readTickState() noexcept {
  MainThreadTickSnapshot sample{};
  sample.valid =
      ReadValue(g_base + kScnrRva, sample.scnr) &&
      ReadValue(g_base + kWorldRva, sample.world) &&
      (!sample.scnr || ReadValue(sample.scnr + 628, sample.zones)) &&
      (!sample.world || ReadValue(sample.world + 32, sample.worldState)) &&
      ReadValue(g_base + kLifecycleRva, sample.lifecycle) &&
      ReadValue(g_base + kLifecycleRva + 208, sample.transition) &&
      ReadValue(g_base + kLifecycleRva + 212, sample.next) &&
      ReadValue(g_base + kHostObjectRva, sample.hostObject) &&
      (!sample.hostObject || ReadMem(sample.hostObject + 0x38, sample.gameId, sizeof(sample.gameId)));
  return sample;
}

bool GetState(ReportFrame& s, const MainThreadTickSnapshot& tick) {
  s = ReportFrame{};
  s.qpc = NowQpc();
  s.pid = GetCurrentProcessId();
  FILETIME created{}, exited{}, kernel{}, user{};
  if (!GetProcessTimes(GetCurrentProcess(), &created, &exited, &kernel, &user)) return false;
  s.creation = (static_cast<uint64_t>(created.dwHighDateTime) << 32) | created.dwLowDateTime;
  if (!ReadValue(g_base + kMapStateRva, s.mapState) ||
      !ReadMem(g_base + kScenarioNameRva, s.loadedMap, sizeof(s.loadedMap) - 1)) return false;
  s.loadedMap[sizeof(s.loadedMap) - 1] = 0;
  NormalizeMap(s.loadedMap);
  s.scnr = tick.scnr;
  s.world = tick.world;
  s.zones = tick.zones;
  s.worldState = tick.worldState;
  if (!ReadValue(g_base + kTickEntriesRva, s.tickEntries) ||
      !ReadValue(g_base + kFrameRequestedRva, s.frameRequested) ||
      !ReadValue(g_base + kFrameExecutedRva, s.frameExecuted)) return false;
  s.lifecycle = tick.lifecycle;
  s.transition = tick.transition;
  s.next = tick.next;
  s.hostObject = tick.hostObject;
  memcpy(s.gameId, tick.gameId, sizeof(s.gameId));
  if (s.hostObject &&
      (!ReadValue(s.hostObject + 0x1540, s.hostState) ||
       !ReadValue(s.hostObject + 0x1468, s.match) ||
       !ReadValue(s.hostObject + 0x78 + 0x1438, s.sessionMode))) return false;
  if (!ReadValue(g_base + kLifecycleRva + 24 + 13 * 8, s.pregame)) return false;
  if (s.pregame &&
      (!ReadValue(s.pregame + 96, s.processing) ||
       !ReadValue(s.pregame + 97, s.processed) ||
       !ReadValue(s.pregame + 98, s.retry) ||
       !ReadValue(s.pregame + 104, s.error) ||
       !ReadValue(s.pregame + 109, s.starting) ||
       !ReadValue(s.pregame + 110, s.precache) ||
       !ReadValue(s.pregame + 148, s.configured) ||
       !ReadValue(s.pregame + 152, s.members))) return false;
  s.updateCount = static_cast<uint64_t>(InterlockedCompareExchange64(&g_updateCount, 0, 0));
  int udpPortCount = CollectUdpPorts(s.pid, s.udpPorts, 16);
  s.udp1343 = false;
  for (int i = 0; i < udpPortCount; ++i) if (s.udpPorts[i] == 1343) s.udp1343 = true;
  s.validMask = 0;
  if ((s.mapState & 0xFFFFu) == 2) s.validMask |= 1u << 0;
  if (s.scnr != 0) s.validMask |= 1u << 1;
  if (s.zones != 0) s.validMask |= 1u << 2;
  if (s.world != 0) s.validMask |= 1u << 3;
  if (s.worldState == 4) s.validMask |= 1u << 4;
  if (s.lifecycle == 13) s.validMask |= 1u << 5;
  if (s.transition == 0) s.validMask |= 1u << 6;
  if (s.next == 13) s.validMask |= 1u << 7;
  if (s.pregame != 0) s.validMask |= 1u << 8;
  if (s.processing == 0) s.validMask |= 1u << 9;
  if (s.processed == 1) s.validMask |= 1u << 10;
  if (s.retry == 0) s.validMask |= 1u << 11;
  if (s.error == 0xFFFFFFFFu) s.validMask |= 1u << 12;
  if (s.starting == 0) s.validMask |= 1u << 13;
  if (s.members == 0) s.validMask |= 1u << 14;
  if (s.updateCount != 0) s.validMask |= 1u << 15;
  AcquireSRWLockShared(&g_expectedMapLock);
  if (strcmp(s.loadedMap, g_expectedMap) == 0) s.validMask |= 1u << 16;
  ReleaseSRWLockShared(&g_expectedMapLock);
  if (s.udp1343) s.validMask |= 1u << 17;
  s.frequency = g_qpcFrequency;
  uint64_t a{}, r{}, p{}, results{}, failed{};
  lobbyCounts(&a, &r, &p, &results, &failed);
  s.lobbyAnswered=a; s.lobbyRefused=r; s.lobbyPassed=p; s.stateResults=results; s.stateFailed=failed;
  return true;
}

LONG CALLBACK reportBreakpoint(EXCEPTION_POINTERS* e) {
    if (e->ExceptionRecord->ExceptionCode != EXCEPTION_BREAKPOINT ||
        e->ExceptionRecord->ExceptionAddress != reinterpret_cast<void*>(exeBase + kHostPregameUpdateRva))
        return EXCEPTION_CONTINUE_SEARCH;
    auto* c = e->ContextRecord;
    const uint64_t pushed = c->R14;
    SIZE_T written{};
    if (!WriteProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(c->Rsp - 8), &pushed, 8, &written) || written != 8)
        return EXCEPTION_CONTINUE_SEARCH;
    c->Rsp -= 8;
    c->Rip = exeBase + kHostPregameUpdateResumeRva;
    InterlockedIncrement64(&g_updateCount);
    return EXCEPTION_CONTINUE_EXECUTION;
}

bool sampleCampaignWonOnMainThread(uint32_t lifecycle, uint32_t worldState, uint64_t hostObject) noexcept {
    std::array<unsigned char, 16> match{};
    if (!hostObject || !ReadMem(hostObject + 0x1578, match.data(), match.size()) ||
        match == decltype(match){}) return false;
    if (g_latchedCampaignWon.observe(hostObject, match)) return true;
    if (lifecycle != 14 || worldState != 4) return false;
    uint32_t tlsIndex{};
    if (!ReadValue(g_base + kGameGlobalsTlsIndexRva, tlsIndex) || tlsIndex >= 1088) return false;
    const DWORD lastError = GetLastError();
    const auto tlsGame = reinterpret_cast<uint64_t>(TlsGetValue(tlsIndex));
    SetLastError(lastError);
    if (!tlsGame) return false;
    uint32_t mode{};
    uint8_t won{};
    if (ReadValue(tlsGame + kGameGlobalsModeOffset, mode) && mode == 1 &&
        ReadValue(tlsGame + kGameGlobalsWonOffset, won) && won == 1) {
        g_latchedCampaignWon.latch();
        log("report campaign won latched gsg=%p", reinterpret_cast<void*>(hostObject));
        return true;
    }
    return false;
}

uint64_t __fastcall mainLoopHook(uint64_t a1, uint64_t a2, uint64_t a3, uint64_t a4) {
    const uint64_t ret = g_origMainLoop(a1, a2, a3, a4);
    sampleSelectionSlotsOnMainThread(exeBase);
    const uint8_t paused = g_simPausedFn ? g_simPausedFn() : 0;
    InterlockedExchange(&g_simPaused, paused ? 1L : 0L);
    auto tick = readTickState();
    if (tick.valid && paused && tick.lifecycle == 14 && tick.worldState == 4) {
        InterlockedIncrement64(&g_updateCount);
    }
    tick.campaignWon = tick.valid && sampleCampaignWonOnMainThread(tick.lifecycle, tick.worldState, tick.hostObject);
    AcquireSRWLockExclusive(&g_tickSnapshotLock);
    g_tickSnapshot = tick;
    ReleaseSRWLockExclusive(&g_tickSnapshotLock);
    return ret;
}

bool installMainLoopHook(const unsigned char* mainLoopEntry, size_t entryBytes) noexcept {
    auto* trampoline = static_cast<unsigned char*>(
        VirtualAlloc(nullptr, 32, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE));
    if (!trampoline) return false;
    memcpy(trampoline, mainLoopEntry, entryBytes);
    trampoline[entryBytes] = 0xFF;
    trampoline[entryBytes + 1] = 0x25;
    memset(trampoline + entryBytes + 2, 0, 4);
    const uint64_t resume = exeBase + kMainLoopResumeRva;
    memcpy(trampoline + entryBytes + 6, &resume, sizeof(resume));
    FlushInstructionCache(GetCurrentProcess(), trampoline, entryBytes + 14);
    g_simPausedFn = reinterpret_cast<SimPausedFn>(exeBase + kSimPausedRva);
    g_origMainLoop = reinterpret_cast<MainLoopFn>(trampoline);
    MemoryBarrier();

    auto* target = reinterpret_cast<unsigned char*>(exeBase + kMainLoopRva);
    DWORD oldProtect{};
    if (!VirtualProtect(target, entryBytes, PAGE_EXECUTE_READWRITE, &oldProtect)) {
        g_origMainLoop = nullptr;
        g_simPausedFn = nullptr;
        VirtualFree(trampoline, 0, MEM_RELEASE);
        return false;
    }
    unsigned char detour[15]{0xFF, 0x25, 0, 0, 0, 0};
    const uint64_t dest = reinterpret_cast<uint64_t>(&mainLoopHook);
    memcpy(detour + 6, &dest, sizeof(dest));
    detour[14] = 0xCC;
    memcpy(target, detour, sizeof(detour));
    FlushInstructionCache(GetCurrentProcess(), target, entryBytes);
    DWORD ignored{};
    VirtualProtect(target, entryBytes, oldProtect, &ignored);
    return true;
}

void uninstallMainLoopHook(const unsigned char* mainLoopEntry, size_t entryBytes) noexcept {
    auto* target = reinterpret_cast<unsigned char*>(exeBase + kMainLoopRva);
    DWORD oldProtect{};
    if (VirtualProtect(target, entryBytes, PAGE_EXECUTE_READWRITE, &oldProtect)) {
        memcpy(target, mainLoopEntry, entryBytes);
        FlushInstructionCache(GetCurrentProcess(), target, entryBytes);
        DWORD ignored{};
        VirtualProtect(target, entryBytes, oldProtect, &ignored);
    }
}

DWORD WINAPI reportWorker(void*) {
    FILETIME created{}, ignored{};
    GetProcessTimes(GetCurrentProcess(), &created, &ignored, &ignored, &ignored);
    const uint64_t creation = (uint64_t(created.dwHighDateTime) << 32) | created.dwLowDateTime;
    wchar_t path[160];
    swprintf_s(path, LR"(\\.\pipe\asarnexus-ds-%lu-%llu)", GetCurrentProcessId(), creation);
    HANDLE pipe = INVALID_HANDLE_VALUE;
    ControlFrameReader controlReader{};
    uint64_t lastSent{}, previousGsg = ~uint64_t{}, sequence{};
    uint32_t previousLifecycle = ~uint32_t{}, previousWorldState = ~uint32_t{}, previousProtocolFlags = ~uint32_t{};
    bool previousCampaignWon = false;
    DWORD previousConnectError = ERROR_SUCCESS;
    for (;;) {
        if (pipe == INVALID_HANDLE_VALUE) {
            pipe = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
            if (pipe == INVALID_HANDLE_VALUE) {
                const auto error = GetLastError();
                if (error != previousConnectError)
                    log("report connect failed error=%lu pipe=%ls", error, path);
                previousConnectError = error;
                Sleep(20);
                continue;
            }
            previousConnectError = ERROR_SUCCESS;
            controlReader.reset();
            previousWorldState = ~uint32_t{};
            previousProtocolFlags = ~uint32_t{};
            previousCampaignWon = false;
            log("report connected pipe=%ls frameBytes=%zu", path, sizeof(ReportFrame));
        }
        const auto controlStatus = controlReader.poll(pipe, GetTickCount64());
        if (controlStatus == ControlReadStatus::Failed) {
            protocolDisconnect();
            controlReader.reset();
            CloseHandle(pipe);
            pipe = INVALID_HANDLE_VALUE;
            previousProtocolFlags = ~uint32_t{};
            previousCampaignWon = false;
            continue;
        }
        AcquireSRWLockShared(&g_tickSnapshotLock);
        auto tick = g_tickSnapshot;
        ReleaseSRWLockShared(&g_tickSnapshotLock);
        if (!tick.valid) { Sleep(20); continue; }
        const uint32_t currentProtocolFlags = protocolFlags();
        const bool changed = tick.hostObject != previousGsg || tick.lifecycle != previousLifecycle ||
                             tick.worldState != previousWorldState ||
                             controlStatus == ControlReadStatus::Updated ||
                             currentProtocolFlags != previousProtocolFlags ||
                             tick.campaignWon != previousCampaignWon;
        const bool periodic = GetTickCount64() - lastSent >= 1000;
        if (changed || periodic) {
            ReportFrame frame;
            if (!GetState(frame, tick)) { Sleep(20); continue; }
            observeReportSelectionState(
                frame.lifecycle,
                static_cast<uint32_t>(frame.pregame),
                frame.hostState,
                frame.members,
                frame.validMask);
            frame.sequence = ++sequence;
            frame.flags = (periodic ? 1u : 0u) | (changed ? 2u : 0u) | currentProtocolFlags |
                          (InterlockedCompareExchange(&g_simPaused, 0, 0) != 0 ? 0x400u : 0u) |
                          (tick.campaignWon ? kDsReportFlagCampaignWon : 0u);
            OVERLAPPED ov{};
            ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            DWORD wrote{};
            bool ok = false;
            if (ov.hEvent) {
                ok = WriteFile(pipe, &frame, sizeof(frame), &wrote, &ov) != FALSE;
                if (!ok && GetLastError() == ERROR_IO_PENDING) {
                    if (WaitForSingleObject(ov.hEvent, 500) == WAIT_OBJECT_0)
                        ok = GetOverlappedResult(pipe, &ov, &wrote, FALSE) != FALSE;
                    else { CancelIoEx(pipe, &ov); GetOverlappedResult(pipe, &ov, &wrote, TRUE); }
                }
                CloseHandle(ov.hEvent);
            }
            if (!ok || wrote != sizeof(frame)) {
                protocolDisconnect();
                controlReader.reset();
                CloseHandle(pipe);
                pipe = INVALID_HANDLE_VALUE;
                previousProtocolFlags = ~uint32_t{};
                previousCampaignWon = false;
                continue;
            }
            previousGsg = frame.hostObject;
            previousLifecycle = frame.lifecycle;
            previousWorldState = frame.worldState;
            previousProtocolFlags = currentProtocolFlags;
            previousCampaignWon = tick.campaignWon;
            if (periodic) lastSent = GetTickCount64();
        }
        Sleep(20);
    }
}
} // namespace

void setExpectedScenario(const char* scenario) noexcept {
    AcquireSRWLockExclusive(&g_expectedMapLock);
    strcpy_s(g_expectedMap, scenario);
    NormalizeMap(g_expectedMap);
    ReleaseSRWLockExclusive(&g_expectedMapLock);
}

bool installReport() noexcept {
    const unsigned char entry[] = {0x41, 0x56};
    const unsigned char mainLoopEntry[] = {
        0x48, 0x8B, 0xC4, 0x55, 0x41, 0x56, 0x41, 0x57,
        0x48, 0x8D, 0xA8, 0x08, 0xFF, 0xFF, 0xFF};
    const unsigned char simPausedEntry[] = {0x48, 0x83, 0xEC, 0x38};
    const unsigned char gameWonGetEntry[] = {
        0x48, 0x83, 0xEC, 0x28, 0x8B, 0x0D, 0xD6, 0x63,
        0x34, 0x05, 0xFF, 0x15, 0x38, 0xDB, 0x41, 0x02,
        0x0F, 0xB6, 0x80, 0x58, 0x67, 0x05, 0x00};
    if (!stampMatches(exeBase, asar::profiles::kLocalDsExe) ||
        !bytesMatch(kHostPregameUpdateRva, entry, sizeof(entry)) ||
        !bytesMatch(kMainLoopRva, mainLoopEntry, sizeof(mainLoopEntry)) ||
        !bytesMatch(kSimPausedRva, simPausedEntry, sizeof(simPausedEntry)) ||
        !bytesMatch(kGameWonGetRva, gameWonGetEntry, sizeof(gameWonGetEntry))) {
        log("report refused: stamp or update entry mismatch"); return false;
    }
    g_base = reinterpret_cast<uint8_t*>(exeBase);
    LARGE_INTEGER frequency{}; QueryPerformanceFrequency(&frequency); g_qpcFrequency = frequency.QuadPart;
    char scenario[sizeof(g_expectedMap)]{};
    const auto scenarioLength = GetEnvironmentVariableA("ASARNEXUS_DS_SCENARIO", scenario, sizeof(scenario));
    if (scenarioLength && scenarioLength < sizeof(scenario)) setExpectedScenario(scenario);
    void* veh = AddVectoredExceptionHandler(1, reportBreakpoint);
    if (!veh) return false;
    if (!writeCodeByte(exeBase + kHostPregameUpdateRva, 0xcc)) { RemoveVectoredExceptionHandler(veh); return false; }
    if (!installMainLoopHook(mainLoopEntry, sizeof(mainLoopEntry))) {
        writeCodeByte(exeBase + kHostPregameUpdateRva, 0x41); RemoveVectoredExceptionHandler(veh); return false;
    }
    HANDLE thread = CreateThread(nullptr, 0, reportWorker, nullptr, 0, nullptr);
    if (!thread) {
        uninstallMainLoopHook(mainLoopEntry, sizeof(mainLoopEntry));
        writeCodeByte(exeBase + kHostPregameUpdateRva, 0x41);
        RemoveVectoredExceptionHandler(veh);
        return false;
    }
    CloseHandle(thread);
    return true;
}
} // namespace dsprobe

// Validation observer verifies ownership before sharing the single-byte hook.
extern "C" __declspec(dllexport) unsigned long long DsProbeReportCounter() {
    return static_cast<unsigned long long>(InterlockedCompareExchange64(&dsprobe::g_updateCount, 0, 0));
}

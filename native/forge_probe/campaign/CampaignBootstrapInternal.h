#pragma once
#include "ProbeProtocol.h"
#include "CampaignMenuObservation.h"
#include "ForgeImageProfile.h"
#include <windows.h>
#include <cstdint>
#include <cstring>
#include <map>
#include <string>
#include <vector>

namespace asar::campaign {

inline constexpr char ForgePackageFullName[] = "Microsoft.Halo5Forge_1.194.6192.2_x64__8wekyb3d8bbwe";

struct BootstrapFailure { DWORD code; };
inline void Require(bool ok, DWORD code = ERROR_INVALID_DATA) {
    if (!ok) throw BootstrapFailure{code};
}

struct BootstrapProof { uint32_t id{}; uint64_t asset{}, checksum{}; };
struct BootstrapRoot { BootstrapProof proof; uint32_t handle{}; uintptr_t row{}, root{}; };
struct BootstrapPool { uintptr_t storage{}; uint32_t count{}; };

unsigned char* BootstrapImage() noexcept;
uintptr_t BootstrapRva(uint32_t at) noexcept;
std::vector<unsigned char> BootstrapMemory(uintptr_t at, size_t size);

template<class T>
T BootstrapValue(uintptr_t at) {
    T v{};
    SIZE_T n{};
    Require(at >= 65536 && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(at), &v, sizeof(v), &n) && n == sizeof(v), ERROR_NOACCESS);
    return v;
}

inline bool BootstrapScreenReady(uintptr_t screen) {
    return screen && BootstrapValue<uint32_t>(screen + 272) == 2 &&
        BootstrapValue<uintptr_t>(screen + 480) != 0;
}

template<class T>
void BootstrapPut(std::vector<unsigned char>& data, size_t at, T value) {
    Require(at <= data.size() && sizeof(value) <= data.size() - at);
    memcpy(data.data() + at, &value, sizeof(value));
}

struct BootstrapReader {
    const std::vector<unsigned char>& data;
    size_t at{};
    template<class T> T get() {
        Require(at <= data.size() && sizeof(T) <= data.size() - at);
        T n{}; memcpy(&n, data.data() + at, sizeof(n)); at += sizeof(n); return n;
    }
    uint32_t count(uint32_t min, uint32_t max) {
        const auto n = get<uint32_t>(); Require(n >= min && n <= max); return n;
    }
    std::vector<unsigned char> blob(uint32_t max) {
        const auto n = count(0, max); Require(n <= data.size() - at);
        std::vector<unsigned char> v(data.begin() + at, data.begin() + at + n); at += n; return v;
    }
    std::string text(uint32_t max) {
        const auto v = blob(max); Require(!v.empty() && memchr(v.data(), 0, v.size()) == nullptr);
        return {v.begin(), v.end()};
    }
    BootstrapProof proof() {
        BootstrapProof p{get<uint32_t>(), get<uint64_t>(), get<uint64_t>()};
        Require(p.id != UINT32_MAX && p.asset);
        return p;
    }
    void header(uint32_t magic) { Require(get<uint32_t>() == magic && get<uint32_t>() == 1 && asar::MatchesForgePackageUtf8(text(256))); }
    void end() const { Require(at == data.size()); }
};

uint32_t BootstrapMenuHash(const char* text) noexcept;
std::vector<asar::CampaignMenuView> BootstrapInspectMenus(uint32_t graph, const char* event);
asar::CampaignMenuView BootstrapInspect(uint32_t graph = BootstrapMenuHash("main_menu"), const char* event = "goto_title_screen");
void BootstrapDispatch(const asar::CampaignMenuView& current, const char* event);
const asar::CampaignMenuView& BootstrapOwner() noexcept;
void SetBootstrapOwner(const asar::CampaignMenuView& menu) noexcept;

BootstrapPool BootstrapQueryPool();
std::map<uint32_t, BootstrapRoot> BootstrapRoots();
BootstrapRoot BootstrapResolve(const std::map<uint32_t, BootstrapRoot>& table, const BootstrapProof& proof);
uintptr_t BootstrapAllocate(const std::vector<unsigned char>& data);
std::vector<unsigned char> BootstrapReadFrameFile(ProbeFrame& frame);

uint32_t BootstrapRegistryPhase() noexcept;
DWORD BootstrapRegistryThread() noexcept;
uint32_t BootstrapReportPhase() noexcept;
bool BootstrapHasRetainedAssets() noexcept;
uint32_t BootstrapObservationRetries() noexcept;

} // namespace asar::campaign

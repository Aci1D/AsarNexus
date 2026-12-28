#include "CampaignRegistryImporter.h"
#include "CampaignBootstrap.h"
#include "CampaignBootstrapInternal.h"
#include <array>
#include <atomic>
#include <cstring>
#include <set>

namespace asar::campaign {
namespace {

std::atomic<uint32_t> gRegistryPhase{}, gRegistryFault{};
std::atomic<DWORD> gRegistryThread{};
std::vector<std::string> gMetadataPaths;
std::array<uintptr_t, 3> gRegistryBefore{}, gRegistryNew{};
std::array<uint32_t, 3> gRegistryCounts{};
uintptr_t gAvailabilityBefore{}, gAvailabilityNew{};
uint32_t gAvailableMaps{};

void switchRegistry(const std::array<uintptr_t, 3>& arrays, unsigned char ready) {
    reinterpret_cast<void(__fastcall*)(void*)>(BootstrapRva(0x683a00))(reinterpret_cast<void*>(BootstrapRva(0x5eb0bc0)));
    for (uint32_t i = 0; i < arrays.size(); ++i)
        InterlockedExchangePointer(reinterpret_cast<void**>(BootstrapRva(0x5eb0c88 + 8 * i)), reinterpret_cast<void*>(arrays[i]));
    *reinterpret_cast<unsigned char*>(BootstrapRva(0x5eb257e)) = ready;
    reinterpret_cast<void(__fastcall*)(void*)>(BootstrapRva(0x683a20))(reinterpret_cast<void*>(BootstrapRva(0x5eb0bc0)));
}

void publishAvailability(const std::set<uint32_t>& maps) {
    Require(maps.size() == 19);
    gAvailabilityBefore = BootstrapValue<uintptr_t>(BootstrapRva(0x5eb0c80));
    Require(gAvailabilityBefore && BootstrapValue<uint64_t>(gAvailabilityBefore + 0x20) == 0x2c8 && BootstrapValue<uint32_t>(gAvailabilityBefore + 0x50) == 1);
    const auto row = BootstrapValue<uintptr_t>(gAvailabilityBefore + 0x58);
    const auto source = BootstrapMemory(row, 0x2c8);
    for (uint32_t i = 0; i < 64; ++i) Require(BootstrapValue<uint32_t>(row + 0x188 + i * 4) == UINT32_MAX && BootstrapValue<uint8_t>(row + 0x288 + i) == 0);
    using Allocate = uintptr_t(__fastcall*)(const char*, unsigned, unsigned, uint64_t, unsigned, void*, unsigned char);
    gAvailabilityNew = reinterpret_cast<Allocate>(BootstrapRva(0x655440))("Asar campaign availability", 16, 1, 0x2c8, 0, BootstrapValue<void*>(gAvailabilityBefore + 0x40), 2);
    Require(gAvailabilityNew, ERROR_NOT_ENOUGH_MEMORY);
    reinterpret_cast<void(__fastcall*)(uintptr_t)>(BootstrapRva(0x655430))(gAvailabilityNew);
    const auto index = reinterpret_cast<uint32_t(__fastcall*)(uintptr_t)>(BootstrapRva(0x655880))(gAvailabilityNew);
    Require(index != UINT32_MAX && (index & 0xffff) == 0 && BootstrapValue<uint32_t>(gAvailabilityNew + 0x50) == 1);
    const auto target = BootstrapValue<uintptr_t>(gAvailabilityNew + 0x58);
    memcpy(reinterpret_cast<void*>(target + 2), source.data() + 2, source.size() - 2);
    uint32_t n{};
    for (const auto id : maps) { *reinterpret_cast<uint32_t*>(target + 0x188 + n * 4) = id; *reinterpret_cast<uint8_t*>(target + 0x288 + n) = 1; ++n; }
    reinterpret_cast<void(__fastcall*)(void*)>(BootstrapRva(0x683a00))(reinterpret_cast<void*>(BootstrapRva(0x5eb0bc0)));
    const auto previous = InterlockedCompareExchangePointer(reinterpret_cast<void**>(BootstrapRva(0x5eb0c80)), reinterpret_cast<void*>(gAvailabilityNew), reinterpret_cast<void*>(gAvailabilityBefore));
    reinterpret_cast<void(__fastcall*)(void*)>(BootstrapRva(0x683a20))(reinterpret_cast<void*>(BootstrapRva(0x5eb0bc0)));
    Require(previous == reinterpret_cast<void*>(gAvailabilityBefore), ERROR_RETRY);
    gAvailableMaps = n;
}

void importRegistry() {
    const auto menu = BootstrapInspect();
    Require(menu.name == BootstrapMenuHash("main_menu") && menu.screen && menu.receiver == BootstrapOwner().receiver, ERROR_NOT_READY);
    Require(BootstrapValue<unsigned char>(BootstrapRva(0x5eb257e)) == 1);
    constexpr uint32_t strides[]{0x234, 0x13c0, 0x1514}, capacities[]{15, 64, 19};
    const char* labels[]{"Asar campaign missions", "Asar campaign maps", "Asar campaign insertion points"};
    for (uint32_t i = 0; i < 3; ++i) {
        gRegistryBefore[i] = BootstrapValue<uintptr_t>(BootstrapRva(0x5eb0c88 + 8 * i));
        Require(gRegistryBefore[i] && BootstrapValue<uint64_t>(gRegistryBefore[i] + 0x20) == strides[i] &&
                BootstrapValue<uint32_t>(gRegistryBefore[i] + 0x50) == (i == 0 ? 15u : 0u), ERROR_ALREADY_INITIALIZED);
    }
    for (uint32_t i = 0; i < 3; ++i) {
        const auto allocator = BootstrapValue<void*>(gRegistryBefore[i] + 0x40);
        using Allocate = uintptr_t(__fastcall*)(const char*, unsigned, unsigned, uint64_t, unsigned, void*, unsigned char);
        gRegistryNew[i] = reinterpret_cast<Allocate>(BootstrapRva(0x655440))(labels[i], 16, capacities[i], strides[i], 0, allocator, 2);
        Require(gRegistryNew[i] != 0, ERROR_NOT_ENOUGH_MEMORY);
        reinterpret_cast<void(__fastcall*)(uintptr_t)>(BootstrapRva(0x655430))(gRegistryNew[i]);
    }
    switchRegistry(gRegistryNew, 1);
    try {
        std::set<uint32_t> maps;
        for (const auto& path : gMetadataPaths) {
            alignas(16) std::array<unsigned char, 0x120> reference{}; std::array<unsigned char, 16> info{};
            reinterpret_cast<void*(__fastcall*)(void*, const char*, bool)>(BootstrapRva(0x668120))(reference.data(), path.c_str(), true);
            reinterpret_cast<void*(__fastcall*)(void*)>(BootstrapRva(0x94d8d0))(info.data());
            const auto parsed = reinterpret_cast<bool(__fastcall*)(void*, void*)>(BootstrapRva(0x94e4c0))(info.data(), reference.data());
            uintptr_t row{};
            if (parsed) {
                uint32_t flags{};
                if (*reinterpret_cast<uint32_t*(__fastcall*)(void*, uint32_t*)>(BootstrapRva(0x94e1e0))(info.data(), &flags) & 0x20)
                    row = reinterpret_cast<uintptr_t(__fastcall*)(void*, bool, bool)>(BootstrapRva(0xad6200))(info.data(), false, false);
            }
            reinterpret_cast<void(__fastcall*)(void*)>(BootstrapRva(0x94ddb0))(info.data());
            Require(row && maps.insert(BootstrapValue<uint32_t>(row + 4)).second, ERROR_INVALID_DATA);
        }
        *reinterpret_cast<unsigned char*>(BootstrapRva(0x5eb257e)) = 0;
        reinterpret_cast<void(__fastcall*)()>(BootstrapRva(0xad56b0))();
        for (uint32_t i = 0; i < 3; ++i) gRegistryCounts[i] = BootstrapValue<uint32_t>(gRegistryNew[i] + 0x50);
        Require(gRegistryCounts[0] == 15 && gRegistryCounts[1] == 19 && gRegistryCounts[2] == 19);
        const auto storage = BootstrapValue<uintptr_t>(gRegistryNew[0] + 0x58); uint32_t routes{};
        for (uint32_t i = 0; i < 15; ++i) {
            const auto row = storage + i * 0x234;
            Require(BootstrapValue<uint32_t>(row + 4) == i && BootstrapValue<unsigned char>(row + 0x14) != 0);
            for (uint32_t j = 0; j < 3; ++j) {
                const auto id = BootstrapValue<uint32_t>(row + 8 + j * 4);
                if (id == 0xfffffffd) continue;
                Require(maps.erase(id) == 1); ++routes;
            }
        }
        Require(maps.empty() && routes == 19);
        const auto mapStorage = BootstrapValue<uintptr_t>(gRegistryNew[1] + 0x58);
        const auto routeError = CampaignBindRegistryRows(mapStorage, gRegistryCounts[1]);
        Require(routeError == 0, routeError);
        std::set<uint32_t> available;
        for (uint32_t i = 0; i < gRegistryCounts[1]; ++i) Require(available.insert(BootstrapValue<uint32_t>(mapStorage + i * strides[1] + 4)).second);
        publishAvailability(available);
    } catch (...) { switchRegistry(gRegistryBefore, 1); throw; }
}

} // namespace

DWORD BeginCampaignRegistryImport(const std::vector<std::string>& paths) noexcept {
    try {
        Require(gRegistryPhase.load() == 0 && paths.size() == 19, ERROR_ALREADY_INITIALIZED);
        const auto menu = BootstrapInspect();
        Require(menu.name == BootstrapMenuHash("main_menu") && menu.screen, ERROR_NOT_READY);
        SetBootstrapOwner(menu);
        for (const auto& path : paths)
            Require(path.starts_with("__cms__\\rtx\\levels\\") && path.ends_with(".mapinfo") && path.size() < 256 && path.find("..") == std::string::npos);
        gMetadataPaths = paths;
        gRegistryPhase.store(1);
        return 0;
    } catch (const BootstrapFailure& f) { return f.code; } catch (...) { return ERROR_UNHANDLED_EXCEPTION; }
}

void ServiceRegistryImportTick() noexcept {
    uint32_t expected = 1;
    if (!gRegistryPhase.compare_exchange_strong(expected, 2)) return;
    gRegistryThread = GetCurrentThreadId();
    try { importRegistry(); gRegistryPhase.store(3); }
    catch (const BootstrapFailure& f) { gRegistryFault.store(f.code); gRegistryPhase.store(4); }
    catch (...) { gRegistryFault.store(ERROR_UNHANDLED_EXCEPTION); gRegistryPhase.store(4); }
}

uint32_t GetRegistryImportPhase() noexcept { return gRegistryPhase.load(); }
uint32_t GetRegistryImportFault() noexcept { return gRegistryFault.load(); }
DWORD GetRegistryImportThread() noexcept { return gRegistryThread.load(); }

void AppendRegistryImportEvidence(std::ostringstream& out) {
    out << ",\"registryPhase\":" << gRegistryPhase.load() << ",\"registryFault\":" << gRegistryFault.load()
        << ",\"registryThread\":" << gRegistryThread.load();
    if (gRegistryPhase.load() == 3)
        out << ",\"missions\":" << gRegistryCounts[0] << ",\"maps\":" << gRegistryCounts[1]
            << ",\"insertions\":" << gRegistryCounts[2] << ",\"availableMaps\":" << gAvailableMaps;
}

} // namespace asar::campaign

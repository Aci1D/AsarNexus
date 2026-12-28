#pragma once
#include <windows.h>
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <vector>

namespace asar {
struct BankDependencyKey {
    uint64_t asset, checksum;
    bool operator==(const BankDependencyKey&) const = default;
};
struct BankDependencyPool { uintptr_t storage; uint32_t count; };
using BankDependencyRead = bool(*)(uintptr_t, void*, size_t);

struct PrePromotedShaderBank {
    uint32_t handle{};
    BankDependencyKey key{};
    uintptr_t root{};
};

inline bool TryInspectPrePromotedShaderBank(uintptr_t image, BankDependencyPool pool,
    BankDependencyRead read, uintptr_t rowAddress, PrePromotedShaderBank& out) {
    uint32_t handle{};
    uintptr_t alternate{};
    int16_t baseFlags{};
    if (!read(rowAddress, &handle, sizeof(handle)) || handle == UINT32_MAX || (handle >> 15) >= pool.count ||
        rowAddress != pool.storage + (handle >> 15) * 88ull ||
        !read(rowAddress + 80, &baseFlags, sizeof(baseFlags)) || baseFlags >= 0 ||
        !read(rowAddress + 8, &alternate, sizeof(alternate)) || !alternate) return false;

    uint32_t altHandle{};
    BankDependencyKey key{};
    uintptr_t altRoot{};
    int16_t altFlags{};
    if (!read(alternate, &altHandle, sizeof(altHandle)) || altHandle != handle ||
        !read(alternate + 16, &key, sizeof(key)) || !key.asset || key.asset == UINT64_MAX || !key.checksum ||
        !read(alternate + 40, &altRoot, sizeof(altRoot)) ||
        !read(alternate + 80, &altFlags, sizeof(altFlags)) || altFlags < 0) return false;

    auto checkRoot = altRoot;
    if (!checkRoot && !read(rowAddress + 40, &checkRoot, sizeof(checkRoot))) return false;
    uintptr_t vtable{};
    uint32_t rootHandle{};
    if (!checkRoot || !read(checkRoot, &vtable, sizeof(vtable)) || vtable != image + 0x3624758 ||
        !read(checkRoot + 12, &rootHandle, sizeof(rootHandle)) || rootHandle != handle) return false;

    out = {handle, key, altRoot};
    return true;
}

// Caller holds the native material-list lock at 61b0340.
inline bool IsCurrentPrePromotedShaderBank(uintptr_t image, BankDependencyPool pool,
    BankDependencyRead read, const PrePromotedShaderBank& bank) {
    const auto index = bank.handle >> 15;
    if (index >= pool.count) return false;
    const auto row = pool.storage + index * 88ull;
    uint32_t handle{};
    uintptr_t alternate{}, root{};
    BankDependencyKey key{};
    uint16_t flags{};
    if (!read(row, &handle, sizeof(handle)) || handle != bank.handle ||
        !read(row + 8, &alternate, sizeof(alternate)) || alternate ||
        !read(row + 80, &flags, sizeof(flags)) || (flags & 0xc010u) ||
        !read(row + 16, &key, sizeof(key)) || key != bank.key ||
        !read(row + 40, &root, sizeof(root)) || (bank.root && root != bank.root)) return false;
    if (!root) return true;
    uintptr_t type{};
    uint32_t rootHandle{};
    return read(root, &type, sizeof(type)) && type == image + 0x3624758 &&
        read(root + 12, &rootHandle, sizeof(rootHandle)) && rootHandle == bank.handle;
}

// Caller holds the native material-list lock at 61b0340.
inline DWORD ReadMaterialList(uintptr_t image, BankDependencyPool pool, BankDependencyRead read,
    std::vector<uintptr_t>& shaders) {
    uintptr_t begin{}, end{};
    if (!read(image + 0x61b0318, &begin, sizeof(begin)) || !read(image + 0x61b0320, &end, sizeof(end))) return ERROR_NOACCESS;
    if (end < begin || (end - begin) % sizeof(uintptr_t) || (end - begin) / sizeof(uintptr_t) > pool.count) return ERROR_INVALID_DATA;
    shaders.resize((end - begin) / sizeof(uintptr_t));
    if (!shaders.empty() && (!begin || !read(begin, shaders.data(), shaders.size() * sizeof(uintptr_t)))) return ERROR_NOACCESS;
    return ERROR_SUCCESS;
}

// Caller holds 61b0340 and supplies the live-validated banks.
inline DWORD CollectPersistentMaterialsForPromotedBanks(uintptr_t image, BankDependencyPool pool,
    const unsigned char* poolRowsSnapshot, size_t poolRowsBytes, BankDependencyRead read,
    const PrePromotedShaderBank* promoted, size_t promotedCount, std::vector<uintptr_t>& toEnqueue) {
    toEnqueue.clear();
    if (!promotedCount) return ERROR_SUCCESS;
    if (!poolRowsSnapshot || poolRowsBytes < pool.count * 88ull) return ERROR_INVALID_DATA;

    std::vector<uintptr_t> existingShaders;
    const auto error = ReadMaterialList(image, pool, read, existingShaders);
    if (error) return error;
    for (uint32_t i = 0; i < pool.count; ++i) {
        const auto* row = poolRowsSnapshot + i * 88ull;
        uint32_t handle{};
        uintptr_t matsRoot{};
        uint16_t flags{};
        memcpy(&handle, row, sizeof(handle));
        memcpy(&matsRoot, row + 40, sizeof(matsRoot));
        memcpy(&flags, row + 80, sizeof(flags));
        if (handle == UINT32_MAX || (handle >> 15) != i || (flags & 0xc010u) || !matsRoot) continue;

        uintptr_t type{};
        uint32_t bankHandle{};
        if (!read(matsRoot, &type, sizeof(type)) || type != image + 0x3623a20 ||
            !read(matsRoot + 104, &bankHandle, sizeof(bankHandle))) continue;
        const auto* end = promoted + promotedCount;
        if (std::none_of(promoted, end, [bankHandle](const auto& bank) { return bank.handle == bankHandle; })) continue;
        const auto liveRow = pool.storage + i * 88ull;
        uint32_t liveHandle{}, liveBank{};
        uintptr_t liveRoot{};
        if (!read(liveRow, &liveHandle, sizeof(liveHandle)) || liveHandle != handle ||
            !read(liveRow + 40, &liveRoot, sizeof(liveRoot)) || liveRoot != matsRoot ||
            !read(liveRow + 80, &flags, sizeof(flags)) || (flags & 0xc010u) ||
            !read(liveRoot, &type, sizeof(type)) || type != image + 0x3623a20 ||
            !read(liveRoot + 104, &liveBank, sizeof(liveBank)) || liveBank != bankHandle) continue;
        if (std::find(existingShaders.begin(), existingShaders.end(), matsRoot) == existingShaders.end() &&
            std::find(toEnqueue.begin(), toEnqueue.end(), matsRoot) == toEnqueue.end()) toEnqueue.push_back(matsRoot);
    }
    return ERROR_SUCCESS;
}

// 15c8270 and 15c7c10 walk the same mats pointer vector: begin at 61b0318,
// end at 61b0320 (RIP-relative loads at 15c82ae / 15c82b5).
// A mats object's handle at +104 is the bank passed to 29ee670. Use that
// actual reference even before either bank root has been allocated. Do not
// guess a bank's type from its name, asset range, or a missing root.
// Caller holds the native material-list lock at 61b0340 during this read.
inline DWORD CollectReferencedBankDependencies(uintptr_t image, BankDependencyPool pool,
    BankDependencyRead read, std::vector<BankDependencyKey>& keys, uint32_t& rootless) {
    std::vector<uintptr_t> shaders;
    const auto error = ReadMaterialList(image, pool, read, shaders);
    if (error) return error;
    for (const auto shader : shaders) {
        uintptr_t type{}; uint32_t bankHandle{};
        if (!shader || !read(shader, &type, sizeof(type)) || !read(shader + 104, &bankHandle, sizeof(bankHandle))) return ERROR_NOACCESS;
        if (type != image + 0x3623a20 || bankHandle == UINT32_MAX || (bankHandle >> 15) >= pool.count) return ERROR_INVALID_DATA;
        const auto row = pool.storage + (bankHandle >> 15) * 88ull;
        uint32_t actualHandle{}; uintptr_t alternate{}, currentRoot{}, replacementRoot{};
        if (!read(row, &actualHandle, sizeof(actualHandle)) || !read(row + 8, &alternate, sizeof(alternate))) return ERROR_NOACCESS;
        if (actualHandle != bankHandle) return ERROR_INVALID_DATA;
        if (!alternate) continue; // The native pre-load already covers the current bank.
        BankDependencyKey key{}; uint32_t alternateHandle{};
        if (!read(alternate, &alternateHandle, sizeof(alternateHandle)) || !read(alternate + 16, &key, sizeof(key)) ||
            !read(row + 40, &currentRoot, sizeof(currentRoot)) || !read(alternate + 40, &replacementRoot, sizeof(replacementRoot))) return ERROR_NOACCESS;
        if (alternateHandle != bankHandle || !key.asset || key.asset == UINT64_MAX || !key.checksum) return ERROR_INVALID_DATA;
        for (const auto root : {currentRoot, replacementRoot}) {
            if (!root) continue;
            uint32_t rootHandle{};
            if (!read(root, &type, sizeof(type)) || !read(root + 12, &rootHandle, sizeof(rootHandle))) return ERROR_NOACCESS;
            if (type != image + 0x3624758 || rootHandle != bankHandle) return ERROR_INVALID_DATA;
        }
        uintptr_t stableAlternate{}; uint32_t stableBank{};
        if (!read(row + 8, &stableAlternate, sizeof(stableAlternate)) || !read(shader + 104, &stableBank, sizeof(stableBank))) return ERROR_NOACCESS;
        if (stableAlternate != alternate || stableBank != bankHandle) return ERROR_INVALID_DATA;
        if (std::find(keys.begin(), keys.end(), key) != keys.end()) continue;
        if (keys.size() >= 256) return ERROR_NOT_ENOUGH_QUOTA;
        keys.push_back(key);
        if (!currentRoot && !replacementRoot) ++rootless;
    }
    return ERROR_SUCCESS;
}
}

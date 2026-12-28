#include "DsVfsInternal.h"
#include "DsVfsRouting.h"
#include "DsProbe.h"

#include <cstring>
#include <cwctype>
#include <iterator>
#include <memory>
#include <tlhelp32.h>
#include <unordered_set>
#include <vector>

namespace dsprobe::vfs {
using namespace routing;
namespace {

constexpr size_t kMaxSafePathChars = 32760;

std::wstring utf8ToWide(std::string_view utf8) {
    if (utf8.empty()) return {};
    const int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring wide(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), wide.data(), needed);
    return wide;
}

std::string_view trimAscii(std::string_view sv) {
    while (!sv.empty() && (sv.front() == ' ' || sv.front() == '\t' || sv.front() == '\r')) sv.remove_prefix(1);
    while (!sv.empty() && (sv.back() == ' ' || sv.back() == '\t' || sv.back() == '\r')) sv.remove_suffix(1);
    return sv;
}

// Runtime IAT state
VfsConfig g_activeConfig{};
SRWLOCK g_vfsInstallLock = SRWLOCK_INIT;
bool g_vfsInstalled = false;
volatile LONG64 g_redirectCounts[5]{};

bool defaultExists(const std::wstring& path) {
    if (GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES) return true;
    const auto error = GetLastError();
    if (error != ERROR_FILE_NOT_FOUND && error != ERROR_PATH_NOT_FOUND &&
        !g_activeConfig.x1Root.empty() && pathIsEqualOrUnder(path, g_activeConfig.x1Root))
        dsprobe::logX1AccessFailure("GetFileAttributesW", error, path.c_str());
    SetLastError(error);
    return false;
}

void ensureParentDirectory(const std::wstring& filePath) {
    const auto slash = filePath.find_last_of(L'\\');
    if (slash == std::wstring::npos || slash <= 2) return;
    std::wstring dir = filePath.substr(0, slash);
    if (GetFileAttributesW(dir.c_str()) != INVALID_FILE_ATTRIBUTES) return;

    for (size_t pos = 3; pos <= dir.size(); ++pos) {
        if (pos == dir.size() || dir[pos] == L'\\') {
            std::wstring sub = dir.substr(0, pos);
            CreateDirectoryW(sub.c_str(), nullptr);
        }
    }
}

using detail::HookEntry;

bool isImportDllTarget(const char* dllName) noexcept {
    if (!dllName) return false;
    return _stricmp(dllName, "KERNEL32.dll") == 0 ||
           _stricmp(dllName, "KERNELBASE.dll") == 0 ||
           _strnicmp(dllName, "api-ms-win-core-file-", 21) == 0 ||
           _strnicmp(dllName, "ext-ms-win-kernel32-file-", 25) == 0;
}

struct IatPatch {
    ULONGLONG* slot;
    ULONGLONG original;
    ULONGLONG replacement;
    DWORD protection{};
};

size_t collectModuleIat(HMODULE mod, std::span<const HookEntry> hooks,
    std::vector<IatPatch>& patches, bool stdio = false) {
    if (!mod || hooks.empty()) return 0;
    const auto base = reinterpret_cast<const unsigned char*>(mod);
    const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return 0;
    const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return 0;

    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress || !dir.Size) return 0;

    const auto before = patches.size();
    auto desc = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress);
    for (; desc->Name; ++desc) {
        const auto dllName = reinterpret_cast<const char*>(base + desc->Name);
        if (stdio) {
            if (_stricmp(dllName, "ucrtbase.dll") != 0 &&
                _strnicmp(dllName, "api-ms-win-crt-stdio-", 21) != 0) continue;
        } else if (!isImportDllTarget(dllName)) continue;
        if (!desc->OriginalFirstThunk || !desc->FirstThunk) continue;

        auto origThunk = reinterpret_cast<const IMAGE_THUNK_DATA64*>(base + desc->OriginalFirstThunk);
        auto iatThunk = reinterpret_cast<IMAGE_THUNK_DATA64*>(const_cast<unsigned char*>(base) + desc->FirstThunk);
        for (; origThunk->u1.AddressOfData; ++origThunk, ++iatThunk) {
            if (IMAGE_SNAP_BY_ORDINAL64(origThunk->u1.Ordinal)) continue;
            const auto byName = reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(base + origThunk->u1.AddressOfData);
            const auto importName = reinterpret_cast<const char*>(byName->Name);
            for (const auto& hook : hooks) {
                if (strcmp(importName, hook.name) != 0) continue;
                const auto current = iatThunk->u1.Function;
                if (!*hook.original) *hook.original = reinterpret_cast<void*>(current);
                patches.push_back({&iatThunk->u1.Function, current, reinterpret_cast<ULONGLONG>(hook.replacement)});
                break;
            }
        }
    }
    return patches.size() - before;
}

bool applyIatPatches(std::vector<IatPatch>& patches) noexcept {
    size_t changed = 0;
    for (auto& patch : patches) {
        if (!VirtualProtect(patch.slot, sizeof(*patch.slot), PAGE_READWRITE, &patch.protection)) break;
        *patch.slot = patch.replacement;
        ++changed;
        DWORD ignored{};
        if (!VirtualProtect(patch.slot, sizeof(*patch.slot), patch.protection, &ignored)) break;
        if (changed == patches.size()) return true;
    }
    while (changed) {
        const auto& patch = patches[--changed];
        DWORD ignored{};
        if (VirtualProtect(patch.slot, sizeof(*patch.slot), PAGE_READWRITE, &ignored)) {
            *patch.slot = patch.original;
            VirtualProtect(patch.slot, sizeof(*patch.slot), patch.protection, &ignored);
        }
    }
    return false;
}

bool resolveConfigRoot(std::wstring& root, std::wstring& physical, bool x1 = false) {
    if (root.empty()) return true;
    if (root.size() < 3 || !iswalpha(root[0]) || root[1] != L':' || root[2] != L'\\')
        return false;
    wchar_t path[32768]{};
    const DWORD length = GetFullPathNameW(root.c_str(), static_cast<DWORD>(std::size(path)), path, nullptr);
    if (!length && x1) dsprobe::logX1AccessFailure("GetFullPathNameW", GetLastError(), root.c_str());
    if (!length || length >= std::size(path)) return false;
    const HANDLE directory = CreateFileW(path, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (directory == INVALID_HANDLE_VALUE) {
        if (x1) dsprobe::logX1AccessFailure("CreateFileW", GetLastError(), path);
        return false;
    }
    const std::unique_ptr<void, decltype(&CloseHandle)> handle(directory, CloseHandle);
    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(handle.get(), &info)) {
        if (x1) dsprobe::logX1AccessFailure("GetFileInformationByHandle", GetLastError(), path);
        return false;
    }
    if (!(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
        (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT))
        return false;
    root = normalizeRootDir(std::wstring_view(path, length));
    const DWORD resolved = GetFinalPathNameByHandleW(handle.get(), path, static_cast<DWORD>(std::size(path)), VOLUME_NAME_NT);
    if (!resolved && x1) dsprobe::logX1AccessFailure("GetFinalPathNameByHandleW", GetLastError(), root.c_str());
    if (!resolved || resolved >= std::size(path)) return false;
    physical.assign(path, resolved);
    return true;
}

bool validateConfig(VfsConfig& config) {
    if (!config.loaded || config.mutableRoot.empty()) return false;
    if (config.packageRoot.empty()) {
        wchar_t exePath[32768]{};
        const DWORD len = GetModuleFileNameW(nullptr, exePath, 32768);
        if (len > 0 && len < 32768) {
            std::wstring exeDir(exePath, len);
            const auto slash = exeDir.find_last_of(L"\\/");
            if (slash != std::wstring::npos) {
                config.packageRoot = normalizeRootDir(exeDir.substr(0, slash));
            }
        }
    }

    std::wstring mutablePhysical, packagePhysical, overlayPhysical, x1Physical;
    if (config.packageRoot.empty() ||
        !resolveConfigRoot(config.mutableRoot, mutablePhysical) ||
        !resolveConfigRoot(config.packageRoot, packagePhysical) ||
        !resolveConfigRoot(config.overlayRoot, overlayPhysical) ||
        !resolveConfigRoot(config.x1Root, x1Physical, true)) return false;
    const auto overlapsMutable = [&](const std::wstring& root) {
        return pathIsEqualOrUnder(mutablePhysical, root) || pathIsEqualOrUnder(root, mutablePhysical);
    };
    return !overlapsMutable(packagePhysical) && !overlapsMutable(overlayPhysical) && !overlapsMutable(x1Physical);
}

bool installVfsLocked(const VfsConfig& config, size_t& win32Slots, size_t& stdioSlots) {
    if (g_vfsInstalled) {
        return config.mutableRoot == g_activeConfig.mutableRoot &&
            config.overlayRoot == g_activeConfig.overlayRoot && config.x1Root == g_activeConfig.x1Root &&
            config.packageRoot == g_activeConfig.packageRoot;
    }
    g_activeConfig = config;
    const HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
    if (!kernel32) return false;
    const auto hooks = detail::win32Hooks(kernel32);

    std::vector<IatPatch> patches;
    const HMODULE exeMod = GetModuleHandleW(nullptr);
    const auto stdio = detail::stdioHooks(detail::evaluateRuntime, detail::acpToWide);
    stdioSlots = collectModuleIat(exeMod, stdio, patches, true);
    win32Slots = collectModuleIat(exeMod, hooks, patches);
    if (patches.empty()) return false;

    // Also patch companion DLLs located inside the DS package root.
    const HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE, GetCurrentProcessId());
    if (snapshot == INVALID_HANDLE_VALUE) return false;
    const std::unique_ptr<void, decltype(&CloseHandle)> snap(snapshot, CloseHandle);
    MODULEENTRY32W me{};
    me.dwSize = sizeof(me);
    if (!Module32FirstW(snap.get(), &me)) return false;
    do {
        if (me.hModule != exeMod && pathIsEqualOrUnder(me.szExePath, g_activeConfig.packageRoot)) {
            win32Slots += collectModuleIat(me.hModule, hooks, patches);
            stdioSlots += collectModuleIat(me.hModule, stdio, patches, true);
        }
    } while (Module32NextW(snap.get(), &me));
    if (GetLastError() != ERROR_NO_MORE_FILES || !applyIatPatches(patches)) return false;
    g_vfsInstalled = true;
    return true;
}

} // namespace

namespace detail {

std::wstring acpToWide(const char* text) {
    if (!text || !text[0]) return {};
    const size_t len = strnlen(text, kMaxSafePathChars + 1);
    if (len > kMaxSafePathChars) return std::wstring(len, L'X'); // Trigger length guard cleanly.
    const int needed = MultiByteToWideChar(CP_ACP, 0, text, static_cast<int>(len), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring wide(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_ACP, 0, text, static_cast<int>(len), wide.data(), needed);
    return wide;
}

std::wstring getCurrentDirectorySafe() {
    wchar_t buf[32768]{};
    const DWORD len = GetCurrentDirectoryW(32768, buf);
    return (len > 0 && len < 32768) ? std::wstring(buf, len) : std::wstring{};
}

void recordRedirectTier(VfsTier tier) noexcept {
    InterlockedIncrement64(&g_redirectCounts[static_cast<int>(tier)]);
}

const VfsConfig& activeConfig() noexcept {
    return g_activeConfig;
}

RouteDecision evaluateRuntime(std::wstring_view rawPath, bool isWriteIntent) {
    auto decision = resolvePath(g_activeConfig, rawPath, getCurrentDirectorySafe(), isWriteIntent, defaultExists);
    recordRedirectTier(decision.tier);
    if (decision.tier == VfsTier::Mutable && isWriteIntent && !decision.redirectedPath.empty()) {
        ensureParentDirectory(decision.redirectedPath);
    }
    return decision;
}

} // namespace detail

bool parseConfigText(std::string_view utf8Content, VfsConfig* outConfig) {
    if (!outConfig) return false;
    VfsConfig parsed{};
    if (utf8Content.size() >= 3 &&
        static_cast<unsigned char>(utf8Content[0]) == 0xEF &&
        static_cast<unsigned char>(utf8Content[1]) == 0xBB &&
        static_cast<unsigned char>(utf8Content[2]) == 0xBF) {
        utf8Content.remove_prefix(3);
    }

    std::unordered_set<std::string> seenKeys;
    size_t pos = 0;
    while (pos <= utf8Content.size()) {
        size_t nl = utf8Content.find('\n', pos);
        if (nl == std::string_view::npos) nl = utf8Content.size();
        auto rawLine = utf8Content.substr(pos, nl - pos);
        if (!rawLine.empty() && rawLine.back() == '\r') rawLine.remove_suffix(1);
        const auto line = trimAscii(rawLine);
        pos = nl + 1;
        if (line.empty() || line.front() == '#') {
            if (nl >= utf8Content.size()) break;
            continue;
        }
        const size_t eq = line.find('=');
        if (eq == std::string_view::npos || eq == 0) return false;

        const auto key = trimAscii(line.substr(0, eq));
        const auto value = trimAscii(line.substr(eq + 1));
        if (key.empty() || value.empty()) return false;
        if (key.find('\r') != std::string_view::npos || key.find('\0') != std::string_view::npos ||
            value.find('\r') != std::string_view::npos || value.find('\0') != std::string_view::npos) {
            return false;
        }
        if (!seenKeys.emplace(std::string(key)).second) return false;

        const auto wval = utf8ToWide(value);
        if (wval.empty()) return false;

        if (key == "schema_version") {
            if (value != "1" && value != "2") return false;
        } else if (key == "overlay_root") parsed.overlayRoot = normalizeRootDir(wval);
        else if (key == "x1_root") parsed.x1Root = normalizeRootDir(wval);
        else if (key == "mutable_root") parsed.mutableRoot = normalizeRootDir(wval);
        else if (key == "package_root") parsed.packageRoot = normalizeRootDir(wval);
        else if (key == "log_file") parsed.logFile = wval;
        else if (key.rfind("env.", 0) == 0 && key.size() > 4) {
            const auto varName = key.substr(4);
            for (const unsigned char ch : varName) {
                const bool validChar = (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') ||
                                       (ch >= '0' && ch <= '9') || ch == '_';
                if (!validChar) return false;
            }
            parsed.envVars.emplace_back(utf8ToWide(varName), wval);
        } else {
            return false;
        }
        if (nl >= utf8Content.size()) break;
    }

    if (parsed.mutableRoot.empty() || parsed.packageRoot.empty())
        return false;

    parsed.loaded = true;
    *outConfig = std::move(parsed);
    return true;
}

bool loadConfigFile(const wchar_t* path, VfsConfig* outConfig) {
    if (!path || !path[0] || !outConfig) return false;
    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER sz{};
    std::string content;
    bool ok = GetFileSizeEx(f, &sz) && sz.QuadPart > 0 && sz.QuadPart <= 1024 * 1024;
    if (ok) {
        content.resize(static_cast<size_t>(sz.QuadPart));
        DWORD readBytes{};
        ok = ReadFile(f, content.data(), static_cast<DWORD>(content.size()), &readBytes, nullptr) &&
             readBytes == content.size();
    }
    CloseHandle(f);
    if (!ok) return false;
    return parseConfigText(content, outConfig);
}

bool installVfs(const VfsConfig& config) noexcept {
    try {
        auto resolved = config;
        if (!validateConfig(resolved)) return false;
        size_t win32Slots{}, stdioSlots{};
        bool installed = false;
        AcquireSRWLockExclusive(&g_vfsInstallLock);
        try {
            installed = installVfsLocked(resolved, win32Slots, stdioSlots);
        } catch (...) {
        }
        ReleaseSRWLockExclusive(&g_vfsInstallLock);
        if (installed && (win32Slots || stdioSlots))
            dsprobe::log("dsvfs installed: iatSlots=%zu stdioSlots=%zu pkg=%ls", win32Slots, stdioSlots,
                resolved.packageRoot.c_str());
        return installed;
    } catch (...) {
        return false;
    }
}

uint64_t vfsRedirectedCount(VfsTier tier) noexcept {
    const auto idx = static_cast<int>(tier);
    if (idx < 0 || idx > 4) return 0;
    return static_cast<uint64_t>(InterlockedCompareExchange64(&g_redirectCounts[idx], 0, 0));
}

} // namespace dsprobe::vfs

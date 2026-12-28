#pragma once
#include <windows.h>
#include <cstdint>
#include <functional>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace dsprobe::vfs {

enum class VfsTier {
    PassThrough = 0,
    Mutable = 1,
    Overlay = 2,
    X1Mount = 3,
    Denied = 4,
};

struct VfsConfig {
    std::wstring overlayRoot;
    std::wstring x1Root;
    std::wstring mutableRoot;
    std::wstring packageRoot;
    std::wstring logFile;
    std::vector<std::pair<std::wstring, std::wstring>> envVars;
    bool loaded{false};
};

struct RouteDecision {
    VfsTier tier{VfsTier::PassThrough};
    std::wstring redirectedPath;
    bool rejectedGuard{false};
};

struct FindCandidate {
    VfsTier tier{VfsTier::PassThrough};
    std::wstring pattern;
    bool campaignSubdirsOnly{false};
};

using ExistsPredicate = std::function<bool(const std::wstring&)>;

bool parseConfigText(std::string_view utf8Content, VfsConfig* outConfig);
bool loadConfigFile(const wchar_t* path, VfsConfig* outConfig);
RouteDecision resolvePath(
    const VfsConfig& cfg,
    std::wstring_view rawPath,
    std::wstring_view currentDir,
    bool isWriteIntent,
    const ExistsPredicate& fileExists);
std::vector<FindCandidate> resolveFindCandidates(
    const VfsConfig& cfg,
    std::wstring_view rawPattern,
    std::wstring_view currentDir,
    bool* outDenied = nullptr);

bool installVfs(const VfsConfig& config) noexcept;
uint64_t vfsRedirectedCount(VfsTier tier) noexcept;

} // namespace dsprobe::vfs

#include "DsVfs.h"
#include "DsVfsRouting.h"
#include <cwctype>

namespace dsprobe::vfs {
namespace routing {
constexpr size_t kMaxSafePathChars = 32760;

std::wstring toLowerAscii(std::wstring_view input) {
    std::wstring out(input);
    for (auto& ch : out) {
        if (ch >= L'A' && ch <= L'Z') ch = static_cast<wchar_t>(ch + (L'a' - L'A'));
    }
    return out;
}

std::wstring normalizeRootDir(std::wstring_view dir) {
    if (dir.empty()) return {};
    std::wstring s(dir);
    for (auto& ch : s) {
        if (ch == L'/') ch = L'\\';
    }
    if (s.rfind(L"\\\\?\\", 0) == 0 && s.size() >= 6 && s[5] == L':') {
        s.erase(0, 4);
    }
    while (s.size() > 3 && s.back() == L'\\') s.pop_back();
    if (s.size() == 2 && s[1] == L':') s.push_back(L'\\');
    return s;
}

static bool equalsIgnoreCase(std::wstring_view a, std::wstring_view b) {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i) {
        if (towlower(a[i]) != towlower(b[i])) return false;
    }
    return true;
}

static bool startsWithIgnoreCase(std::wstring_view text, std::wstring_view prefix) {
    if (text.size() < prefix.size()) return false;
    return equalsIgnoreCase(text.substr(0, prefix.size()), prefix);
}

static bool endsWithIgnoreCase(std::wstring_view text, std::wstring_view suffix) {
    if (text.size() < suffix.size()) return false;
    return equalsIgnoreCase(text.substr(text.size() - suffix.size()), suffix);
}

bool pathIsEqualOrUnder(std::wstring_view path, std::wstring_view root) {
    if (root.empty()) return false;
    if (equalsIgnoreCase(path, root)) return true;
    if (root.back() == L'\\') return startsWithIgnoreCase(path, root);
    return path.size() > root.size() && startsWithIgnoreCase(path, root) && path[root.size()] == L'\\';
}

static bool isDriveQualified(std::wstring_view p) {
    return p.size() >= 3 && iswalpha(p[0]) && p[1] == L':' && (p[2] == L'\\' || p[2] == L'/');
}

static bool splitDrivePrefix(std::wstring_view path, std::wstring* prefix, std::wstring_view* rest) {
    if (!isDriveQualified(path)) return false;
    prefix->assign(path.substr(0, 3));
    (*prefix)[2] = L'\\';
    *rest = path.substr(3);
    return true;
}

static bool normalizeSegments(std::wstring_view rest, std::vector<std::wstring>* segments, bool allowAboveEmpty) {
    size_t i = 0;
    while (i < rest.size()) {
        while (i < rest.size() && (rest[i] == L'\\' || rest[i] == L'/')) ++i;
        if (i >= rest.size()) break;
        size_t j = i;
        while (j < rest.size() && rest[j] != L'\\' && rest[j] != L'/') ++j;
        const auto part = rest.substr(i, j - i);
        i = j;
        if (part == L".") continue;
        if (part == L"..") {
            if (segments->empty()) {
                if (!allowAboveEmpty) return false;
                continue;
            }
            segments->pop_back();
            continue;
        }
        segments->emplace_back(part);
    }
    return true;
}

static std::wstring joinSegments(std::wstring_view prefix, const std::vector<std::wstring>& segments) {
    std::wstring result(prefix);
    for (size_t i = 0; i < segments.size(); ++i) {
        if (!result.empty() && result.back() != L'\\') result.push_back(L'\\');
        result.append(segments[i]);
    }
    return result;
}

static bool isMutableRelative(std::wstring_view lowerRel) {
    if (lowerRel == L"bootstraplog.txt" || lowerRel == L"telemetrysessionid.txt" ||
        lowerRel == L"sessiontimerreport.csv") return true;
    if (lowerRel == L"autosave" || lowerRel.rfind(L"autosave\\", 0) == 0) return true;
    if (lowerRel == L"crash" || lowerRel.rfind(L"crash\\", 0) == 0) return true;
    if (endsWithIgnoreCase(lowerRel, L".log") || endsWithIgnoreCase(lowerRel, L".dmp")) return true;
    return false;
}

static bool isSystem32Dir(std::wstring_view normDir) {
    return endsWithIgnoreCase(normDir, L"\\windows\\system32") ||
           endsWithIgnoreCase(normDir, L"\\windows\\syswow64");
}

static std::wstring joinRootAndRel(std::wstring_view root, std::wstring_view rel) {
    if (root.empty()) return std::wstring(rel);
    std::wstring out(root);
    if (!rel.empty()) {
        if (out.back() != L'\\') out.push_back(L'\\');
        out.append(rel);
    }
    return out;
}

} // namespace routing

using namespace routing;

namespace {
bool normalizePackageRelativePath(
    const VfsConfig& cfg,
    std::wstring_view rawPath,
    std::wstring_view currentDir,
    std::wstring* outRelPath,
    std::wstring* outNormPkg,
    bool* outDenied,
    bool write = false) {
    *outDenied = false;
    outRelPath->clear();
    outNormPkg->clear();
    if (!cfg.loaded) return false;
    if (rawPath.empty() || rawPath.size() > kMaxSafePathChars || rawPath.find(L'\0') != std::wstring_view::npos) {
        *outDenied = true;
        return false;
    }

    std::wstring cleaned(rawPath);
    for (auto& ch : cleaned) {
        if (ch == L'/') ch = L'\\';
    }

    // Physical IPC transports bypass disk routing.
    if (startsWithIgnoreCase(cleaned, L"\\\\.\\pipe\\") ||
        startsWithIgnoreCase(cleaned, L"\\\\?\\pipe\\")) return false;
    if (startsWithIgnoreCase(cleaned, L"\\\\.\\") || startsWithIgnoreCase(cleaned, L"\\??\\")) {
        *outDenied = write;
        return false;
    }

    if (cleaned.rfind(L"\\\\?\\", 0) == 0 && cleaned.size() >= 6 && cleaned[5] == L':') {
        cleaned.erase(0, 4);
    }

    const std::wstring normCwd = normalizeRootDir(currentDir);
    const std::wstring normPkg = normalizeRootDir(cfg.packageRoot);
    *outNormPkg = normPkg;

    std::wstring rootPrefix;
    std::wstring_view rest;
    if (splitDrivePrefix(cleaned, &rootPrefix, &rest)) {
        std::vector<std::wstring> segs;
        if (!normalizeSegments(rest, &segs, false)) {
            *outDenied = true;
            return false;
        }
        const std::wstring absNorm = joinSegments(rootPrefix, segs);

        // Already pointing into redirected destinations? Never double-redirect.
        if (pathIsEqualOrUnder(absNorm, cfg.overlayRoot) || pathIsEqualOrUnder(absNorm, cfg.x1Root)) {
            *outDenied = write;
            return false;
        }
        if (pathIsEqualOrUnder(absNorm, cfg.mutableRoot)) {
            return false;
        }
        if (normPkg.empty() || !pathIsEqualOrUnder(absNorm, normPkg)) {
            *outDenied = write;
            return false;
        }
        const size_t relOffset = (normPkg.back() == L'\\') ? normPkg.size() : (normPkg.size() + 1);
        if (absNorm.size() <= relOffset) {
            *outDenied = write;
            return false;
        }
        *outRelPath = absNorm.substr(relOffset);
        return true;
    }

    if (!cleaned.empty() && (cleaned[0] == L'\\' || (cleaned.size() >= 2 && cleaned[1] == L':'))) {
        *outDenied = write;
        return false;
    }

    // Relative path: build from base segments if cwd is under packageRoot
    std::vector<std::wstring> baseSegs;
    if (!normCwd.empty() && !normPkg.empty()) {
        if (!pathIsEqualOrUnder(normCwd, normPkg) && !isSystem32Dir(normCwd)) {
            *outDenied = write;
            return false;
        }
        const size_t relOffset = (normPkg.back() == L'\\') ? normPkg.size() : (normPkg.size() + 1);
        if (pathIsEqualOrUnder(normCwd, normPkg) && normCwd.size() > relOffset) {
            normalizeSegments(normCwd.substr(relOffset), &baseSegs, false);
        }
    }
    if (!normalizeSegments(cleaned, &baseSegs, false)) {
        *outDenied = true;
        return false;
    }
    if (baseSegs.empty()) {
        *outDenied = write;
        return false;
    }
    *outRelPath = joinSegments(L"", baseSegs);
    return true;
}
} // namespace

RouteDecision resolvePath(
    const VfsConfig& cfg,
    std::wstring_view rawPath,
    std::wstring_view currentDir,
    bool isWriteIntent,
    const ExistsPredicate& fileExists) {
    std::wstring relPath;
    std::wstring normPkg;
    bool denied = false;
    if (!normalizePackageRelativePath(cfg, rawPath, currentDir, &relPath, &normPkg, &denied, isWriteIntent)) {
        return {denied ? VfsTier::Denied : VfsTier::PassThrough, {}, denied};
    }

    const std::wstring lowerRel = toLowerAscii(relPath);

    // Mutable shadows both cached layers. A write with no sandbox is denied.
    if (!cfg.mutableRoot.empty()) {
        auto candidate = joinRootAndRel(cfg.mutableRoot, relPath);
        if (isWriteIntent || isMutableRelative(lowerRel) || fileExists(candidate))
            return {VfsTier::Mutable, std::move(candidate), false};
    }
    if (isWriteIntent) return {VfsTier::Denied, {}, true};

    // Tier 2: Compact UWP overlay (only files actually present in overlayRoot)
    if (!cfg.overlayRoot.empty() &&
        (lowerRel.rfind(L"deploy\\ds\\", 0) == 0 || lowerRel.rfind(L"__cms__\\", 0) == 0)) {
        std::wstring candidate = joinRootAndRel(cfg.overlayRoot, relPath);
        if (fileExists(candidate)) {
            return {VfsTier::Overlay, std::move(candidate), false};
        }
    }

    // Tier 3: Read-only X1 campaign deploy/any/levels/campaign* directly from Mount
    if (!cfg.x1Root.empty() && lowerRel.rfind(L"deploy\\any\\levels\\campaign", 0) == 0) {
        std::wstring candidate = joinRootAndRel(cfg.x1Root, relPath);
        if (fileExists(candidate)) {
            return {VfsTier::X1Mount, std::move(candidate), false};
        }
    }

    // Tier 4: Original UWP Store LocalDS assets pass through cleanly
    return {VfsTier::PassThrough, {}, false};
}

std::vector<FindCandidate> resolveFindCandidates(
    const VfsConfig& cfg,
    std::wstring_view rawPattern,
    std::wstring_view currentDir,
    bool* outDenied) {
    bool denied = false;
    std::wstring relPath;
    std::wstring normPkg;
    if (!normalizePackageRelativePath(cfg, rawPattern, currentDir, &relPath, &normPkg, &denied)) {
        if (outDenied) *outDenied = denied;
        return {};
    }
    if (outDenied) *outDenied = false;

    const size_t slash = relPath.find_last_of(L'\\');
    const std::wstring relDir = (slash == std::wstring::npos) ? std::wstring{} : relPath.substr(0, slash);
    const std::wstring lowerDir = toLowerAscii(relDir);
    std::vector<FindCandidate> candidates;
    if (!cfg.mutableRoot.empty()) {
        candidates.push_back({VfsTier::Mutable, joinRootAndRel(cfg.mutableRoot, relPath), false});
    }

    const bool inOverlayTree =
        lowerDir == L"__cms__" || lowerDir.rfind(L"__cms__\\", 0) == 0 ||
        lowerDir == L"deploy" || lowerDir == L"deploy\\ds" || lowerDir.rfind(L"deploy\\ds\\", 0) == 0;
    if (!cfg.overlayRoot.empty() && inOverlayTree) {
        candidates.push_back({VfsTier::Overlay, joinRootAndRel(cfg.overlayRoot, relPath), false});
    }

    const bool isX1LevelsParent = (lowerDir == L"deploy\\any\\levels");
    const bool isX1CampaignDir = (lowerDir.rfind(L"deploy\\any\\levels\\campaign", 0) == 0);
    if (!cfg.x1Root.empty() && (isX1LevelsParent || isX1CampaignDir)) {
        candidates.push_back({VfsTier::X1Mount, joinRootAndRel(cfg.x1Root, relPath), isX1LevelsParent});
    }

    if (candidates.empty()) {
        return {};
    }
    if (!normPkg.empty()) {
        candidates.push_back({VfsTier::PassThrough, joinRootAndRel(normPkg, relPath), false});
    }
    return candidates;
}

} // namespace dsprobe::vfs

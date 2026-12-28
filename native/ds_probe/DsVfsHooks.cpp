#include "DsVfsInternal.h"
#include "DsVfsRouting.h"
#include "DsProbe.h"

#include <cstring>
#include <cwchar>
#include <memory>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace dsprobe::vfs::detail {
using namespace routing;
namespace {

bool hasWriteDesiredAccess(DWORD access, DWORD creationDisposition, DWORD flags) {
    if ((access & (GENERIC_WRITE | GENERIC_ALL | FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA |
        FILE_WRITE_ATTRIBUTES | DELETE | WRITE_DAC | WRITE_OWNER)) != 0 || (flags & FILE_FLAG_DELETE_ON_CLOSE))
        return true;
    return creationDisposition == CREATE_NEW || creationDisposition == CREATE_ALWAYS ||
           creationDisposition == OPEN_ALWAYS || creationDisposition == TRUNCATE_EXISTING;
}

using FnCreateFileA = HANDLE(WINAPI*)(LPCSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);
using FnCreateFileW = HANDLE(WINAPI*)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);
using FnCreateFile2 = HANDLE(WINAPI*)(LPCWSTR, DWORD, DWORD, DWORD, LPCREATEFILE2_EXTENDED_PARAMETERS);
using FnGetFileAttributesA = DWORD(WINAPI*)(LPCSTR);
using FnGetFileAttributesW = DWORD(WINAPI*)(LPCWSTR);
using FnGetFileAttributesExA = BOOL(WINAPI*)(LPCSTR, GET_FILEEX_INFO_LEVELS, LPVOID);
using FnGetFileAttributesExW = BOOL(WINAPI*)(LPCWSTR, GET_FILEEX_INFO_LEVELS, LPVOID);
using FnFindFirstFileA = HANDLE(WINAPI*)(LPCSTR, LPWIN32_FIND_DATAA);
using FnFindFirstFileW = HANDLE(WINAPI*)(LPCWSTR, LPWIN32_FIND_DATAW);
using FnFindFirstFileExA = HANDLE(WINAPI*)(LPCSTR, FINDEX_INFO_LEVELS, LPVOID, FINDEX_SEARCH_OPS, LPVOID, DWORD);
using FnFindFirstFileExW = HANDLE(WINAPI*)(LPCWSTR, FINDEX_INFO_LEVELS, LPVOID, FINDEX_SEARCH_OPS, LPVOID, DWORD);
using FnCreateDirectoryA = BOOL(WINAPI*)(LPCSTR, LPSECURITY_ATTRIBUTES);
using FnCreateDirectoryW = BOOL(WINAPI*)(LPCWSTR, LPSECURITY_ATTRIBUTES);
using FnDeleteFileA = BOOL(WINAPI*)(LPCSTR);
using FnDeleteFileW = BOOL(WINAPI*)(LPCWSTR);
using FnSetFileAttributesA = BOOL(WINAPI*)(LPCSTR, DWORD);
using FnSetFileAttributesW = BOOL(WINAPI*)(LPCWSTR, DWORD);
using FnMoveFileExA = BOOL(WINAPI*)(LPCSTR, LPCSTR, DWORD);
using FnMoveFileExW = BOOL(WINAPI*)(LPCWSTR, LPCWSTR, DWORD);
using FnFindNextFileA = BOOL(WINAPI*)(HANDLE, LPWIN32_FIND_DATAA);
using FnFindNextFileW = BOOL(WINAPI*)(HANDLE, LPWIN32_FIND_DATAW);
using FnFindClose = BOOL(WINAPI*)(HANDLE);

FnCreateFileA g_origCreateFileA = nullptr;
FnCreateFileW g_origCreateFileW = nullptr;
FnCreateFile2 g_origCreateFile2 = nullptr;
FnGetFileAttributesA g_origGetFileAttributesA = nullptr;
FnGetFileAttributesW g_origGetFileAttributesW = nullptr;
FnGetFileAttributesExA g_origGetFileAttributesExA = nullptr;
FnGetFileAttributesExW g_origGetFileAttributesExW = nullptr;
FnFindFirstFileA g_origFindFirstFileA = nullptr;
FnFindFirstFileW g_origFindFirstFileW = nullptr;
FnFindFirstFileExA g_origFindFirstFileExA = nullptr;
FnFindFirstFileExW g_origFindFirstFileExW = nullptr;
FnFindNextFileA g_origFindNextFileA = nullptr;
FnFindNextFileW g_origFindNextFileW = nullptr;
FnFindClose g_origFindClose = nullptr;
FnCreateDirectoryA g_origCreateDirectoryA = nullptr;
FnCreateDirectoryW g_origCreateDirectoryW = nullptr;
FnDeleteFileA g_origDeleteFileA = nullptr;
FnDeleteFileW g_origDeleteFileW = nullptr;
FnSetFileAttributesA g_origSetFileAttributesA = nullptr;
FnSetFileAttributesW g_origSetFileAttributesW = nullptr;
FnMoveFileExA g_origMoveFileExA = nullptr;
FnMoveFileExW g_origMoveFileExW = nullptr;

struct VirtualFindState {
    std::vector<WIN32_FIND_DATAW> entries;
    size_t cursor{1};
};

SRWLOCK g_virtualFindLock = SRWLOCK_INIT;
std::unordered_map<HANDLE, std::unique_ptr<VirtualFindState>> g_virtualFinds;

void wideToAcpFindData(const WIN32_FIND_DATAW& src, WIN32_FIND_DATAA* dst) noexcept {
    ZeroMemory(dst, sizeof(*dst));
    dst->dwFileAttributes = src.dwFileAttributes;
    dst->ftCreationTime = src.ftCreationTime;
    dst->ftLastAccessTime = src.ftLastAccessTime;
    dst->ftLastWriteTime = src.ftLastWriteTime;
    dst->nFileSizeHigh = src.nFileSizeHigh;
    dst->nFileSizeLow = src.nFileSizeLow;
    dst->dwReserved0 = src.dwReserved0;
    dst->dwReserved1 = src.dwReserved1;
    WideCharToMultiByte(CP_ACP, 0, src.cFileName, -1, dst->cFileName, MAX_PATH, nullptr, nullptr);
    WideCharToMultiByte(CP_ACP, 0, src.cAlternateFileName, -1, dst->cAlternateFileName, 14, nullptr, nullptr);
}

bool isCampaignDirectoryName(const wchar_t* name) noexcept {
    if (!name) return false;
    return wcscmp(name, L".") == 0 || wcscmp(name, L"..") == 0 ||
           _wcsnicmp(name, L"campaign", 8) == 0;
}

HANDLE createVirtualFindHandle(std::vector<WIN32_FIND_DATAW> entries, WIN32_FIND_DATAW* outFirst) {
    if (entries.empty()) {
        SetLastError(ERROR_FILE_NOT_FOUND);
        return INVALID_HANDLE_VALUE;
    }
    *outFirst = entries[0];
    auto state = std::make_unique<VirtualFindState>();
    state->entries = std::move(entries);
    state->cursor = 1;
    const HANDLE handle = reinterpret_cast<HANDLE>(state.get());
    {
        AcquireSRWLockExclusive(&g_virtualFindLock);
        const std::unique_ptr<SRWLOCK, decltype(&ReleaseSRWLockExclusive)> guard(&g_virtualFindLock, ReleaseSRWLockExclusive);
        g_virtualFinds.emplace(handle, std::move(state));
    }
    SetLastError(ERROR_SUCCESS);
    return handle;
}

std::vector<WIN32_FIND_DATAW> collectMergedFindEntries(
    const std::vector<FindCandidate>& candidates,
    FINDEX_INFO_LEVELS fInfoLevelId,
    FINDEX_SEARCH_OPS fSearchOp,
    LPVOID lpSearchFilter,
    DWORD dwAdditionalFlags,
    bool useEx,
    DWORD* outError) {
    std::vector<WIN32_FIND_DATAW> merged;
    std::unordered_set<std::wstring> seenNames;
    DWORD lastErr = ERROR_FILE_NOT_FOUND;

    for (const auto& cand : candidates) {
        WIN32_FIND_DATAW fd{};
        HANDLE h = INVALID_HANDLE_VALUE;
        if (useEx && g_origFindFirstFileExW) {
            h = g_origFindFirstFileExW(cand.pattern.c_str(), fInfoLevelId, &fd, fSearchOp, lpSearchFilter, dwAdditionalFlags);
        } else if (g_origFindFirstFileW) {
            h = g_origFindFirstFileW(cand.pattern.c_str(), &fd);
        }
        if (h == INVALID_HANDLE_VALUE) {
            const DWORD err = GetLastError();
            if (err != ERROR_FILE_NOT_FOUND && err != ERROR_PATH_NOT_FOUND) {
                if (cand.tier == VfsTier::X1Mount)
                    dsprobe::logX1AccessFailure(useEx ? "FindFirstFileExW" : "FindFirstFileW", err, cand.pattern.c_str());
                lastErr = err;
            }
            continue;
        }
        const auto close = [](HANDLE find) { if (g_origFindClose) g_origFindClose(find); };
        const std::unique_ptr<void, decltype(close)> findGuard(h, close);
        do {
            if (cand.campaignSubdirsOnly && !isCampaignDirectoryName(fd.cFileName)) {
                continue;
            }
            const auto key = toLowerAscii(fd.cFileName);
            if (seenNames.insert(key).second) {
                merged.push_back(fd);
                recordRedirectTier(cand.tier);
            }
        } while (g_origFindNextFileW && g_origFindNextFileW(h, &fd));
    }

    if (outError) *outError = merged.empty() ? lastErr : ERROR_SUCCESS;
    return merged;
}

bool tryVirtualFindFirst(
    std::wstring_view pattern,
    FINDEX_INFO_LEVELS fInfoLevelId,
    FINDEX_SEARCH_OPS fSearchOp,
    LPVOID lpSearchFilter,
    DWORD dwAdditionalFlags,
    bool useEx,
    HANDLE* outHandle,
    WIN32_FIND_DATAW* outFirst) {
    bool denied = false;
    const auto candidates = resolveFindCandidates(activeConfig(), pattern, getCurrentDirectorySafe(), &denied);
    if (denied) {
        SetLastError(ERROR_ACCESS_DENIED);
        *outHandle = INVALID_HANDLE_VALUE;
        return true;
    }
    if (candidates.empty()) return false;
    DWORD err = ERROR_FILE_NOT_FOUND;
    auto entries = collectMergedFindEntries(candidates, fInfoLevelId, fSearchOp, lpSearchFilter, dwAdditionalFlags, useEx, &err);
    if (entries.empty()) {
        SetLastError(err);
        *outHandle = INVALID_HANDLE_VALUE;
        return true;
    }
    *outHandle = createVirtualFindHandle(std::move(entries), outFirst);
    return true;
}

bool tryVirtualFindNext(HANDLE hFindFile, bool* outHasNext, WIN32_FIND_DATAW* outData) {
    bool isVirtual = false;
    bool hasNext = false;
    AcquireSRWLockExclusive(&g_virtualFindLock);
    const auto it = g_virtualFinds.find(hFindFile);
    if (it != g_virtualFinds.end()) {
        isVirtual = true;
        auto& st = *it->second;
        if (st.cursor < st.entries.size()) {
            *outData = st.entries[st.cursor++];
            hasNext = true;
        }
    }
    ReleaseSRWLockExclusive(&g_virtualFindLock);
    *outHasNext = hasNext;
    return isVirtual;
}

HANDLE reportX1Open(const RouteDecision& decision, HANDLE file, const char* operation) noexcept {
    if (file == INVALID_HANDLE_VALUE && decision.tier == VfsTier::X1Mount)
        dsprobe::logX1AccessFailure(operation, GetLastError(), decision.redirectedPath.c_str());
    return file;
}

HANDLE WINAPI hookCreateFileW(LPCWSTR lpFileName, DWORD dwDesiredAccess, DWORD dwShareMode,
    LPSECURITY_ATTRIBUTES lpSecurityAttributes, DWORD dwCreationDisposition, DWORD dwFlagsAndAttributes, HANDLE hTemplateFile) {
    if (lpFileName) {
        const auto decision = evaluateRuntime(lpFileName, hasWriteDesiredAccess(dwDesiredAccess, dwCreationDisposition, dwFlagsAndAttributes));
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return INVALID_HANDLE_VALUE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return reportX1Open(decision, g_origCreateFileW(decision.redirectedPath.c_str(), dwDesiredAccess, dwShareMode,
                lpSecurityAttributes, dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile), "CreateFileW");
        }
    }
    return g_origCreateFileW(lpFileName, dwDesiredAccess, dwShareMode, lpSecurityAttributes, dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
}

HANDLE WINAPI hookCreateFileA(LPCSTR lpFileName, DWORD dwDesiredAccess, DWORD dwShareMode,
    LPSECURITY_ATTRIBUTES lpSecurityAttributes, DWORD dwCreationDisposition, DWORD dwFlagsAndAttributes, HANDLE hTemplateFile) {
    if (lpFileName) {
        const auto wide = acpToWide(lpFileName);
        const auto decision = evaluateRuntime(wide, hasWriteDesiredAccess(dwDesiredAccess, dwCreationDisposition, dwFlagsAndAttributes));
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return INVALID_HANDLE_VALUE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return reportX1Open(decision, g_origCreateFileW(decision.redirectedPath.c_str(), dwDesiredAccess, dwShareMode,
                lpSecurityAttributes, dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile), "CreateFileW");
        }
    }
    return g_origCreateFileA(lpFileName, dwDesiredAccess, dwShareMode, lpSecurityAttributes, dwCreationDisposition, dwFlagsAndAttributes, hTemplateFile);
}

HANDLE WINAPI hookCreateFile2(LPCWSTR lpFileName, DWORD dwDesiredAccess, DWORD dwShareMode,
    DWORD dwCreationDisposition, LPCREATEFILE2_EXTENDED_PARAMETERS pCreateExParams) {
    if (lpFileName) {
        const auto flags = pCreateExParams ? pCreateExParams->dwFileFlags : 0;
        const auto decision = evaluateRuntime(lpFileName, hasWriteDesiredAccess(dwDesiredAccess, dwCreationDisposition, flags));
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return INVALID_HANDLE_VALUE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return reportX1Open(decision, g_origCreateFile2(decision.redirectedPath.c_str(), dwDesiredAccess, dwShareMode,
                dwCreationDisposition, pCreateExParams), "CreateFile2");
        }
    }
    return g_origCreateFile2(lpFileName, dwDesiredAccess, dwShareMode, dwCreationDisposition, pCreateExParams);
}

DWORD WINAPI hookGetFileAttributesW(LPCWSTR lpFileName) {
    if (lpFileName) {
        const auto decision = evaluateRuntime(lpFileName, false);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return INVALID_FILE_ATTRIBUTES;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origGetFileAttributesW(decision.redirectedPath.c_str());
        }
    }
    return g_origGetFileAttributesW(lpFileName);
}

DWORD WINAPI hookGetFileAttributesA(LPCSTR lpFileName) {
    if (lpFileName) {
        const auto wide = acpToWide(lpFileName);
        const auto decision = evaluateRuntime(wide, false);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return INVALID_FILE_ATTRIBUTES;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origGetFileAttributesW(decision.redirectedPath.c_str());
        }
    }
    return g_origGetFileAttributesA(lpFileName);
}

BOOL WINAPI hookGetFileAttributesExW(LPCWSTR lpFileName, GET_FILEEX_INFO_LEVELS fInfoLevelId, LPVOID lpFileInformation) {
    if (lpFileName) {
        const auto decision = evaluateRuntime(lpFileName, false);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origGetFileAttributesExW(decision.redirectedPath.c_str(), fInfoLevelId, lpFileInformation);
        }
    }
    return g_origGetFileAttributesExW(lpFileName, fInfoLevelId, lpFileInformation);
}

BOOL WINAPI hookGetFileAttributesExA(LPCSTR lpFileName, GET_FILEEX_INFO_LEVELS fInfoLevelId, LPVOID lpFileInformation) {
    if (lpFileName) {
        const auto wide = acpToWide(lpFileName);
        const auto decision = evaluateRuntime(wide, false);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origGetFileAttributesExW(decision.redirectedPath.c_str(), fInfoLevelId, lpFileInformation);
        }
    }
    return g_origGetFileAttributesExA(lpFileName, fInfoLevelId, lpFileInformation);
}

HANDLE WINAPI hookFindFirstFileW(LPCWSTR lpFileName, LPWIN32_FIND_DATAW lpFindFileData) try {
    HANDLE h = INVALID_HANDLE_VALUE;
    if (lpFileName && lpFindFileData &&
        tryVirtualFindFirst(lpFileName, FindExInfoStandard, FindExSearchNameMatch, nullptr, 0, false, &h, lpFindFileData)) {
        return h;
    }
    return g_origFindFirstFileW(lpFileName, lpFindFileData);
} catch (const std::bad_alloc&) {
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return INVALID_HANDLE_VALUE;
}

HANDLE WINAPI hookFindFirstFileA(LPCSTR lpFileName, LPWIN32_FIND_DATAA lpFindFileData) try {
    if (lpFileName && lpFindFileData) {
        HANDLE h = INVALID_HANDLE_VALUE;
        WIN32_FIND_DATAW firstW{};
        if (tryVirtualFindFirst(acpToWide(lpFileName), FindExInfoStandard, FindExSearchNameMatch, nullptr, 0, false, &h, &firstW)) {
            if (h != INVALID_HANDLE_VALUE) wideToAcpFindData(firstW, lpFindFileData);
            return h;
        }
    }
    return g_origFindFirstFileA(lpFileName, lpFindFileData);
} catch (const std::bad_alloc&) {
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return INVALID_HANDLE_VALUE;
}

HANDLE WINAPI hookFindFirstFileExW(LPCWSTR lpFileName, FINDEX_INFO_LEVELS fInfoLevelId, LPVOID lpFindFileData,
    FINDEX_SEARCH_OPS fSearchOp, LPVOID lpSearchFilter, DWORD dwAdditionalFlags) try {
    HANDLE h = INVALID_HANDLE_VALUE;
    if (lpFileName && lpFindFileData &&
        tryVirtualFindFirst(lpFileName, fInfoLevelId, fSearchOp, lpSearchFilter, dwAdditionalFlags, true,
            &h, static_cast<LPWIN32_FIND_DATAW>(lpFindFileData))) {
        return h;
    }
    return g_origFindFirstFileExW(lpFileName, fInfoLevelId, lpFindFileData, fSearchOp, lpSearchFilter, dwAdditionalFlags);
} catch (const std::bad_alloc&) {
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return INVALID_HANDLE_VALUE;
}

HANDLE WINAPI hookFindFirstFileExA(LPCSTR lpFileName, FINDEX_INFO_LEVELS fInfoLevelId, LPVOID lpFindFileData,
    FINDEX_SEARCH_OPS fSearchOp, LPVOID lpSearchFilter, DWORD dwAdditionalFlags) try {
    if (lpFileName && lpFindFileData) {
        HANDLE h = INVALID_HANDLE_VALUE;
        WIN32_FIND_DATAW firstW{};
        if (tryVirtualFindFirst(acpToWide(lpFileName), fInfoLevelId, fSearchOp, lpSearchFilter, dwAdditionalFlags, true, &h, &firstW)) {
            if (h != INVALID_HANDLE_VALUE) wideToAcpFindData(firstW, static_cast<LPWIN32_FIND_DATAA>(lpFindFileData));
            return h;
        }
    }
    return g_origFindFirstFileExA(lpFileName, fInfoLevelId, lpFindFileData, fSearchOp, lpSearchFilter, dwAdditionalFlags);
} catch (const std::bad_alloc&) {
    SetLastError(ERROR_NOT_ENOUGH_MEMORY);
    return INVALID_HANDLE_VALUE;
}

BOOL WINAPI hookFindNextFileW(HANDLE hFindFile, LPWIN32_FIND_DATAW lpFindFileData) {
    bool hasNext = false;
    WIN32_FIND_DATAW nextData{};
    if (tryVirtualFindNext(hFindFile, &hasNext, &nextData)) {
        if (!hasNext) {
            SetLastError(ERROR_NO_MORE_FILES);
            return FALSE;
        }
        if (lpFindFileData) *lpFindFileData = nextData;
        return TRUE;
    }
    return g_origFindNextFileW(hFindFile, lpFindFileData);
}

BOOL WINAPI hookFindNextFileA(HANDLE hFindFile, LPWIN32_FIND_DATAA lpFindFileData) {
    bool hasNext = false;
    WIN32_FIND_DATAW nextData{};
    if (tryVirtualFindNext(hFindFile, &hasNext, &nextData)) {
        if (!hasNext) {
            SetLastError(ERROR_NO_MORE_FILES);
            return FALSE;
        }
        if (lpFindFileData) wideToAcpFindData(nextData, lpFindFileData);
        return TRUE;
    }
    return g_origFindNextFileA(hFindFile, lpFindFileData);
}

BOOL WINAPI hookFindClose(HANDLE hFindFile) {
    bool isVirtual = false;
    AcquireSRWLockExclusive(&g_virtualFindLock);
    const auto it = g_virtualFinds.find(hFindFile);
    if (it != g_virtualFinds.end()) {
        isVirtual = true;
        g_virtualFinds.erase(it);
    }
    ReleaseSRWLockExclusive(&g_virtualFindLock);
    if (isVirtual) {
        SetLastError(ERROR_SUCCESS);
        return TRUE;
    }
    return g_origFindClose(hFindFile);
}

BOOL WINAPI hookCreateDirectoryW(LPCWSTR lpPathName, LPSECURITY_ATTRIBUTES lpSecurityAttributes) {
    if (lpPathName) {
        const auto decision = evaluateRuntime(lpPathName, true);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origCreateDirectoryW(decision.redirectedPath.c_str(), lpSecurityAttributes);
        }
    }
    return g_origCreateDirectoryW(lpPathName, lpSecurityAttributes);
}

BOOL WINAPI hookCreateDirectoryA(LPCSTR lpPathName, LPSECURITY_ATTRIBUTES lpSecurityAttributes) {
    if (lpPathName) {
        const auto wide = acpToWide(lpPathName);
        const auto decision = evaluateRuntime(wide, true);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origCreateDirectoryW(decision.redirectedPath.c_str(), lpSecurityAttributes);
        }
    }
    return g_origCreateDirectoryA(lpPathName, lpSecurityAttributes);
}

BOOL WINAPI hookDeleteFileW(LPCWSTR lpFileName) {
    if (lpFileName) {
        const auto decision = evaluateRuntime(lpFileName, true);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origDeleteFileW(decision.redirectedPath.c_str());
        }
    }
    return g_origDeleteFileW(lpFileName);
}

BOOL WINAPI hookDeleteFileA(LPCSTR lpFileName) {
    if (lpFileName) {
        const auto wide = acpToWide(lpFileName);
        const auto decision = evaluateRuntime(wide, true);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origDeleteFileW(decision.redirectedPath.c_str());
        }
    }
    return g_origDeleteFileA(lpFileName);
}

BOOL WINAPI hookSetFileAttributesW(LPCWSTR lpFileName, DWORD dwFileAttributes) {
    if (lpFileName) {
        const auto decision = evaluateRuntime(lpFileName, true);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origSetFileAttributesW(decision.redirectedPath.c_str(), dwFileAttributes);
        }
    }
    return g_origSetFileAttributesW(lpFileName, dwFileAttributes);
}

BOOL WINAPI hookSetFileAttributesA(LPCSTR lpFileName, DWORD dwFileAttributes) {
    if (lpFileName) {
        const auto wide = acpToWide(lpFileName);
        const auto decision = evaluateRuntime(wide, true);
        if (decision.tier == VfsTier::Denied) {
            SetLastError(ERROR_ACCESS_DENIED);
            return FALSE;
        }
        if (decision.tier != VfsTier::PassThrough) {
            return g_origSetFileAttributesW(decision.redirectedPath.c_str(), dwFileAttributes);
        }
    }
    return g_origSetFileAttributesA(lpFileName, dwFileAttributes);
}

BOOL WINAPI hookMoveFileExW(LPCWSTR lpExistingFileName, LPCWSTR lpNewFileName, DWORD dwFlags) {
    std::wstring srcPath, dstPath;
    LPCWSTR useSrc = lpExistingFileName;
    LPCWSTR useDst = lpNewFileName;
    if (lpExistingFileName) {
        const auto d = evaluateRuntime(lpExistingFileName, true);
        if (d.tier == VfsTier::Denied) { SetLastError(ERROR_ACCESS_DENIED); return FALSE; }
        if (d.tier != VfsTier::PassThrough) { srcPath = d.redirectedPath; useSrc = srcPath.c_str(); }
    }
    if (lpNewFileName) {
        const auto d = evaluateRuntime(lpNewFileName, true);
        if (d.tier == VfsTier::Denied) { SetLastError(ERROR_ACCESS_DENIED); return FALSE; }
        if (d.tier != VfsTier::PassThrough) { dstPath = d.redirectedPath; useDst = dstPath.c_str(); }
    }
    return g_origMoveFileExW(useSrc, useDst, dwFlags);
}

BOOL WINAPI hookMoveFileExA(LPCSTR lpExistingFileName, LPCSTR lpNewFileName, DWORD dwFlags) {
    std::wstring srcPath, dstPath;
    bool useWide = false;
    if (lpExistingFileName) {
        const auto wide = acpToWide(lpExistingFileName);
        const auto d = evaluateRuntime(wide, true);
        if (d.tier == VfsTier::Denied) { SetLastError(ERROR_ACCESS_DENIED); return FALSE; }
        if (d.tier != VfsTier::PassThrough) { srcPath = d.redirectedPath; useWide = true; }
        else srcPath = wide;
    }
    if (lpNewFileName) {
        const auto wide = acpToWide(lpNewFileName);
        const auto d = evaluateRuntime(wide, true);
        if (d.tier == VfsTier::Denied) { SetLastError(ERROR_ACCESS_DENIED); return FALSE; }
        if (d.tier != VfsTier::PassThrough) { dstPath = d.redirectedPath; useWide = true; }
        else dstPath = wide;
    }
    if (useWide) {
        return g_origMoveFileExW(lpExistingFileName ? srcPath.c_str() : nullptr,
            lpNewFileName ? dstPath.c_str() : nullptr, dwFlags);
    }
    return g_origMoveFileExA(lpExistingFileName, lpNewFileName, dwFlags);
}

} // namespace

std::span<const HookEntry> win32Hooks(HMODULE kernel32) noexcept {
    if (!kernel32) return {};
    resolve(kernel32, g_origCreateFileA, "CreateFileA");
    resolve(kernel32, g_origCreateFileW, "CreateFileW");
    resolve(kernel32, g_origCreateFile2, "CreateFile2");
    resolve(kernel32, g_origGetFileAttributesA, "GetFileAttributesA");
    resolve(kernel32, g_origGetFileAttributesW, "GetFileAttributesW");
    resolve(kernel32, g_origGetFileAttributesExA, "GetFileAttributesExA");
    resolve(kernel32, g_origGetFileAttributesExW, "GetFileAttributesExW");
    resolve(kernel32, g_origFindFirstFileA, "FindFirstFileA");
    resolve(kernel32, g_origFindFirstFileW, "FindFirstFileW");
    resolve(kernel32, g_origFindFirstFileExA, "FindFirstFileExA");
    resolve(kernel32, g_origFindFirstFileExW, "FindFirstFileExW");
    resolve(kernel32, g_origFindNextFileA, "FindNextFileA");
    resolve(kernel32, g_origFindNextFileW, "FindNextFileW");
    resolve(kernel32, g_origFindClose, "FindClose");
    resolve(kernel32, g_origCreateDirectoryA, "CreateDirectoryA");
    resolve(kernel32, g_origCreateDirectoryW, "CreateDirectoryW");
    resolve(kernel32, g_origDeleteFileA, "DeleteFileA");
    resolve(kernel32, g_origDeleteFileW, "DeleteFileW");
    resolve(kernel32, g_origSetFileAttributesA, "SetFileAttributesA");
    resolve(kernel32, g_origSetFileAttributesW, "SetFileAttributesW");
    resolve(kernel32, g_origMoveFileExA, "MoveFileExA");
    resolve(kernel32, g_origMoveFileExW, "MoveFileExW");

    static const HookEntry hooks[] = {
        {"CreateFileA", reinterpret_cast<void*>(&hookCreateFileA), reinterpret_cast<void**>(&g_origCreateFileA)},
        {"CreateFileW", reinterpret_cast<void*>(&hookCreateFileW), reinterpret_cast<void**>(&g_origCreateFileW)},
        {"CreateFile2", reinterpret_cast<void*>(&hookCreateFile2), reinterpret_cast<void**>(&g_origCreateFile2)},
        {"GetFileAttributesA", reinterpret_cast<void*>(&hookGetFileAttributesA), reinterpret_cast<void**>(&g_origGetFileAttributesA)},
        {"GetFileAttributesW", reinterpret_cast<void*>(&hookGetFileAttributesW), reinterpret_cast<void**>(&g_origGetFileAttributesW)},
        {"GetFileAttributesExA", reinterpret_cast<void*>(&hookGetFileAttributesExA), reinterpret_cast<void**>(&g_origGetFileAttributesExA)},
        {"GetFileAttributesExW", reinterpret_cast<void*>(&hookGetFileAttributesExW), reinterpret_cast<void**>(&g_origGetFileAttributesExW)},
        {"FindFirstFileA", reinterpret_cast<void*>(&hookFindFirstFileA), reinterpret_cast<void**>(&g_origFindFirstFileA)},
        {"FindFirstFileW", reinterpret_cast<void*>(&hookFindFirstFileW), reinterpret_cast<void**>(&g_origFindFirstFileW)},
        {"FindFirstFileExA", reinterpret_cast<void*>(&hookFindFirstFileExA), reinterpret_cast<void**>(&g_origFindFirstFileExA)},
        {"FindFirstFileExW", reinterpret_cast<void*>(&hookFindFirstFileExW), reinterpret_cast<void**>(&g_origFindFirstFileExW)},
        {"FindNextFileA", reinterpret_cast<void*>(&hookFindNextFileA), reinterpret_cast<void**>(&g_origFindNextFileA)},
        {"FindNextFileW", reinterpret_cast<void*>(&hookFindNextFileW), reinterpret_cast<void**>(&g_origFindNextFileW)},
        {"FindClose", reinterpret_cast<void*>(&hookFindClose), reinterpret_cast<void**>(&g_origFindClose)},
        {"CreateDirectoryA", reinterpret_cast<void*>(&hookCreateDirectoryA), reinterpret_cast<void**>(&g_origCreateDirectoryA)},
        {"CreateDirectoryW", reinterpret_cast<void*>(&hookCreateDirectoryW), reinterpret_cast<void**>(&g_origCreateDirectoryW)},
        {"DeleteFileA", reinterpret_cast<void*>(&hookDeleteFileA), reinterpret_cast<void**>(&g_origDeleteFileA)},
        {"DeleteFileW", reinterpret_cast<void*>(&hookDeleteFileW), reinterpret_cast<void**>(&g_origDeleteFileW)},
        {"SetFileAttributesA", reinterpret_cast<void*>(&hookSetFileAttributesA), reinterpret_cast<void**>(&g_origSetFileAttributesA)},
        {"SetFileAttributesW", reinterpret_cast<void*>(&hookSetFileAttributesW), reinterpret_cast<void**>(&g_origSetFileAttributesW)},
        {"MoveFileExA", reinterpret_cast<void*>(&hookMoveFileExA), reinterpret_cast<void**>(&g_origMoveFileExA)},
        {"MoveFileExW", reinterpret_cast<void*>(&hookMoveFileExW), reinterpret_cast<void**>(&g_origMoveFileExW)},
    };
    return hooks;
}

} // namespace dsprobe::vfs::detail

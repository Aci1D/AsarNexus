#include "TmsLocalStore.h"
#include <algorithm>
#include <chrono>
#include <fstream>
#include <iterator>
#include <memory>
#include <atomic>

namespace asar::storage {
namespace {

std::filesystem::path displayFilePath(const std::filesystem::path& dataPath) {
    auto p = dataPath;
    p += L".display.txt";
    return p;
}

bool atomicWriteFile(const std::filesystem::path& target, const void* data, size_t size) noexcept {
    static std::atomic<uint64_t> sequence{};
    try {
        std::error_code ec;
        std::filesystem::create_directories(target.parent_path(), ec);
        if (ec) return false;
        auto tmp = target;
        tmp += L".part-" + std::to_wstring(GetCurrentProcessId()) + L"-" +
            std::to_wstring(GetTickCount64()) + L"-" + std::to_wstring(++sequence);
        const auto destination = std::filesystem::absolute(target).native();
        const auto nameBytes = destination.size() * sizeof(wchar_t);
        const auto renameBytes = offsetof(FILE_RENAME_INFO, FileName) + nameBytes + sizeof(wchar_t);
        if (size > MAXDWORD || renameBytes > MAXDWORD) return false;
        auto infoBytes = std::make_unique<unsigned char[]>(renameBytes);
        auto* info = reinterpret_cast<FILE_RENAME_INFO*>(infoBytes.get());
        // FILE_RENAME_REPLACE_IF_EXISTS | FILE_RENAME_POSIX_SEMANTICS. Existing
        // readers keep the old file object while new readers see the replacement.
        constexpr DWORD replaceExisting = 0x1, posixSemantics = 0x2;
        info->Flags = replaceExisting | posixSemantics;
        info->FileNameLength = static_cast<DWORD>(nameBytes);
        // The Win32 rename path also reads the terminating wide NUL.
        memcpy(info->FileName, destination.c_str(), nameBytes + sizeof(wchar_t));
        const auto file = CreateFileW(tmp.c_str(), GENERIC_WRITE | DELETE,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) return false;
        DWORD written{};
        bool ok = WriteFile(file, data, static_cast<DWORD>(size), &written, nullptr) &&
            written == size && FlushFileBuffers(file);
        DWORD error = ok ? ERROR_SUCCESS : GetLastError();
        if (ok) {
            for (unsigned attempt = 0; attempt < 5; ++attempt) {
                ok = SetFileInformationByHandle(file, FileRenameInfoEx, info, static_cast<DWORD>(renameBytes)) != 0;
                if (ok) break;
                error = GetLastError();
                if (attempt == 4 || (error != ERROR_SHARING_VIOLATION && error != ERROR_ACCESS_DENIED)) break;
                Sleep(10);
            }
        }
        CloseHandle(file);
        if (!ok) DeleteFileW(tmp.c_str());
        SetLastError(ok ? ERROR_SUCCESS : error);
        return ok;
    } catch (...) {
        return false;
    }
}

} // namespace

bool TryNormalizeCoopSlotName(
    const wchar_t* rawName,
    int* outSlotId,
    const wchar_t** outCanonicalRelW,
    const char** outCanonicalRelA) noexcept {
    if (!rawName || !rawName[0]) return false;
    std::wstring normalized(rawName);
    std::replace(normalized.begin(), normalized.end(), L'\\', L'/');
    while (!normalized.empty() && normalized.front() == L'/') normalized.erase(normalized.begin());
    const size_t prefixLen = wcslen(kSavePrefixW);
    if (normalized.size() > prefixLen && _wcsnicmp(normalized.c_str(), kSavePrefixW, prefixLen) == 0) {
        normalized.erase(0, prefixLen);
    }
    for (const auto& spec : kCoopSlots) {
        if (_wcsicmp(normalized.c_str(), spec.relW) == 0) {
            if (outSlotId) *outSlotId = spec.slotId;
            if (outCanonicalRelW) *outCanonicalRelW = spec.relW;
            if (outCanonicalRelA) *outCanonicalRelA = spec.relA;
            return true;
        }
    }
    return false;
}

std::wstring Utf8ToWide(const std::string& utf8) {
    if (utf8.empty()) return {};
    const int needed = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring wide(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), wide.data(), needed);
    return wide;
}

std::string WideToUtf8(const std::wstring& wide) {
    if (wide.empty()) return {};
    const int needed = WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string utf8(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), utf8.data(), needed, nullptr, nullptr);
    return utf8;
}

std::filesystem::path ResolveLocalSlotDataPath(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW) {
    std::filesystem::path base(localRoot);
    base /= std::to_wstring(xuid);
    base /= kServerScidW;
    std::wstring rel(canonicalRelW);
    std::replace(rel.begin(), rel.end(), L'/', L'\\');
    return base / rel;
}

bool WriteLocalSlotAtomic(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW,
    const void* data,
    size_t length,
    const std::string& displayUtf8) noexcept {
    if (!localRoot || !localRoot[0] || xuid == 0 || !canonicalRelW || !data || length == 0 || length > kMaxLocalBlobBytes) {
        return false;
    }
    try {
        const auto dataPath = ResolveLocalSlotDataPath(localRoot, xuid, canonicalRelW);
        if (!atomicWriteFile(dataPath, data, length)) return false;
        const std::string disp = displayUtf8.empty() ? std::string("{}") : displayUtf8;
        return atomicWriteFile(displayFilePath(dataPath), disp.data(), disp.size());
    } catch (...) {
        return false;
    }
}

bool ReadLocalSlotBytesWithError(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW,
    size_t maxLen,
    std::vector<uint8_t>& outBytes,
    DWORD* outWin32Error) noexcept {
    if (outWin32Error) *outWin32Error = ERROR_SUCCESS;
    outBytes.clear();
    if (!localRoot || !localRoot[0]) {
        if (outWin32Error) *outWin32Error = ERROR_PATH_NOT_FOUND;
        return false;
    }
    if (xuid == 0 || !canonicalRelW) {
        if (outWin32Error) *outWin32Error = ERROR_INVALID_PARAMETER;
        return false;
    }
    try {
        const auto dataPath = ResolveLocalSlotDataPath(localRoot, xuid, canonicalRelW);
        HANDLE file = CreateFileW(
            dataPath.c_str(),
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
        if (file == INVALID_HANDLE_VALUE) {
            const DWORD err = GetLastError();
            if (outWin32Error) *outWin32Error = err != ERROR_SUCCESS ? err : ERROR_FILE_NOT_FOUND;
            return false;
        }
        const std::unique_ptr<void, decltype(&CloseHandle)> reader(file, &CloseHandle);
        LARGE_INTEGER sizeLi{};
        if (!GetFileSizeEx(reader.get(), &sizeLi)) {
            const DWORD err = GetLastError();
            if (outWin32Error) *outWin32Error = err;
            return false;
        }
        if (sizeLi.QuadPart <= 0 || static_cast<uint64_t>(sizeLi.QuadPart) > kMaxLocalBlobBytes ||
            (maxLen != 0 && static_cast<uint64_t>(sizeLi.QuadPart) > maxLen)) {
            if (outWin32Error) *outWin32Error = ERROR_INVALID_DATA;
            return false;
        }
        const auto total = static_cast<size_t>(sizeLi.QuadPart);
        outBytes.resize(total);
        size_t offset = 0;
        while (offset < total) {
            const DWORD toRead = static_cast<DWORD>((std::min<size_t>)(total - offset, 0x400000u));
            DWORD got = 0;
            const BOOL read = ReadFile(reader.get(), outBytes.data() + offset, toRead, &got, nullptr);
            if (!read || got == 0) {
                const DWORD err = read ? ERROR_READ_FAULT : GetLastError();
                outBytes.clear();
                if (outWin32Error) *outWin32Error = err != ERROR_SUCCESS ? err : ERROR_READ_FAULT;
                return false;
            }
            offset += got;
        }
        return true;
    } catch (...) {
        outBytes.clear();
        if (outWin32Error) *outWin32Error = ERROR_NOT_ENOUGH_MEMORY;
        return false;
    }
}

bool ReadLocalSlotBytes(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW,
    size_t maxLen,
    std::vector<uint8_t>& outBytes) noexcept {
    return ReadLocalSlotBytesWithError(localRoot, xuid, canonicalRelW, maxLen, outBytes, nullptr);
}

void DeleteLocalSlotFiles(
    const wchar_t* localRoot,
    uint64_t xuid,
    const wchar_t* canonicalRelW) noexcept {
    if (!localRoot || !localRoot[0] || xuid == 0 || !canonicalRelW) return;
    try {
        const auto dataPath = ResolveLocalSlotDataPath(localRoot, xuid, canonicalRelW);
        std::error_code ec;
        std::filesystem::remove(dataPath, ec);
        std::filesystem::remove(displayFilePath(dataPath), ec);
        auto meta = dataPath;
        meta += L".meta.json";
        std::filesystem::remove(meta, ec);
    } catch (...) {
    }
}

std::vector<LocalSlotMetadataItem> EnumerateLocalSlotMetadata(
    const wchar_t* localRoot,
    uint64_t xuid) noexcept {
    std::vector<LocalSlotMetadataItem> items;
    if (!localRoot || !localRoot[0] || xuid == 0) return items;
    try {
        for (const auto& spec : kCoopSlots) {
            const auto dataPath = ResolveLocalSlotDataPath(localRoot, xuid, spec.relW);
            std::error_code ec;
            const auto sz = std::filesystem::file_size(dataPath, ec);
            if (ec || sz == 0 || sz > kMaxLocalBlobBytes) continue;
            std::string dispUtf8;
            {
                std::ifstream ifs(displayFilePath(dataPath), std::ios::binary);
                if (ifs.good()) {
                    dispUtf8.assign(std::istreambuf_iterator<char>(ifs), std::istreambuf_iterator<char>());
                }
            }
            if (dispUtf8.empty() || dispUtf8.front() != '{') continue;
            const std::wstring dispW = Utf8ToWide(dispUtf8);
            if (dispW.empty()) continue;

            LocalSlotMetadataItem item{};
            item.fullName = std::wstring(kSavePrefixW) + spec.relW;
            item.displayJson = dispW;
            item.sizeBytes = sz;
            WIN32_FILE_ATTRIBUTE_DATA attr{};
            if (GetFileAttributesExW(dataPath.c_str(), GetFileExInfoStandard, &attr)) {
                item.timestampFileTime =
                    (static_cast<uint64_t>(attr.ftLastWriteTime.dwHighDateTime) << 32) |
                    static_cast<uint64_t>(attr.ftLastWriteTime.dwLowDateTime);
            } else {
                const auto ftime = std::filesystem::last_write_time(dataPath, ec);
                if (!ec) {
                    const auto sctp = std::chrono::time_point_cast<std::chrono::seconds>(
                        ftime - std::filesystem::file_time_type::clock::now() + std::chrono::system_clock::now());
                    item.timestampFileTime = UnixSecondsToFileTime(
                        static_cast<uint64_t>(std::max<int64_t>(0, sctp.time_since_epoch().count())));
                }
            }
            items.push_back(std::move(item));
        }
    } catch (...) {
        items.clear();
    }
    return items;
}

void InitializeForgeWString(ForgeWStringAbi& dst, const std::wstring& src) noexcept {
    dst = {};
    if (src.size() < 8) {
        for (size_t i = 0; i < src.size(); ++i) dst.inlineBuf[i] = src[i];
        dst.inlineBuf[src.size()] = L'\0';
        dst.size = src.size();
        dst.capacity = 7;
    } else {
        dst.ptr = src.c_str();
        dst.size = src.size();
        dst.capacity = (std::max<uint64_t>)(8, src.capacity());
    }
}

namespace {
bool initNativeForgeWString(ForgeWStringAbi& dst, const std::wstring& src, NativeAllocUntrackedFn allocFn) noexcept {
    dst = {};
    if (src.size() < 8) {
        for (size_t i = 0; i < src.size(); ++i) dst.inlineBuf[i] = src[i];
        dst.inlineBuf[src.size()] = L'\0';
        dst.size = src.size();
        dst.capacity = 7;
        return true;
    }
    const size_t bytes = (src.size() + 1) * sizeof(wchar_t);
    auto* buf = static_cast<wchar_t*>(allocFn(bytes));
    if (!buf) return false;
    memcpy(buf, src.c_str(), bytes);
    dst.ptr = buf;
    dst.size = src.size();
    dst.capacity = src.size();
    return true;
}

void destroyNativeForgeWString(ForgeWStringAbi& str, NativeFreeUntrackedFn freeFn) noexcept {
    if (str.capacity >= 8 && str.ptr) {
        freeFn(const_cast<wchar_t*>(str.ptr));
    }
    str = {};
    str.capacity = 7;
}
} // namespace

void DestroyNativeMetadataVector(ForgeSaveMetadataVectorAbi& vec, NativeFreeUntrackedFn freeFn) noexcept {
    if (!vec.begin) return;
    if (freeFn) {
        for (auto* it = vec.begin; it != vec.end; ++it) {
            destroyNativeForgeWString(it->etag, freeFn);
            destroyNativeForgeWString(it->displayName, freeFn);
            destroyNativeForgeWString(it->name, freeFn);
        }
        freeFn(vec.begin);
    }
    vec = {};
}

bool BuildNativeMetadataVector(
    const std::vector<LocalSlotMetadataItem>& items,
    NativeAllocUntrackedFn allocFn,
    NativeFreeUntrackedFn freeFn,
    ForgeSaveMetadataVectorAbi& outVec) noexcept {
    outVec = {};
    if (items.empty()) return true;
    if (!allocFn || !freeFn) return false;
    const size_t totalBytes = items.size() * sizeof(ForgeSaveGameMetadataAbi);
    auto* arr = static_cast<ForgeSaveGameMetadataAbi*>(allocFn(totalBytes));
    if (!arr) return false;
    memset(arr, 0, totalBytes);
    for (size_t i = 0; i < items.size(); ++i) {
        arr[i].name.capacity = 7;
        arr[i].displayName.capacity = 7;
        arr[i].etag.capacity = 7;
        arr[i].sizeBytes = items[i].sizeBytes;
        arr[i].timestampFileTime = items[i].timestampFileTime;
        if (!initNativeForgeWString(arr[i].name, items[i].fullName, allocFn) ||
            !initNativeForgeWString(arr[i].displayName, items[i].displayJson, allocFn)) {
            outVec.begin = arr;
            outVec.end = arr + i + 1;
            outVec.capacityEnd = outVec.end;
            DestroyNativeMetadataVector(outVec, freeFn);
            return false;
        }
    }
    outVec.begin = arr;
    outVec.end = arr + items.size();
    outVec.capacityEnd = outVec.end;
    return true;
}

} // namespace asar::storage

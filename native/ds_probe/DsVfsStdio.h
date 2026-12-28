#pragma once
#include "DsVfs.h"
#include "DsProbe.h"
#include <cerrno>
#include <cstdio>
#include <span>

namespace dsprobe::vfs::detail {

struct HookEntry {
    const char* name;
    void* replacement;
    void** original;
};

inline RouteDecision (*routePath)(std::wstring_view, bool) = nullptr;
inline std::wstring (*convertAnsi)(const char*) = nullptr;
inline FILE* (__cdecl* fopenA)(const char*, const char*) = nullptr;
inline FILE* (__cdecl* fopenW)(const wchar_t*, const wchar_t*) = nullptr;
inline errno_t (__cdecl* fopenSafeA)(FILE**, const char*, const char*) = nullptr;
inline errno_t (__cdecl* fopenSafeW)(FILE**, const wchar_t*, const wchar_t*) = nullptr;
inline FILE* (__cdecl* fsopenA)(const char*, const char*, int) = nullptr;
inline FILE* (__cdecl* fsopenW)(const wchar_t*, const wchar_t*, int) = nullptr;
inline errno_t (__cdecl* reopenSafeA)(FILE**, const char*, const char*, FILE*) = nullptr;
inline errno_t (__cdecl* reopenSafeW)(FILE**, const wchar_t*, const wchar_t*, FILE*) = nullptr;
inline errno_t (__cdecl* setCrtErrno)(int) = nullptr;
inline errno_t (__cdecl* getCrtDosErrno)(unsigned long*) = nullptr;

template<class Char>
bool writes(const Char* mode) {
    const std::basic_string_view<Char> text(mode);
    const auto options = text.substr(0, text.find(static_cast<Char>(',')));
    return options.find(static_cast<Char>('w')) != options.npos ||
           options.find(static_cast<Char>('a')) != options.npos ||
           options.find(static_cast<Char>('+')) != options.npos;
}

inline RouteDecision decide(const wchar_t* path, const wchar_t* mode) {
    return path && mode ? routePath(path, writes(mode)) : RouteDecision{};
}

inline RouteDecision decide(const char* path, const char* mode) {
    if (!path || !mode) return {};
    const auto wide = convertAnsi(path);
    return wide.empty() ? RouteDecision{} : routePath(wide, writes(mode));
}

inline errno_t deny(FILE** stream = nullptr) {
    if (stream) *stream = nullptr;
    setCrtErrno(EACCES);
    SetLastError(ERROR_ACCESS_DENIED);
    return EACCES;
}

template<class Result>
Result observeCrtOpen(const RouteDecision& decision, Result result, Result failure, const char* operation) noexcept {
    if (decision.tier == VfsTier::X1Mount && result == failure && getCrtDosErrno) {
        const auto lastError = GetLastError();
        unsigned long win32 = 0;
        if (getCrtDosErrno(&win32) == 0)
            dsprobe::logX1AccessFailure(operation, win32, decision.redirectedPath.c_str());
        SetLastError(lastError);
    }
    return result;
}

inline FILE* __cdecl openAnsi(const char* path, const char* mode) {
    const auto decision = decide(path, mode);
    if (decision.tier == VfsTier::Denied) { deny(); return nullptr; }
    if (decision.tier == VfsTier::PassThrough) return fopenA(path, mode);
    return observeCrtOpen<FILE*>(decision, fopenW(decision.redirectedPath.c_str(), convertAnsi(mode).c_str()), nullptr, "_wfopen");
}

inline FILE* __cdecl openWide(const wchar_t* path, const wchar_t* mode) {
    const auto decision = decide(path, mode);
    if (decision.tier == VfsTier::Denied) { deny(); return nullptr; }
    return observeCrtOpen<FILE*>(decision,
        fopenW(decision.tier == VfsTier::PassThrough ? path : decision.redirectedPath.c_str(), mode), nullptr, "_wfopen");
}

inline errno_t __cdecl openSafeAnsi(FILE** stream, const char* path, const char* mode) {
    const auto decision = decide(path, mode);
    if (decision.tier == VfsTier::Denied) return deny(stream);
    if (decision.tier == VfsTier::PassThrough) return fopenSafeA(stream, path, mode);
    return observeCrtOpen(decision, fopenSafeW(stream, decision.redirectedPath.c_str(), convertAnsi(mode).c_str()), 0, "_wfopen_s");
}

inline errno_t __cdecl openSafeWide(FILE** stream, const wchar_t* path, const wchar_t* mode) {
    const auto decision = decide(path, mode);
    if (decision.tier == VfsTier::Denied) return deny(stream);
    return observeCrtOpen(decision,
        fopenSafeW(stream, decision.tier == VfsTier::PassThrough ? path : decision.redirectedPath.c_str(), mode), 0, "_wfopen_s");
}

inline FILE* __cdecl openSharedAnsi(const char* path, const char* mode, int sharing) {
    const auto decision = decide(path, mode);
    if (decision.tier == VfsTier::Denied) { deny(); return nullptr; }
    if (decision.tier == VfsTier::PassThrough) return fsopenA(path, mode, sharing);
    return observeCrtOpen<FILE*>(decision, fsopenW(decision.redirectedPath.c_str(), convertAnsi(mode).c_str(), sharing), nullptr, "_wfsopen");
}

inline FILE* __cdecl openSharedWide(const wchar_t* path, const wchar_t* mode, int sharing) {
    const auto decision = decide(path, mode);
    if (decision.tier == VfsTier::Denied) { deny(); return nullptr; }
    return observeCrtOpen<FILE*>(decision,
        fsopenW(decision.tier == VfsTier::PassThrough ? path : decision.redirectedPath.c_str(), mode, sharing), nullptr, "_wfsopen");
}

inline errno_t __cdecl reopenAnsi(FILE** stream, const char* path, const char* mode, FILE* previous) {
    const auto decision = decide(path, mode);
    if (decision.tier == VfsTier::Denied) return deny(stream);
    if (decision.tier == VfsTier::PassThrough) return reopenSafeA(stream, path, mode, previous);
    return observeCrtOpen(decision, reopenSafeW(stream, decision.redirectedPath.c_str(), convertAnsi(mode).c_str(), previous), 0, "_wfreopen_s");
}

inline errno_t __cdecl reopenWide(FILE** stream, const wchar_t* path, const wchar_t* mode, FILE* previous) {
    const auto decision = decide(path, mode);
    if (decision.tier == VfsTier::Denied) return deny(stream);
    return observeCrtOpen(decision,
        reopenSafeW(stream, decision.tier == VfsTier::PassThrough ? path : decision.redirectedPath.c_str(), mode, previous), 0, "_wfreopen_s");
}

template<class Function>
void resolve(HMODULE crt, Function& slot, const char* name) {
    slot = reinterpret_cast<Function>(GetProcAddress(crt, name));
}

inline std::span<const HookEntry> stdioHooks(decltype(routePath) route, decltype(convertAnsi) ansi) {
    const auto crt = GetModuleHandleW(L"ucrtbase.dll");
    if (!crt) return {};
    resolve(crt, fopenA, "fopen");
    resolve(crt, fopenW, "_wfopen");
    resolve(crt, fopenSafeA, "fopen_s");
    resolve(crt, fopenSafeW, "_wfopen_s");
    resolve(crt, fsopenA, "_fsopen");
    resolve(crt, fsopenW, "_wfsopen");
    resolve(crt, reopenSafeA, "freopen_s");
    resolve(crt, reopenSafeW, "_wfreopen_s");
    resolve(crt, setCrtErrno, "_set_errno");
    resolve(crt, getCrtDosErrno, "_get_doserrno");
    if (!fopenA || !fopenW || !fopenSafeA || !fopenSafeW || !fsopenA || !fsopenW ||
        !reopenSafeA || !reopenSafeW || !setCrtErrno)
        return {};
    routePath = route;
    convertAnsi = ansi;
    static const HookEntry hooks[] = {
        {"fopen", reinterpret_cast<void*>(&openAnsi), reinterpret_cast<void**>(&fopenA)},
        {"_wfopen", reinterpret_cast<void*>(&openWide), reinterpret_cast<void**>(&fopenW)},
        {"fopen_s", reinterpret_cast<void*>(&openSafeAnsi), reinterpret_cast<void**>(&fopenSafeA)},
        {"_wfopen_s", reinterpret_cast<void*>(&openSafeWide), reinterpret_cast<void**>(&fopenSafeW)},
        {"_fsopen", reinterpret_cast<void*>(&openSharedAnsi), reinterpret_cast<void**>(&fsopenA)},
        {"_wfsopen", reinterpret_cast<void*>(&openSharedWide), reinterpret_cast<void**>(&fsopenW)},
        {"freopen_s", reinterpret_cast<void*>(&reopenAnsi), reinterpret_cast<void**>(&reopenSafeA)},
        {"_wfreopen_s", reinterpret_cast<void*>(&reopenWide), reinterpret_cast<void**>(&reopenSafeW)},
    };
    return hooks;
}

} // namespace dsprobe::vfs::detail

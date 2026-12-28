#pragma once
#include <windows.h>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <stdexcept>
#include <string>
#include <vector>

namespace fs = std::filesystem;
struct Handle {
    HANDLE value = nullptr;
    explicit Handle(HANDLE v = nullptr) : value(v) {}
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    Handle(const Handle&) = delete; Handle& operator=(const Handle&) = delete;
    operator HANDLE() const { return value; }
};
inline void require(bool ok, const char* message) { if (!ok) throw std::runtime_error(std::string(message) + " (Windows " + std::to_string(GetLastError()) + ")"); }
inline fs::path self() { wchar_t path[32768]; auto n = GetModuleFileNameW(nullptr, path, 32768); require(n && n < 32768, "Executable path"); return path; }
inline std::wstring quote(const std::wstring& value) {
    std::wstring result = L"\""; size_t slashes = 0;
    for (auto c : value) { if (c == L'\\') { ++slashes; continue; }
        result.append(c == L'"' ? slashes * 2 + 1 : slashes, L'\\'); slashes = 0; result += c; }
    result.append(slashes * 2, L'\\'); return result + L"\"";
}
inline HANDLE spawn(const fs::path& exe, const std::vector<std::wstring>& args, DWORD* pid = nullptr) {
    auto command = quote(exe.wstring()); for (const auto& arg : args) command += L" " + quote(arg);
    STARTUPINFOW startup{}; startup.cb = sizeof(startup); PROCESS_INFORMATION process{};
    require(CreateProcessW(exe.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &process) != 0, "Start child");
    CloseHandle(process.hThread); if (pid) *pid = process.dwProcessId; return process.hProcess;
}
inline uint64_t created(HANDLE process) {
    FILETIME c, e, k, u; require(GetProcessTimes(process, &c, &e, &k, &u) != 0, "Process identity");
    return (static_cast<uint64_t>(c.dwHighDateTime) << 32) | c.dwLowDateTime;
}
inline std::wstring environment(const wchar_t* name) {
    wchar_t value[32768]; auto count = GetEnvironmentVariableW(name, value, 32768);
    return count && count < 32768 ? std::wstring(value, count) : L"";
}
inline std::string utf8(const std::wstring& text) {
    const auto size = WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    std::string result(size, 0); WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), result.data(), size, nullptr, nullptr); return result;
}
inline std::string json(const std::string& text) {
    std::string result = "\"";
    for (unsigned char c : text) { if (c == '"' || c == '\\') { result += '\\'; result += static_cast<char>(c); }
        else if (c < 32) { char escaped[7]; sprintf_s(escaped, "\\u%04x", c); result += escaped; } else result += static_cast<char>(c); }
    return result + "\"";
}
inline bool guid(const std::wstring& value) { return value.size() == 32 && value.find_first_not_of(L"0123456789abcdefABCDEF") == std::wstring::npos; }
inline uint64_t utc() { FILETIME ft; GetSystemTimeAsFileTime(&ft); return (static_cast<uint64_t>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime; }
inline void trace(const fs::path& output, DWORD pid, const char* event, const std::string& details, DWORD code = 0) {
    std::ofstream file(output / (L"injector-" + std::to_wstring(pid) + L".jsonl"), std::ios::app);
    file << "{\"schemaVersion\":1,\"sessionId\":" << json(utf8(environment(L"ASAR_SESSION_ID")))
        << ",\"operationId\":" << json(utf8(environment(L"ASAR_OPERATION_ID"))) << ",\"utcFileTime\":" << utc()
        << ",\"component\":\"injector\",\"targetPid\":" << pid << ",\"eventId\":" << json(event)
        << ",\"code\":" << code << ",\"details\":" << json(details) << "}\n";
}

struct RemoteDsInitResult {
    bool ok{};
    std::string stage;
    DWORD errorCode{};
    uintptr_t probeBase{};
    DWORD earlyInitResult{MAXDWORD};
    std::string attachPath;
};

int ActivateForge(const wchar_t* appId);
int ActivateLocalDs(const wchar_t* aumid, const wchar_t* session, const wchar_t* appArgs, bool handoffAck = false);
int PrepareDsSession(const wchar_t* session, DWORD pid, DWORD tid);
int InitLocalDsWin32(int argc, wchar_t** argv);
int InspectForgeExecution(bool resume);
int ReleaseForgeDebugging();
int ReleaseLocalDsDebugging();
int injectProbe(wchar_t** argv);
int collectGame(wchar_t** argv);
int selfTestGame(const fs::path& output, const std::wstring& session, bool exitMode);

bool LoadAndInitializeDsProbe(
    HANDLE process,
    DWORD pid,
    uint64_t expectedCreation,
    const fs::path& probeDll,
    const fs::path& vfsCfg,
    const fs::path* expectedExePath,
    const wchar_t* expectedPackageFullName,
    const char* attachPath,
    RemoteDsInitResult* out) noexcept;
uintptr_t localExportRva(const fs::path& dll, const char* entry) noexcept;
uintptr_t ensureModule(HANDLE process, DWORD pid, const fs::path& dll, const std::string& entry);
DWORD remoteCall(HANDLE process, uintptr_t function, const void* bytes, size_t length,
    std::vector<unsigned char>* response = nullptr, DWORD timeoutMs = 10000);
HANDLE ensureDiagnostics(HANDLE process, DWORD pid, uint64_t creation,
    const fs::path& dll, const fs::path& root, const fs::path& output);

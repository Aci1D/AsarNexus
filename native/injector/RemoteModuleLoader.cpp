#include "Injector.h"
#include "AbiContracts.h"
#include "ForgeImageProfile.h"
#include "ForgeProbeModulePolicy.h"
#include "RemoteCallPlmGuard.h"
#include <appmodel.h>
#include <array>
#include <iostream>
#include <psapi.h>

struct RemoteModule { uintptr_t base; fs::path path; };
static bool isTransientModuleInventoryError(DWORD error) noexcept {
    return error == ERROR_PARTIAL_COPY || error == ERROR_BAD_LENGTH || error == ERROR_INVALID_HANDLE;
}

static std::wstring canonicalCompareKey(const fs::path& p) {
    std::error_code ec;
    auto norm = p.lexically_normal().wstring();
    wchar_t full[32768]{};
    const DWORD len = GetFullPathNameW(norm.c_str(), 32768, full, nullptr);
    if (len > 0 && len < 32768) norm.assign(full, len);
    while (norm.size() > 3 && (norm.back() == L'\\' || norm.back() == L'/')) norm.pop_back();
    (void)ec;
    return norm;
}

static uintptr_t findRemoteModuleExact(HANDLE process, const fs::path& expectedPath, DWORD* outErr = nullptr, DWORD* outCount = nullptr) {
    const auto targetKey = canonicalCompareKey(expectedPath);
    for (unsigned attempt = 0; attempt < 25; ++attempt) {
        std::vector<HMODULE> modules(4096);
        DWORD needed = 0;
        if (!EnumProcessModulesEx(process, modules.data(), static_cast<DWORD>(modules.size() * sizeof(HMODULE)), &needed, LIST_MODULES_ALL)) {
            const DWORD err = GetLastError();
            if (outErr) *outErr = err;
            if (outCount) *outCount = 0;
            if (isTransientModuleInventoryError(err) || err == ERROR_MOD_NOT_FOUND || err == ERROR_GEN_FAILURE) {
                Sleep(25);
                continue;
            }
            return 0;
        }
        const size_t count = (needed <= modules.size() * sizeof(HMODULE)) ? (needed / sizeof(HMODULE)) : modules.size();
        if (outCount) *outCount = static_cast<DWORD>(count);
        if (outErr) *outErr = ERROR_SUCCESS;
        bool retry = false;
        for (size_t i = 0; i < count; ++i) {
            wchar_t path[32768]{};
            const DWORD len = GetModuleFileNameExW(process, modules[i], path, 32768);
            if (!len) {
                const DWORD err = GetLastError();
                if (outErr) *outErr = err;
                if (isTransientModuleInventoryError(err) || err == ERROR_MOD_NOT_FOUND) {
                    retry = true;
                    break;
                }
                continue;
            }
            const auto loadedKey = canonicalCompareKey(fs::path(std::wstring(path, len)));
            if (_wcsicmp(loadedKey.c_str(), targetKey.c_str()) == 0) {
                return reinterpret_cast<uintptr_t>(modules[i]);
            }
        }
        if (retry || count == 0) {
            Sleep(25);
            continue;
        }
        return 0;
    }
    return 0;
}

static bool tryCallRemoteStringTimeoutSafe(HANDLE process, uintptr_t fnAddress, const std::wstring& arg, DWORD timeoutMs, DWORD* exitCode, DWORD* lastError) noexcept {
    const SIZE_T bytes = (arg.size() + 1) * sizeof(wchar_t);
    void* remote = VirtualAllocEx(process, nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!remote) {
        *lastError = GetLastError();
        return false;
    }
    SIZE_T written{};
    if (!WriteProcessMemory(process, remote, arg.c_str(), bytes, &written) || written != bytes) {
        *lastError = GetLastError();
        VirtualFreeEx(process, remote, 0, MEM_RELEASE);
        return false;
    }
    HANDLE rt = CreateRemoteThread(process, nullptr, 0, reinterpret_cast<LPTHREAD_START_ROUTINE>(fnAddress), remote, 0, nullptr);
    if (!rt) {
        *lastError = GetLastError();
        VirtualFreeEx(process, remote, 0, MEM_RELEASE);
        return false;
    }
    const DWORD wait = WaitForSingleObject(rt, timeoutMs);
    DWORD code = MAXDWORD;
    bool ok = false;
    if (wait == WAIT_OBJECT_0 && GetExitCodeThread(rt, &code)) {
        *exitCode = code;
        *lastError = ERROR_SUCCESS;
        ok = true;
    } else {
        *lastError = (wait == WAIT_TIMEOUT) ? ERROR_TIMEOUT : GetLastError();
    }
    CloseHandle(rt);
    // On WAIT_TIMEOUT, never VirtualFreeEx memory that the live remote thread may still dereference.
    if (wait == WAIT_OBJECT_0) {
        VirtualFreeEx(process, remote, 0, MEM_RELEASE);
    }
    return ok;
}

static bool bootstrapSuspendedProcessLdr(HANDLE process, DWORD* outErr) noexcept {
    std::vector<HMODULE> probe(64);
    DWORD needed = 0;
    if (EnumProcessModulesEx(process, probe.data(), static_cast<DWORD>(probe.size() * sizeof(HMODULE)), &needed, LIST_MODULES_ALL) && needed > 0) {
        return true;
    }

    const HMODULE localNtdll = GetModuleHandleW(L"ntdll.dll");
    const auto localExit = localNtdll ? reinterpret_cast<uintptr_t>(GetProcAddress(localNtdll, "RtlExitUserThread")) : 0;
    if (!localNtdll || !localExit || localExit <= reinterpret_cast<uintptr_t>(localNtdll)) {
        *outErr = ERROR_PROC_NOT_FOUND;
        return false;
    }
    const uintptr_t exitRva = localExit - reinterpret_cast<uintptr_t>(localNtdll);

    uintptr_t remoteNtdllBase = 0;
    uintptr_t addr = 0;
    MEMORY_BASIC_INFORMATION mbi{};
    while (VirtualQueryEx(process, reinterpret_cast<LPCVOID>(addr), &mbi, sizeof(mbi)) == sizeof(mbi)) {
        if (mbi.State == MEM_COMMIT && mbi.Type == MEM_IMAGE && mbi.AllocationBase == mbi.BaseAddress) {
            wchar_t mapped[32768]{};
            const DWORD mlen = K32GetMappedFileNameW(process, mbi.AllocationBase, mapped, 32768);
            if (mlen > 0 && mlen < 32768) {
                const auto name = fs::path(std::wstring(mapped, mlen)).filename().wstring();
                if (_wcsicmp(name.c_str(), L"ntdll.dll") == 0) {
                    remoteNtdllBase = reinterpret_cast<uintptr_t>(mbi.AllocationBase);
                    break;
                }
            }
        }
        const uintptr_t next = reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
        if (next <= addr) break;
        addr = next;
    }

    if (!remoteNtdllBase) {
        *outErr = ERROR_MOD_NOT_FOUND;
        return false;
    }

    std::array<unsigned char, 4096> header{};
    SIZE_T hdrRead = 0;
    if (!ReadProcessMemory(process, reinterpret_cast<LPCVOID>(remoteNtdllBase), header.data(), header.size(), &hdrRead) ||
        hdrRead < sizeof(IMAGE_DOS_HEADER)) {
        *outErr = GetLastError() ? GetLastError() : ERROR_PARTIAL_COPY;
        return false;
    }
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(header.data());
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0x40 ||
        static_cast<size_t>(dos->e_lfanew) + sizeof(IMAGE_NT_HEADERS64) > hdrRead) {
        *outErr = ERROR_BAD_EXE_FORMAT;
        return false;
    }
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(header.data() + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 ||
        exitRva >= nt->OptionalHeader.SizeOfImage) {
        *outErr = ERROR_BAD_EXE_FORMAT;
        return false;
    }

    HANDLE rt = CreateRemoteThread(
        process, nullptr, 0,
        reinterpret_cast<LPTHREAD_START_ROUTINE>(remoteNtdllBase + exitRva),
        nullptr, 0, nullptr);
    if (!rt) {
        *outErr = GetLastError();
        return false;
    }
    const DWORD wait = WaitForSingleObject(rt, 5000);
    CloseHandle(rt);
    if (wait != WAIT_OBJECT_0) {
        *outErr = (wait == WAIT_TIMEOUT) ? ERROR_TIMEOUT : GetLastError();
        return false;
    }

    DWORD exitCode = 0;
    if (!GetExitCodeProcess(process, &exitCode) || exitCode != STILL_ACTIVE) {
        *outErr = ERROR_PROCESS_ABORTED;
        return false;
    }
    return true;
}
static std::vector<RemoteModule> inventory(HANDLE process) {
    DWORD transient{};
    for (unsigned attempt = 0; attempt < 25; ++attempt) {
        std::vector<HMODULE> modules(4096); DWORD needed{};
        if (!EnumProcessModulesEx(process, modules.data(), static_cast<DWORD>(modules.size() * sizeof(HMODULE)), &needed, LIST_MODULES_ALL)) {
            const DWORD err = GetLastError();
            if (isTransientModuleInventoryError(err)) {
                transient = err;
                Sleep(40);
                continue;
            }
            SetLastError(err);
            require(false, "Module inventory");
        }
        require(needed <= modules.size() * sizeof(HMODULE) && needed % sizeof(HMODULE) == 0, "Module inventory");
        std::vector<RemoteModule> result; bool changed = false;
        for (size_t i = 0; i < needed / sizeof(HMODULE); ++i) {
            wchar_t path[32768]{}; const auto length = GetModuleFileNameExW(process, modules[i], path, 32768);
            if (!length) {
                transient = GetLastError();
                if (isTransientModuleInventoryError(transient) || transient == ERROR_MOD_NOT_FOUND) { changed = true; break; }
            }
            require(length > 0 && length < 32767, "Module path unavailable or truncated");
            result.push_back({ reinterpret_cast<uintptr_t>(modules[i]), fs::path(std::wstring(path, length)) });
        }
        if (!changed) return result;
        // The Windows loader can unload or still be mapping modules during startup.
        // Retry the complete snapshot; never accept a partially verified inventory.
        Sleep(40);
    }
    SetLastError(transient); require(false, "Module inventory kept changing"); return {};
}
static uintptr_t module(DWORD pid, const fs::path& path) {
    Handle process(OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, FALSE, pid));
    require(process.value != nullptr, "Open module inventory");
    for (const auto& entry : inventory(process))
        if (_wcsicmp(entry.path.c_str(), path.c_str()) == 0) return entry.base;
    throw std::runtime_error("Expected module was not loaded.");
}
DWORD remoteCall(HANDLE process, uintptr_t function, const void* bytes, size_t length,
    std::vector<unsigned char>* response, DWORD timeoutMs) {
    auto remote = VirtualAllocEx(process, nullptr, length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    require(remote != nullptr, "Allocate request"); bool freeMemory = true;
    try {
        SIZE_T written{}; require(WriteProcessMemory(process, remote, bytes, length, &written) && written == length, "Write request");
        Handle thread(CreateRemoteThread(process, nullptr, 0, reinterpret_cast<LPTHREAD_START_ROUTINE>(function), remote, 0, nullptr));
        require(thread.value != nullptr, "Start module call"); freeMemory = false;
        require(WaitForSingleObject(thread, timeoutMs) == WAIT_OBJECT_0, "INJECTOR_UNCERTAIN: remote call timed out");
        freeMemory = true; DWORD code{}; require(GetExitCodeThread(thread, &code) != 0, "Read call status");
        if (response) {
            response->resize(length); SIZE_T read{};
            require(ReadProcessMemory(process, remote, response->data(), length, &read) && read == length, "Read module response");
        }
        VirtualFreeEx(process, remote, 0, MEM_RELEASE); return code;
    } catch (...) { if (freeMemory) VirtualFreeEx(process, remote, 0, MEM_RELEASE); throw; }
}
static DWORD invokeRemoteCallThunk(HANDLE process, uintptr_t function, const void* bytes, size_t length, std::vector<unsigned char>* response, void*) {
    // AsarStartProbePipe may wait 15 seconds and needs time to return its error.
    return remoteCall(process, function, bytes, length, response, 17000);
}
static DWORD guardedRemoteCall(HANDLE process, uintptr_t function, const void* bytes, size_t length, std::vector<unsigned char>* response, const wchar_t* packageFullName) {
    return asar::GuardedRemoteCall(process, function, bytes, length, response, packageFullName, &asar::DefaultComPlmOps(), &invokeRemoteCallThunk, nullptr);
}
static std::wstring packageOf(HANDLE process) {
    wchar_t text[1024]; UINT32 length = 1024;
    require(GetPackageFullName(process, &length, text) == ERROR_SUCCESS, "Target package identity"); return text;
}
static void verifyGame(HANDLE process, DWORD pid, uint64_t creation, const std::wstring& package) {
    require(created(process) == creation && packageOf(process) == package, "INJECTOR_TARGET_CHANGED");
    require(asar::MatchesPackageFamily(package.c_str(), asar::kForgePackageFamily), "INJECTOR_PACKAGE_UNSUPPORTED");
    USHORT machine{}, native{}; DWORD targetSession{}, ownSession{};
    require(IsWow64Process2(process, &machine, &native) && machine == IMAGE_FILE_MACHINE_UNKNOWN && native == IMAGE_FILE_MACHINE_AMD64, "Target x64 identity");
    require(ProcessIdToSessionId(pid, &targetSession) && ProcessIdToSessionId(GetCurrentProcessId(), &ownSession) && targetSession == ownSession, "Target Windows session");
}
uintptr_t localExportRva(const fs::path& dll, const char* entry) noexcept {
    const auto local = LoadLibraryExW(dll.c_str(), nullptr, DONT_RESOLVE_DLL_REFERENCES);
    if (!local) return 0;
    IMAGE_NT_HEADERS64 headers{};
    uintptr_t offset{};
    if (asar::profiles::ReadAmd64Pe(local, headers)) {
        const auto address = reinterpret_cast<uintptr_t>(GetProcAddress(local, entry));
        const auto base = reinterpret_cast<uintptr_t>(local);
        if (address > base && address - base < headers.OptionalHeader.SizeOfImage)
            offset = address - base;
    }
    FreeLibrary(local);
    return offset;
}

uintptr_t ensureModule(HANDLE process, DWORD pid, const fs::path& dll, const std::string& entry) {
    require(dll.is_absolute(), "Expected an absolute module path");
    const auto offset = localExportRva(dll, entry.c_str());
    require(offset != 0, "INJECTOR_EXPORT_INVALID");
    const auto fileName = dll.filename().wstring();
    const bool forgeProbe = asar::IsForgeProbeModule(fileName);
    const auto expectedPath = canonicalCompareKey(dll);
    uintptr_t base = 0;
    for (const auto& item : inventory(process)) {
        const auto loadedName = item.path.filename().wstring();
        if (forgeProbe) {
            if (!asar::IsForgeProbeModule(loadedName)) continue;
            const auto match = asar::MatchForgeProbeModule(loadedName, canonicalCompareKey(item.path), expectedPath);
            if (match == asar::ForgeProbeModuleMatch::RestartRequired) return 0;
            base = item.base;
            continue;
        }
        if (!asar::SameModuleName(loadedName, fileName)) continue;
        require(_wcsicmp(item.path.c_str(), dll.c_str()) == 0, "INJECTOR_MODULE_VERSION_CHANGED: restart target");
        base = item.base;
    }
    if (!base) {
        auto loader = GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "LoadLibraryW"); HMODULE owner{};
        require(loader && GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCWSTR>(loader), &owner), "Loader owner");
        wchar_t path[32768]; require(GetModuleFileNameW(owner, path, 32768) != 0, "Loader path");
        auto remote = module(pid, path) + reinterpret_cast<uintptr_t>(loader) - reinterpret_cast<uintptr_t>(owner);
        remoteCall(process, remote, dll.c_str(), (dll.wstring().size() + 1) * sizeof(wchar_t)); base = module(pid, dll);
    }
    return base + offset;
}
int injectProbe(wchar_t** argv) {
    const auto pid = std::stoul(argv[2]); const auto creation = std::stoull(argv[3]);
    const std::wstring package(argv[4]), pipeName(argv[10]);
    const fs::path dll(argv[5]), diagnosticDll(argv[7]), telemetryRoot(argv[9]);
    require(asar::IsForgeProbeModule(dll.filename().wstring()), "INJECTOR_MODULE_UNSUPPORTED");
    const auto expectedPipe = L"\\\\.\\pipe\\asarnexus-probe-" + std::to_wstring(pid) + L"-" + std::to_wstring(creation);
    require(pipeName == expectedPipe && pipeName.size() < kProbePipeNameMaxChars, "INJECTOR_PIPE_NAME_INVALID");
    require(diagnosticDll.filename() == L"AsarNexus.Diagnostics.dll" && diagnosticDll.parent_path() == dll.parent_path() &&
        telemetryRoot.parent_path() == dll.parent_path() && telemetryRoot.filename() == L"telemetry", "DIAG_PATH_INVALID");
    const auto session = environment(L"ASAR_SESSION_ID"); const fs::path output(environment(L"ASAR_DIAGNOSTICS_ROOT"));
    require(guid(session) && fs::is_directory(output), "Missing preparation diagnostic context");
    Handle process(OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_READ |
        PROCESS_VM_WRITE | PROCESS_VM_OPERATION | SYNCHRONIZE, FALSE, pid));
    require(process.value != nullptr, "INJECTOR_OPEN_PROCESS_FAILED"); verifyGame(process, pid, creation, package);
    struct TransientForgePlmGuard {
        bool acquired{};
        ~TransientForgePlmGuard() {
            if (acquired) (void)asar::ReleaseForgePackageDebuggingIdempotent();
        }
    } transientPlmGuard{};
    if (asar::MatchesPackageFamily(package.c_str(), asar::kForgePackageFamily)) {
        asar::ForgeExecutionSnapshot initialExec{};
        const auto resumeStatus = asar::EnsureForgeExecutionRunning(true, 3000, &initialExec);
        transientPlmGuard.acquired = initialExec.exemptionAcquired;
        if (resumeStatus != ERROR_SUCCESS)
            throw std::runtime_error("CONVERSION_FORGE_SUSPENDED: Windows " + std::to_string(resumeStatus));
    }
    const auto startPipeFn = ensureModule(process, pid, dll, "AsarStartProbePipe");
    if (!startPipeFn) {
        trace(output, pid, "probe.restart-required", utf8(dll.filename().wstring()), ERROR_REVISION_MISMATCH);
        std::cout << "{\"status\":\"error\",\"code\":\"FORGE_PROBE_RESTART_REQUIRED\"}\n";
        return 1;
    }
    trace(output, pid, "probe.loaded", utf8(dll.filename().wstring()));
    Handle collector(ensureDiagnostics(process, pid, creation, diagnosticDll, telemetryRoot, output));
    ProbePipeInit init{}; init.size = sizeof(init); init.version = kProbePipeInitVersion;
    wcscpy_s(init.pipeName, pipeName.c_str());
    const auto code = guardedRemoteCall(process, startPipeFn, &init, sizeof(init), nullptr, package.c_str());
    trace(output, pid, "probe.pipe-started", utf8(pipeName), code);
    if (code != ERROR_SUCCESS)
        throw std::runtime_error("INJECTOR_PROBE_PIPE_START_FAILED (Windows " + std::to_string(code) + ")");
    std::cout << "{\"pid\":" << pid << ",\"creation\":" << creation
        << ",\"pipe\":" << json(utf8(pipeName)) << ",\"status\":\"ready\"}\n";
    std::cout.flush();
    return 0;
}

bool LoadAndInitializeDsProbe(
    HANDLE process,
    DWORD pid,
    uint64_t expectedCreation,
    const fs::path& probeDll,
    const fs::path& vfsCfg,
    const fs::path* expectedExePath,
    const wchar_t* expectedPackageFullName,
    const char* attachPath,
    RemoteDsInitResult* out) noexcept {
    if (!out) return false;
    *out = {};
    out->attachPath = (attachPath && attachPath[0]) ? attachPath : "unknown";
    out->stage = "verify-target";

    if (!process || !pid || expectedCreation == 0 || !probeDll.is_absolute() || !vfsCfg.is_absolute()) {
        out->errorCode = ERROR_INVALID_PARAMETER;
        return false;
    }

    try {
        if (!fs::is_regular_file(probeDll) || !fs::is_regular_file(vfsCfg)) {
            out->errorCode = ERROR_FILE_NOT_FOUND;
            return false;
        }

        FILETIME c{}, e{}, k{}, u{};
        if (!GetProcessTimes(process, &c, &e, &k, &u)) {
            out->errorCode = GetLastError() ? GetLastError() : ERROR_INVALID_HANDLE;
            return false;
        }
        const uint64_t actualCreation = (static_cast<uint64_t>(c.dwHighDateTime) << 32) | c.dwLowDateTime;
        if (actualCreation != expectedCreation) {
            out->errorCode = ERROR_INVALID_PARAMETER;
            return false;
        }

        USHORT machine{}, native{};
        DWORD targetSession{}, ownSession{};
        if (!IsWow64Process2(process, &machine, &native) ||
            machine != IMAGE_FILE_MACHINE_UNKNOWN ||
            native != IMAGE_FILE_MACHINE_AMD64 ||
            !ProcessIdToSessionId(pid, &targetSession) ||
            !ProcessIdToSessionId(GetCurrentProcessId(), &ownSession) ||
            targetSession != ownSession) {
            out->errorCode = ERROR_ACCESS_DENIED;
            return false;
        }

        if (expectedExePath && !expectedExePath->empty()) {
            wchar_t actualExe[32768]{};
            DWORD exeLen = 32768;
            if (!QueryFullProcessImageNameW(process, 0, actualExe, &exeLen) || exeLen == 0) {
                out->errorCode = GetLastError() ? GetLastError() : ERROR_ACCESS_DENIED;
                return false;
            }
            const auto actualKey = canonicalCompareKey(fs::path(std::wstring(actualExe, exeLen)));
            const auto expectKey = canonicalCompareKey(*expectedExePath);
            if (_wcsicmp(actualKey.c_str(), expectKey.c_str()) != 0) {
                out->errorCode = ERROR_EXE_MACHINE_TYPE_MISMATCH;
                return false;
            }
        }

        if (expectedPackageFullName && expectedPackageFullName[0]) {
            wchar_t pkg[1024]{};
            UINT32 pkgLen = 1024;
            if (GetPackageFullName(process, &pkgLen, pkg) != ERROR_SUCCESS ||
                _wcsicmp(pkg, expectedPackageFullName) != 0) {
                out->errorCode = ERROR_ACCESS_DENIED;
                return false;
            }
        }

        out->stage = "bootstrap-ldr";
        DWORD ldrErr = 0;
        if (!bootstrapSuspendedProcessLdr(process, &ldrErr)) {
            out->errorCode = ldrErr ? ldrErr : ERROR_DLL_INIT_FAILED;
            return false;
        }

        out->stage = "export-rva";
        const auto earlyRva = localExportRva(probeDll, "AsarLocalDsInitializeEarly");
        if (!earlyRva) {
            out->errorCode = ERROR_INVALID_FUNCTION;
            return false;
        }

        out->stage = "kernel32-lookup";
        const HMODULE kernel = GetModuleHandleW(L"kernel32.dll");
        const auto loader = reinterpret_cast<uintptr_t>(kernel ? GetProcAddress(kernel, "LoadLibraryW") : nullptr);
        HMODULE owner = nullptr;
        wchar_t ownerPath[32768]{};
        if (!loader ||
            !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(loader), &owner) ||
            GetModuleFileNameW(owner, ownerPath, 32768) == 0) {
            out->errorCode = ERROR_PROC_NOT_FOUND;
            return false;
        }

        DWORD kErr = 0, kCount = 0;
        const uintptr_t remoteKernel = findRemoteModuleExact(process, ownerPath, &kErr, &kCount);
        if (!remoteKernel) {
            out->errorCode = kErr ? kErr : ERROR_MOD_NOT_FOUND;
            return false;
        }
        const uintptr_t remoteLoader = remoteKernel + (loader - reinterpret_cast<uintptr_t>(owner));

        out->stage = "load-probe";
        DWORD loadExit = 0, loadErr = 0;
        if (!tryCallRemoteStringTimeoutSafe(process, remoteLoader, probeDll.wstring(), 15000, &loadExit, &loadErr)) {
            out->errorCode = loadErr ? loadErr : ERROR_MOD_NOT_FOUND;
            return false;
        }

        DWORD pErr = 0, pCount = 0;
        const uintptr_t probeBase = findRemoteModuleExact(process, probeDll, &pErr, &pCount);
        if (!probeBase) {
            out->errorCode = (loadExit == 0) ? ERROR_MOD_NOT_FOUND : (pErr ? pErr : ERROR_PARTIAL_COPY);
            return false;
        }
        out->probeBase = probeBase;

        out->stage = "early-init";
        DWORD initExit = MAXDWORD, callErr = 0;
        if (!tryCallRemoteStringTimeoutSafe(process, probeBase + earlyRva, vfsCfg.wstring(), 10000, &initExit, &callErr)) {
            out->errorCode = callErr ? callErr : ERROR_GEN_FAILURE;
            return false;
        }
        out->earlyInitResult = initExit;
        if (initExit != 0) {
            out->errorCode = initExit;
            return false;
        }

        out->ok = true;
        out->stage = "ready";
        out->errorCode = 0;
        return true;
    } catch (...) {
        out->errorCode = ERROR_GEN_FAILURE;
        return false;
    }
}

int InitLocalDsWin32(int argc, wchar_t** argv) {
    RemoteDsInitResult res{};
    res.attachPath = "win32-suspended-early-init";
    res.stage = "arguments";
    DWORD pid = 0;
    uint64_t creation = 0;
    if (argc != 7) {
        res.errorCode = ERROR_INVALID_PARAMETER;
    } else {
        try {
            pid = std::stoul(argv[2]);
            creation = std::stoull(argv[3]);
            const fs::path probeDll(argv[4]);
            const fs::path vfsCfg(argv[5]);
            const fs::path expectedExe(argv[6]);
            res.stage = "open-process";
            Handle process(OpenProcess(
                PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_READ |
                PROCESS_VM_WRITE | PROCESS_VM_OPERATION | SYNCHRONIZE,
                FALSE, pid));
            if (!process.value) {
                res.errorCode = GetLastError() ? GetLastError() : ERROR_ACCESS_DENIED;
            } else {
                (void)LoadAndInitializeDsProbe(
                    process, pid, creation, probeDll, vfsCfg, &expectedExe, nullptr,
                    "win32-suspended-early-init", &res);
            }
        } catch (...) {
            res.errorCode = ERROR_INVALID_PARAMETER;
        }
    }

    char baseBuf[32]{};
    sprintf_s(baseBuf, "0x%llx", static_cast<unsigned long long>(res.probeBase));
    std::cout << "{\"kind\":\"localds.win32.init\""
              << ",\"ok\":" << (res.ok ? "true" : "false")
              << ",\"pid\":" << pid
              << ",\"creation\":" << creation
              << ",\"stage\":" << json(res.stage)
              << ",\"errorCode\":" << res.errorCode
              << ",\"earlyInitResult\":" << res.earlyInitResult
              << ",\"probeBase\":" << json(baseBuf)
              << ",\"attachPath\":" << json(res.attachPath) << "}\n";
    std::cout.flush();
    return res.ok ? 0 : 1;
}

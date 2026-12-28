#include "Injector.h"
#include "Telemetry.h"
#include <dbghelp.h>
#include <iostream>
#include <utility>

struct FileTelemetry {
    Handle file, mapping;
    asar::Shared* data = nullptr;
    FileTelemetry(const fs::path& path, bool create) : file(CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE,
        FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, create ? CREATE_NEW : OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr)), mapping(nullptr) {
        require(file.value != INVALID_HANDLE_VALUE, "Open package telemetry file");
        if (!create) {
            LARGE_INTEGER bytes{};
            require(GetFileSizeEx(file, &bytes) && bytes.QuadPart == sizeof(asar::Shared), "DIAG_ABI_CHANGED: restart Forge");
        }
        mapping.value = CreateFileMappingW(file, nullptr, PAGE_READWRITE, 0, sizeof(asar::Shared), nullptr);
        require(file.value != INVALID_HANDLE_VALUE && mapping.value, "Open package telemetry file");
        data = static_cast<asar::Shared*>(MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(asar::Shared)));
        require(data != nullptr, "Map package telemetry");
    }
    ~FileTelemetry() { if (data) UnmapViewOfFile(data); }
};
// Copy only bounded, regular diagnostic artifacts for this exact telemetry identity.
// The collector owns the session directory; the AppContainer writes solely in telemetry.
static void mirrorRender(const fs::path& mapPath, const fs::path& output, DWORD pid, uint64_t& copied) {
    const auto journal = fs::path(mapPath.wstring() + L".render.jsonl");
    const auto destination = output / (L"render-" + std::to_wstring(pid) + L".jsonl");
    Handle source(CreateFileW(journal.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
    if (source.value == INVALID_HANDLE_VALUE) return;
    FILE_ATTRIBUTE_TAG_INFO attributes{};
    LARGE_INTEGER size{};
    if (!GetFileInformationByHandleEx(source, FileAttributeTagInfo, &attributes, sizeof(attributes)) ||
        (attributes.FileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) ||
        GetFileType(source) != FILE_TYPE_DISK || !GetFileSizeEx(source, &size) ||
        size.QuadPart <= 0 || size.QuadPart > 16ll * 1024 * 1024 ||
        copied == static_cast<uint64_t>(size.QuadPart)) return;

    std::vector<unsigned char> bytes(static_cast<size_t>(size.QuadPart));
    DWORD read{};
    if (!ReadFile(source, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr) ||
        read != bytes.size() || bytes.back() != '\n') return;
    const auto pending = destination.wstring() + L".pending";
    {
        Handle file(CreateFileW(pending.c_str(), GENERIC_WRITE, 0, nullptr,
            CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
        DWORD written{};
        if (file.value == INVALID_HANDLE_VALUE ||
            !WriteFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr) ||
            written != bytes.size() || !FlushFileBuffers(file)) return;
    }
    if (MoveFileExW(pending.c_str(), destination.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        copied = static_cast<uint64_t>(size.QuadPart);
}

int collectGame(wchar_t** argv) {
    const fs::path mapPath(argv[2]), output(argv[5]); const DWORD pid = std::stoul(argv[3]); const auto creation = std::stoull(argv[4]);
    const std::wstring session(argv[6]); require(guid(session), "Collector session");
    require(mapPath.filename() == std::to_wstring(pid) + L"-" + std::to_wstring(creation) + L".map" && mapPath.parent_path().filename() == L"telemetry", "Collector telemetry path");
    Handle process(OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | SYNCHRONIZE, FALSE, pid));
    require(process.value && created(process) == creation, "Collector target identity");
    FileTelemetry memory(mapPath, false); auto data = memory.data;
    require(data->magic == asar::Magic && data->abi == asar::Abi && data->targetPid == pid && data->creation == creation, "Telemetry identity");
    const auto fileName = output / (L"game-" + std::to_wstring(pid) + L".jsonl");
    auto write = [&](const std::string& text) {
        if (fs::exists(fileName) && fs::file_size(fileName) > 16 * 1024 * 1024) {
            const auto previous = fs::path(fileName.wstring() + L".previous");
            require(MoveFileExW(fileName.c_str(), previous.c_str(), MOVEFILE_REPLACE_EXISTING) != 0, "Rotate game trace");
        }
        std::ofstream stream(fileName, std::ios::app); stream << text << '\n'; require(stream.good(), "Write game trace");
    };
    const auto prefix = "{\"schemaVersion\":1,\"sessionId\":" + json(utf8(session)) + ",\"component\":\"game-diagnostics\",\"pid\":" + std::to_string(pid);
    write(prefix + ",\"eventId\":\"collector.ready\",\"utcFileTime\":" + std::to_string(utc()) + "}");
    data->collectorTick = GetTickCount64(); InterlockedExchange(&data->collectorReady, 1);
    uint64_t copied{}, mirrored{};
    const auto drainPending = [&]() {
        auto end = InterlockedCompareExchange(&data->written, 0, 0);
        while (data->consumed < end) {
            const auto e = data->events[static_cast<uint32_t>(data->consumed) % asar::Capacity];
            const char* name = e.id == 1 ? "payload.initialized" : e.id == 2 ? "payload.heartbeat" : e.id == 3 ? "exception.observed" : e.id == 5 ? "render.pipeline-rejected" : e.id == 6 ? "process.exit-requested" : "payload.stopped";
            write(prefix + ",\"eventId\":" + json(name) + ",\"sequence\":" + std::to_string(e.sequence) + ",\"qpc\":" + std::to_string(e.qpc) +
                ",\"utcFileTime\":" + std::to_string(utc()) + ",\"tid\":" + std::to_string(e.tid) + ",\"code\":" + std::to_string(e.code) + "}");
            InterlockedIncrement(&data->consumed);
        }
        for (auto& slot : data->snapshots) {
            if (!asar::claimSnapshot(&slot)) continue;
            const auto snapSeq = slot.sequence;
            const auto snapTid = slot.thread;
            const auto snapUtc = slot.utc;
            const auto snapCode = slot.exception.ExceptionCode;
            const bool exit = snapCode == 0xe0420001;
            const auto name = (exit ? L"exit-" : L"exception-") + std::to_wstring(pid) +
                ((!exit && snapSeq == 1) ? L"" : L"-" + std::to_wstring(snapSeq)) + L".dmp";
            const auto dumpPath = output / name;
            Handle file(CreateFileW(dumpPath.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr));
            EXCEPTION_POINTERS pointers{ &slot.exception, &slot.context }; MINIDUMP_EXCEPTION_INFORMATION info{ snapTid, &pointers, FALSE };
            auto ok = file.value != INVALID_HANDLE_VALUE && MiniDumpWriteDump(process, pid, file, static_cast<MINIDUMP_TYPE>(MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules), &info, nullptr, nullptr) && FlushFileBuffers(file);
            const auto error = ok ? 0 : GetLastError();
            asar::acknowledgeSnapshot(&slot);
            write(prefix + ",\"eventId\":\"exception.dump\",\"snapshotSequence\":" + std::to_string(snapSeq) +
                ",\"tid\":" + std::to_string(snapTid) + ",\"observedUtcFileTime\":" + std::to_string(snapUtc) +
                ",\"exceptionCode\":" + std::to_string(snapCode) + ",\"file\":" + json(utf8(name)) +
                ",\"success\":" + (ok ? "true" : "false") + ",\"code\":" + std::to_string(error) + "}");
        }
    };
    while (true) {
        data->collectorTick = GetTickCount64();
        drainPending();
        if (GetTickCount64() - mirrored > 500) { mirrorRender(mapPath, output, pid, copied); mirrored = GetTickCount64(); }
        if (WaitForSingleObject(process, 50) == WAIT_OBJECT_0) {
            drainPending();
            mirrorRender(mapPath, output, pid, copied);
            DWORD exit{}; require(GetExitCodeProcess(process, &exit) != 0, "Target exit code");
            write(prefix + ",\"eventId\":\"process.exited\",\"utcFileTime\":" + std::to_string(utc()) + ",\"exitCode\":" + std::to_string(exit) + ",\"dropped\":" + std::to_string(data->dropped) + ",\"snapshotsDropped\":" + std::to_string(data->snapshotsDropped) + "}"); break;
        }
    }
    InterlockedExchange(&data->collectorReady, 0); return 0;
}
HANDLE ensureDiagnostics(HANDLE process, DWORD pid, uint64_t creation, const fs::path& dll, const fs::path& root, const fs::path& output) {
    fs::create_directories(root);
    const auto path = root / (std::to_wstring(pid) + L"-" + std::to_wstring(creation) + L".map");
    const bool fresh = !fs::exists(path); FileTelemetry memory(path, fresh); auto data = memory.data;
    const auto writeSessionRecord = [&]() {
        const auto recordPath = L"\\\\?\\" + path.wstring() + L".session.json";
        const auto recordText = "{\"Directory\":" + json(utf8(output.wstring())) + ",\"SessionId\":" + json(utf8(environment(L"ASAR_SESSION_ID"))) + "}";
        Handle record(CreateFileW(recordPath.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
        DWORD written{};
        require(record.value != INVALID_HANDLE_VALUE && WriteFile(record, recordText.data(), static_cast<DWORD>(recordText.size()), &written, nullptr) &&
            written == recordText.size() && FlushFileBuffers(record), "DIAG_SESSION_RECORD_FAILED");
    };
    const auto startCollector = [&]() {
        InterlockedExchange(&data->collectorReady, 0);
        Handle collector(spawn(self(), { L"--collect-game", path.wstring(), std::to_wstring(pid), std::to_wstring(creation), output.wstring(), environment(L"ASAR_SESSION_ID") }));
        auto until = GetTickCount64() + 5000;
        while (!InterlockedCompareExchange(&data->collectorReady, 0, 0) && GetTickCount64() < until && WaitForSingleObject(collector, 20) == WAIT_TIMEOUT) {}
        if (!InterlockedCompareExchange(&data->collectorReady, 0, 0)) {
            if (WaitForSingleObject(collector, 0) == WAIT_TIMEOUT) {
                (void)TerminateProcess(collector, ERROR_TIMEOUT);
                (void)WaitForSingleObject(collector, 5000);
            }
            throw std::runtime_error("DIAG_COLLECTOR_NOT_READY");
        }
        return std::exchange(collector.value, nullptr);
    };
    if (!fresh && data->magic == asar::Magic && data->abi == asar::Abi && data->targetPid == pid && data->creation == creation && data->initialized) {
        if (data->collectorReady && GetTickCount64() - data->collectorTick < 10000) {
            trace(output, pid, "diagnostics.reused", utf8(path.wstring())); return nullptr;
        }
        Handle collector(startCollector());
        writeSessionRecord();
        trace(output, pid, "diagnostics.collector-restarted", utf8(path.wstring()));
        return std::exchange(collector.value, nullptr);
    }
    ZeroMemory(data, sizeof(*data)); data->magic = asar::Magic; data->abi = asar::Abi; data->targetPid = pid; data->creation = creation;
    { Handle render(CreateFileW((L"\\\\?\\" + path.wstring() + L".render.jsonl").c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
      require(render.value != INVALID_HANDLE_VALUE, "DIAG_RENDER_JOURNAL_CREATE_FAILED"); }
    Handle collector(startCollector());
    struct CollectorRollbackGuard {
        HANDLE& processHandle;
        bool committed{false};
        ~CollectorRollbackGuard() {
            if (!committed && processHandle && processHandle != INVALID_HANDLE_VALUE) {
                if (WaitForSingleObject(processHandle, 0) == WAIT_TIMEOUT) {
                    (void)TerminateProcess(processHandle, ERROR_OPERATION_ABORTED);
                    (void)WaitForSingleObject(processHandle, 5000);
                }
            }
        }
    } collectorGuard{collector.value};
    const auto entry = ensureModule(process, pid, dll, "AsarInitializeGame");
    asar::GameInit request{}; request.size = sizeof(request); request.abi = asar::Abi; request.creation = creation; request.pid = pid;
    require(path.wstring().size() < 1024, "Telemetry path length"); wcscpy_s(request.path, path.c_str());
    const auto code = remoteCall(process, entry, &request, sizeof(request));
    trace(output, pid, "diagnostics.initialized", utf8(dll.wstring()), code);
    require(code == 0 && data->initialized, ("DIAG_PAYLOAD_INIT_FAILED: native " + std::to_string(code)).c_str());
    writeSessionRecord();
    collectorGuard.committed = true;
    return std::exchange(collector.value, nullptr);
}
int selfTestGame(const fs::path& output, const std::wstring& session, bool exitMode) {
    require(guid(session) && fs::is_directory(output), "Game telemetry test identity");
    require(SetEnvironmentVariableW(L"ASAR_SESSION_ID", session.c_str()) != 0, "Test session environment");
    const auto channel = L"Local\\AsarNexus-FileTest-" + session;
    Handle trigger(CreateEventW(nullptr, TRUE, FALSE, (channel + L"-trigger").c_str()));
    require(trigger.value != nullptr, "Test trigger");
    const auto root = self().parent_path();
    const auto testHost = root.parent_path().parent_path() / L"tests" / root.filename() / L"AsarNexus.TestHost.exe";
    DWORD pid{};
    const std::vector<std::wstring> args = exitMode ? std::vector<std::wstring>{channel, L"--exit"} : std::vector<std::wstring>{channel};
    Handle process(spawn(testHost, args, &pid));
    Handle collector;
    try {
        const auto creation = created(process);
        const auto telemetry = output / L"telemetry";
        const auto diagnostics = root / L"AsarNexus.Diagnostics.dll";
        collector.value = ensureDiagnostics(process, pid, creation, diagnostics, telemetry, output);
        require(collector.value != nullptr, "Test collector process handle");
        FileTelemetry memory(telemetry / (std::to_wstring(pid) + L"-" + std::to_wstring(creation) + L".map"), false);
        if (!exitMode) {
            const auto originalPid = GetProcessId(collector);
            require(TerminateProcess(collector, 10) && WaitForSingleObject(collector, 5000) == WAIT_OBJECT_0,
                "Stop the offline test collector");
            CloseHandle(collector.value);
            collector.value = nullptr;
            memory.data->collectorTick = GetTickCount64() - 10001;
            collector.value = ensureDiagnostics(process, pid, creation, diagnostics, telemetry, output);
            require(collector.value && GetProcessId(collector) != originalPid && memory.data->collectorReady == 1,
                "Expired collector heartbeat must start a new ready collector");
        }
        require(SetEvent(trigger) && WaitForSingleObject(process, 15000) == WAIT_OBJECT_0, "File test process did not exit");
        require(WaitForSingleObject(collector, 5000) == WAIT_OBJECT_0, "File test collector did not exit");
        DWORD code{}; GetExitCodeProcess(process, &code);
        const auto first = output / (L"exception-" + std::to_wstring(pid) + L".dmp");
        const auto second = output / ((exitMode ? L"exit-" : L"exception-") + std::to_wstring(pid) + L"-2.dmp");
        require(code == (exitMode ? 1u : EXCEPTION_ACCESS_VIOLATION) && !memory.data->collectorReady &&
            fs::file_size(first) > 1024 && fs::file_size(second) > 1024 && memory.data->snapshots[0].state == 3 &&
            (exitMode ? memory.data->snapshots[asar::ExceptionSnapshots].state : memory.data->snapshots[1].state) == 3,
            "Production collector handled-then-fatal/exit evidence incomplete");
        std::cout << (exitMode ? "Exit collection PASS\n" : "Crash collection and stale-collector recovery PASS\n");
        return 0;
    } catch (...) {
        if (WaitForSingleObject(process, 0) != WAIT_OBJECT_0) { TerminateProcess(process, 10); WaitForSingleObject(process, 5000); }
        if (collector.value && WaitForSingleObject(collector, 5000) == WAIT_TIMEOUT) {
            TerminateProcess(collector, 10);
            WaitForSingleObject(collector, 5000);
        }
        throw;
    }
}

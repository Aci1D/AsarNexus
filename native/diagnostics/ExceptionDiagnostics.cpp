#include "ExceptionDiagnostics.h"
#include "ObservationQueue.h"
#include "RenderDiagnostics.h"
#include <dxgi.h>
#include <cstdio>

namespace {
DWORD recordingTls = TLS_OUT_OF_INDEXES;
struct Observation {
    DWORD kind{}, code{}, tid{}, parameters{};
    uint64_t utc{}, qpc{};
    const void* address{};
    ULONG_PTR arguments[EXCEPTION_MAXIMUM_PARAMETERS]{};
    void* frames[24]{};
    USHORT frameCount{};
    bool hresultValid{};
    HRESULT hresult{}, removedReason{};
    uint32_t operation{}, heapFlags{}, initialState{};
    bool resourceValid{}, heapValid{};
    D3D12_RESOURCE_DESC resource{};
    D3D12_HEAP_PROPERTIES heap{};
};
asar::ObservationQueue<Observation, 128> pending;
asar::ObservationQueue<Observation, 64> critical;
volatile LONG draining{}, generalCount{}, gpuCount{};
bool read(const void* address, void* output, size_t bytes) noexcept {
    SIZE_T count{};
    return address && ReadProcessMemory(GetCurrentProcess(), address, output, bytes, &count) && count == bytes;
}
// Validate x64 MSVC RTTI and complete _com_error layout before copying +8.
// Never call a method on the transient exception object.
bool comHresult(const EXCEPTION_RECORD& e, HRESULT& result) noexcept {
    if (e.ExceptionCode != 0xe06d7363 || e.NumberParameters != 4 || e.ExceptionInformation[0] != 0x19930520) return false;
    const auto base = e.ExceptionInformation[3];
    IMAGE_DOS_HEADER dos{}; IMAGE_NT_HEADERS64 nt{};
    if (!read(reinterpret_cast<void*>(base), &dos, sizeof(dos)) || dos.e_magic != IMAGE_DOS_SIGNATURE ||
        dos.e_lfanew < 0 || dos.e_lfanew > 65536 || !read(reinterpret_cast<void*>(base + dos.e_lfanew), &nt, sizeof(nt)) ||
        nt.Signature != IMAGE_NT_SIGNATURE || nt.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return false;
    const auto size = nt.OptionalHeader.SizeOfImage;
    const auto imageRead = [&](uintptr_t at, void* value, size_t bytes) {
        return at >= base && at - base < size && bytes <= size - (at - base) && read(reinterpret_cast<void*>(at), value, bytes);
    };
    uint32_t info[4]{}, count{};
    if (!imageRead(e.ExceptionInformation[2], info, sizeof(info)) || !imageRead(base + info[3], &count, 4) || !count || count > 16) return false;
    for (uint32_t i = 0; i < count; ++i) {
        uint32_t entry{}, type[7]{};
        constexpr char expected[] = ".?AV_com_error@@";
        char name[sizeof(expected)]{};
        if (!imageRead(base + info[3] + 4 + i * 4ull, &entry, 4) || !imageRead(base + entry, type, sizeof(type)) ||
            !imageRead(base + type[1] + 16, name, sizeof(name)) || memcmp(name, expected, sizeof(name))) continue;
        if (type[2] != 0 || static_cast<int32_t>(type[3]) != -1 || type[5] < 16 || type[5] > 256) return false;
        struct Object { uintptr_t vtable; HRESULT status; } object{};
        if (!read(reinterpret_cast<void*>(e.ExceptionInformation[1]), &object, sizeof(object)) ||
            object.vtable < base || object.vtable - base >= size) return false;
        result = object.status; return true;
    }
    return false;
}
void stamp(Observation& value, bool captureStack = true) noexcept {
    value.tid = GetCurrentThreadId();
    FILETIME time{}; GetSystemTimeAsFileTime(&time);
    value.utc = (static_cast<uint64_t>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
    LARGE_INTEGER qpc{}; QueryPerformanceCounter(&qpc); value.qpc = qpc.QuadPart;
    value.frameCount = captureStack ? CaptureStackBackTrace(2, 24, value.frames, nullptr) : 0;
}
void enqueueException(EXCEPTION_POINTERS* pointers) noexcept {
    EXCEPTION_RECORD e{};
    if (!pointers || !read(pointers->ExceptionRecord, &e, sizeof(e))) return;
    if (e.ExceptionCode != 0xe06d7363 && e.ExceptionCode != 0xc0000017 && e.ExceptionCode != 0xc0000409) return;
    Observation v{}; v.kind = 1; v.code = e.ExceptionCode; v.address = e.ExceptionAddress;
    v.parameters = (std::min<DWORD>)(e.NumberParameters, EXCEPTION_MAXIMUM_PARAMETERS);
    memcpy(v.arguments, e.ExceptionInformation, v.parameters * sizeof(ULONG_PTR));
    v.hresultValid = comHresult(e, v.hresult);
    const bool gpu = v.hresultValid && (v.hresult == DXGI_ERROR_DEVICE_REMOVED || v.hresult == DXGI_ERROR_DEVICE_RESET || v.hresult == DXGI_ERROR_DEVICE_HUNG);
    if (InterlockedIncrement(gpu ? &gpuCount : &generalCount) > (gpu ? 128 : 1024)) return;
    // Only capture stack traces inside VEH for synchronous C++ throws; skip unwind-lock
    // CaptureStackBackTrace on OOM / fast-fail faults.
    stamp(v, e.ExceptionCode == 0xe06d7363); if (gpu) critical.push(v); else pending.push(v);
}
}
void asar::InitializeExceptionDiagnostics() noexcept {
    if (recordingTls == TLS_OUT_OF_INDEXES) recordingTls = TlsAlloc();
}
void asar::ShutdownExceptionDiagnostics() noexcept {
    if (recordingTls != TLS_OUT_OF_INDEXES) { TlsFree(recordingTls); recordingTls = TLS_OUT_OF_INDEXES; }
}
void asar::RecordFirstChanceException(EXCEPTION_POINTERS* pointers) noexcept {
    const auto incoming = GetLastError();
    const DWORD slot = recordingTls;
    if (slot == TLS_OUT_OF_INDEXES || TlsGetValue(slot) != nullptr) {
        SetLastError(incoming);
        return;
    }
    TlsSetValue(slot, reinterpret_cast<void*>(uintptr_t{1}));
    __try { enqueueException(pointers); } __except(EXCEPTION_EXECUTE_HANDLER) {}
    TlsSetValue(slot, nullptr);
    SetLastError(incoming);
}
void asar::RecordNativeExit(DWORD status, const void* caller) noexcept {
    Observation v{}; v.kind = 2; v.code = status; v.address = caller; stamp(v); critical.push(v);
}
bool asar::RecordGpuObservation(const GpuObservation& request, HRESULT reason) noexcept {
    // A later device loss remains observable after resource error quotas fill.
    if (request.operation != 2 && InterlockedIncrement(&gpuCount) > 128) return false;
    Observation v{}; v.kind = 3; v.code = static_cast<DWORD>(request.status); v.address = request.caller;
    v.operation = request.operation; v.removedReason = reason; v.heapFlags = request.heapFlags; v.initialState = request.initialState;
    v.resourceValid = read(request.resource, &v.resource, sizeof(v.resource));
    v.heapValid = read(request.heap, &v.heap, sizeof(v.heap));
    stamp(v); return critical.push(v);
}
void asar::DrainExceptionObservations() noexcept {
    if (InterlockedCompareExchange(&draining, 1, 0)) return;
    const auto drain = [&](auto& queue) {
    for (auto& slot : queue.slots) {
        if (InterlockedCompareExchange(&slot.state, 0, 0) != 1) continue;
        const auto& v = slot.value;
        char text[4096]{}; size_t used{}; bool truncated = false;
        auto append = [&](const char* format, auto... values) {
            if (truncated || used >= sizeof(text) - 1) { truncated = true; return; }
            const auto count = _snprintf_s(text + used, sizeof(text) - used, _TRUNCATE, format, values...);
            if (count < 0) truncated = true;
            else used += static_cast<size_t>(count);
        };
        const auto kind = v.kind == 1 ? "exception.first-chance" : v.kind == 2 ? "process.exit-stack" : "render.gpu-failure";
        append("{\"event\":\"%s\",\"utcFileTime\":%llu,\"qpc\":%llu,\"tid\":%lu,\"code\":%lu,\"address\":\"0x%llx\",\"parameters\":[", kind, v.utc, v.qpc, v.tid, v.code, reinterpret_cast<uintptr_t>(v.address));
        for (DWORD i = 0; i < v.parameters; ++i) append("%s\"0x%llx\"", i ? "," : "", v.arguments[i]);
        append("]");
        if (v.hresultValid) append(",\"hresult\":%lu,\"hresultType\":\"_com_error\"", static_cast<DWORD>(v.hresult));
        if (v.kind == 3) {
            append(",\"operation\":%u,\"deviceRemovedReason\":%lu,\"heapFlags\":%u,\"initialState\":%u", v.operation, static_cast<DWORD>(v.removedReason), v.heapFlags, v.initialState);
            if (v.resourceValid) append(",\"resource\":{\"dimension\":%u,\"alignment\":%llu,\"width\":%llu,\"height\":%u,\"depthOrArraySize\":%u,\"mipLevels\":%u,\"format\":%u,\"sampleCount\":%u,\"sampleQuality\":%u,\"layout\":%u,\"flags\":%u}",
                v.resource.Dimension, v.resource.Alignment, v.resource.Width, v.resource.Height, v.resource.DepthOrArraySize, v.resource.MipLevels,
                v.resource.Format, v.resource.SampleDesc.Count, v.resource.SampleDesc.Quality, v.resource.Layout, v.resource.Flags);
            if (v.heapValid) append(",\"heap\":{\"type\":%u,\"cpuPageProperty\":%u,\"memoryPool\":%u,\"creationNodeMask\":%u,\"visibleNodeMask\":%u}",
                v.heap.Type, v.heap.CPUPageProperty, v.heap.MemoryPoolPreference, v.heap.CreationNodeMask, v.heap.VisibleNodeMask);
        }
        append(",\"stack\":[");
        for (USHORT i = 0; i < v.frameCount; ++i) append("%s{\"address\":\"0x%llx\"}", i ? "," : "", reinterpret_cast<uintptr_t>(v.frames[i]));
        append("]}");
        const auto error = truncated ? ERROR_INSUFFICIENT_BUFFER : WriteDiagnosticEvent(text, static_cast<uint32_t>(used));
        if (error == ERROR_BUSY) break;
        if (error) InterlockedIncrement(&queue.dropped);
        InterlockedExchange(&slot.state, 0);
    }
    const auto lost = InterlockedExchange(&queue.dropped, 0);
    if (lost) {
        char text[128]{}; const auto count = sprintf_s(text, "{\"event\":\"diagnostics.observations-dropped\",\"count\":%ld}", lost);
        if (WriteDiagnosticEvent(text, static_cast<uint32_t>(count))) InterlockedExchangeAdd(&queue.dropped, lost);
    }
    };
    drain(critical); drain(pending);
    InterlockedExchange(&draining, 0);
}

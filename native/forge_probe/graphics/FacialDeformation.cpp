#include "FacialDeformation.h"
#include "RenderLifecycle.h"
#include <bcrypt.h>
#include <atomic>
#include <intrin.h>

// Native stream-output preparation selects VS/GS and uploads blend weights,
// then allocates a destination and immediately exposes it as vertex input.
// The missing POINTLIST stream-output draw is completed before that exposure.
// Immutable and live evidence: cinematic-letterbox-20261004/deformation-native-evidence.json.
namespace {
unsigned char* image{};
std::atomic<uint32_t> installed{}, allocations{}, callbacks{}, draws{}, skipped{}, fault{}, pipelineChecks{}, pipelineStatus{}, barrierTransitions{};
std::atomic<uint64_t> vertices{};
using Allocate = asar::FacialSlice*(__fastcall*)(asar::FacialSlice*, uintptr_t, uint32_t, uint32_t*);
using CurrentRender = uintptr_t(__fastcall*)();
Allocate originalAllocate{};
CurrentRender originalCurrent{};
struct ValidatedPipeline { D3D12_SHADER_BYTECODE vs{}, gs{}; };
thread_local ValidatedPipeline validated[32]{};
thread_local uint32_t validatedCount{}, validatedNext{}, validatedGeneration{};

bool matches(BCRYPT_ALG_HANDLE algorithm, uint32_t rva, ULONG length, const char* expected) noexcept {
    unsigned char hash[32]{};
    if (BCryptHash(algorithm, nullptr, 0, image + rva, length, hash, sizeof(hash)) < 0) return false;
    constexpr char digits[] = "0123456789ABCDEF";
    for (unsigned i = 0; i < sizeof(hash); ++i)
        if (digits[hash[i] >> 4] != expected[i * 2] || digits[hash[i] & 15] != expected[i * 2 + 1]) return false;
    return true;
}
template<typename T> bool read(uintptr_t address, T& result) noexcept {
    SIZE_T returned{};
    return address && ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<void*>(address), &result, sizeof(result), &returned) && returned == sizeof(result);
}
ID3D12Resource* resource(uintptr_t buffer) noexcept {
    uintptr_t wrapper{}; ID3D12Resource* result{};
    return read(buffer + 0x48, wrapper) && wrapper && read(wrapper + 0x18, result) ? result : nullptr;
}
DWORD validatePipeline(uintptr_t render, ID3D12GraphicsCommandList* commands) {
    D3D12_GRAPHICS_PIPELINE_STATE_DESC description{}; UINT stride{};
    if (!read(render + 0x1600, description) || !description.VS.pShaderBytecode || !description.GS.pShaderBytecode ||
        description.StreamOutput.NumEntries != 2 || description.StreamOutput.NumStrides != 4 ||
        description.StreamOutput.RasterizedStream != D3D12_SO_NO_RASTERIZED_STREAM ||
        !read(reinterpret_cast<uintptr_t>(description.StreamOutput.pBufferStrides), stride) || stride != asar::FacialVertexStride)
        return ERROR_INVALID_DATA;
    const auto generation = asar::ObserveRenderLifecycle().completed;
    if (validatedGeneration != generation) { validatedCount = validatedNext = 0; validatedGeneration = generation; }
    // Alternating characters select different pairs each frame. Remember each
    // pair instead of creating thousands of duplicate validation PSOs.
    for (uint32_t i = 0; i < validatedCount; ++i)
        if (validated[i].vs.pShaderBytecode == description.VS.pShaderBytecode && validated[i].vs.BytecodeLength == description.VS.BytecodeLength &&
            validated[i].gs.pShaderBytecode == description.GS.pShaderBytecode && validated[i].gs.BytecodeLength == description.GS.BytecodeLength) return ERROR_SUCCESS;
    description.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_POINT;
    const auto root = reinterpret_cast<uintptr_t(__fastcall*)(const D3D12_GRAPHICS_PIPELINE_STATE_DESC*)>(image + 0x15e94b0)(&description);
    if (!root || !read(root + 0x4300, description.pRootSignature) || !description.pRootSignature) return ERROR_INVALID_STATE;
    ID3D12Device* device{};
    auto status = commands->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&device));
    if (FAILED(status) || !device) return static_cast<DWORD>(FAILED(status) ? status : E_POINTER);
    ID3D12PipelineState* state{};
    status = device->CreateGraphicsPipelineState(&description, __uuidof(ID3D12PipelineState), reinterpret_cast<void**>(&state));
    if (state) state->Release();
    device->Release();
    ++pipelineChecks; pipelineStatus.store(static_cast<uint32_t>(status));
    if (FAILED(status)) return static_cast<DWORD>(status);
    validated[validatedNext] = {description.VS, description.GS};
    validatedNext = (validatedNext + 1) % 32;
    if (validatedCount < 32) ++validatedCount;
    return ERROR_SUCCESS;
}
DWORD submit(uintptr_t render, uintptr_t input, uint32_t bytes) {
    if (!render || !input || !asar::ValidFacialVertexBytes(bytes)) return ERROR_INVALID_DATA;
    uintptr_t address{}; asar::FacialSlice slice{};
    if (!read(input + 0x20, address) || !read(address, slice)) return ERROR_NOACCESS;
    // An allocation made before installation has no counter storage.
    if (slice.length == bytes) { ++skipped; return ERROR_SUCCESS; }
    if (!slice.buffer || slice.length != bytes + asar::FacialCounterBytes) return ERROR_INVALID_DATA;
    uint64_t gpu{}, capacity{}, copyBase{}; uint32_t heap{};
    ID3D12GraphicsCommandList* commands{};
    if (!read(slice.buffer + 0x20, gpu) || !read(slice.buffer + 0x78, capacity) ||
        !read(slice.buffer + 0x50, copyBase) || !read(slice.buffer + 0x64, heap) || heap != 1 ||
        !read(render + 0x68, commands) || !commands) return ERROR_INVALID_STATE;
    D3D12_STREAM_OUTPUT_BUFFER_VIEW view{};
    if (!asar::BuildFacialOutputView(gpu, capacity, slice.offset, bytes, view)) return ERROR_INVALID_DATA;
    auto* output = resource(slice.buffer);
    if (!output) return ERROR_NOACCESS;
    const auto outputDescription = output->GetDesc();
    const auto allocationEnd = static_cast<uint64_t>(slice.offset) + bytes + asar::FacialCounterBytes;
    if (outputDescription.Dimension != D3D12_RESOURCE_DIMENSION_BUFFER || copyBase > outputDescription.Width ||
        allocationEnd > outputDescription.Width - copyBase || output->GetGPUVirtualAddress() + copyBase != gpu) return ERROR_INVALID_DATA;
    const auto pipeline = validatePipeline(render, commands);
    if (pipeline) return pipeline;
    uintptr_t barrierQueue{}; UINT barrierCount{};
    if (!read(render + 0x20, barrierQueue) || !read(barrierQueue, barrierCount) || barrierCount > 4095) return ERROR_INVALID_DATA;
    // The engine uploader copies complete 16-byte blocks. Keep the local
    // source aligned and allocate through its own pool/lifetime mechanism.
    alignas(16) const uint32_t zeros[4]{}; asar::FacialSlice upload{};
    reinterpret_cast<asar::FacialSlice*(__fastcall*)(asar::FacialSlice*, uintptr_t, uint32_t, const void*)>(image + 0x1586320)(
        &upload, render, sizeof(zeros), zeros);
    uint64_t uploadBase{};
    auto* source = resource(upload.buffer);
    if (!source || upload.length < sizeof(zeros) || !read(upload.buffer + 0x50, uploadBase)) return ERROR_NOACCESS;
    const auto sourceDescription = source->GetDesc();
    if (sourceDescription.Dimension != D3D12_RESOURCE_DIMENSION_BUFFER || uploadBase > sourceDescription.Width ||
        static_cast<uint64_t>(upload.offset) + asar::FacialCounterBytes > sourceDescription.Width - uploadBase) return ERROR_INVALID_DATA;
    reinterpret_cast<void(__fastcall*)(uintptr_t, uintptr_t, uint32_t)>(image + 0x15845b0)(render, slice.buffer, D3D12_RESOURCE_STATE_COPY_DEST);
    if (!read(barrierQueue, barrierCount) || barrierCount > 4096) return ERROR_INVALID_DATA;
    if (barrierCount) {
        commands->ResourceBarrier(barrierCount, reinterpret_cast<D3D12_RESOURCE_BARRIER*>(barrierQueue + 8));
        *reinterpret_cast<UINT*>(barrierQueue) = 0;
    }
    commands->CopyBufferRegion(output, copyBase + slice.offset + bytes, source, uploadBase + upload.offset, asar::FacialCounterBytes);
    const auto bind = reinterpret_cast<void(__fastcall*)(uintptr_t, uint32_t, const uintptr_t*, const uint32_t*, const uint64_t*)>(image + 0x1583d40);
    // Binding registers pool ownership and STREAM_OUT transitions. Its default
    // view spans the remaining pool; narrow the GPU view to this allocation.
    bind(render, 1, &slice.buffer, &slice.offset, &view.BufferFilledSizeLocation);
    commands->SOSetTargets(0, 1, &view);
    commands->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_POINTLIST);
    reinterpret_cast<void(__fastcall*)(uintptr_t, uint32_t)>(image + 0x157dc40)(render + 0x15e0, D3D12_PRIMITIVE_TOPOLOGY_TYPE_POINT);
    *reinterpret_cast<uint32_t*>(render + 0x319a8) = D3D_PRIMITIVE_TOPOLOGY_POINTLIST;
    reinterpret_cast<void(__fastcall*)(uintptr_t, uint32_t, uint32_t, uint32_t, uint32_t)>(image + 0x1582410)(
        render, bytes / asar::FacialVertexStride, 1, 0, 0);
    // Flush the engine's pending transitions before making the explicit
    // output round trip.  The two calls are intentional; batching them for
    // the same pooled subresource is invalid in D3D12 and was the source of
    // the intermittent CG black-shard path.
    const auto leaveBound = [&]() noexcept {
        bind(render, 1, nullptr, nullptr, nullptr);
        D3D12_STREAM_OUTPUT_BUFFER_VIEW empty{};
        commands->SOSetTargets(0, 1, &empty);
    };
    if (!read(barrierQueue, barrierCount) || barrierCount > 4096) { leaveBound(); return ERROR_INVALID_DATA; }
    if (barrierCount) {
        commands->ResourceBarrier(barrierCount, reinterpret_cast<D3D12_RESOURCE_BARRIER*>(barrierQueue + 8));
        *reinterpret_cast<UINT*>(barrierQueue) = 0;
    }
    D3D12_RESOURCE_BARRIER roundTrip[2]{};
    if (!asar::BuildFacialOutputBarrierRoundTrip(output, roundTrip)) { leaveBound(); return ERROR_INVALID_STATE; }
    commands->ResourceBarrier(1, &roundTrip[0]);
    commands->ResourceBarrier(1, &roundTrip[1]);
    barrierTransitions.fetch_add(2);
    leaveBound();
    // The original consumer binds the vertex input and performs its final
    // transition. Hide counter bytes from its visible vertex slice.
    reinterpret_cast<asar::FacialSlice*>(address)->length = bytes;
    ++draws; vertices.fetch_add(bytes / asar::FacialVertexStride);
    return ERROR_SUCCESS;
}
}
DWORD asar::PrepareFacialDeformation(unsigned char* candidate) noexcept {
    if (!candidate || installed.load()) return ERROR_INVALID_STATE;
    image = candidate;
    BCRYPT_ALG_HANDLE algorithm{};
    if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0) return ERROR_NOT_SUPPORTED;
    const bool valid =
        matches(algorithm, 0x15f12e0, 0x420, "EBD497F9F40D0B73786E347447B11DBC64F5D085CAA59AE3AF86C920A2E1C9AD") &&
        matches(algorithm, 0x1586320, 0x120, "91E1A65A3C6FAA40827230F3904FE958B21723EBAE70AE52A72ACD96D10A39F8") &&
        matches(algorithm, 0x1586b00, 0x80, "475F02DE8F66326E90C141B9FD108E465E2B87C1F328D72029E64ED8D5956C07") &&
        matches(algorithm, 0x15845b0, 0x240, "3E4F8A4F3F222C6384E42B8AEF721945B4733C7A58392263C1683671A4733894") &&
        matches(algorithm, 0x1583d40, 0x2c0, "4CF17A72B31B53EF4D657F65AF111384375A0F418FFCC30C32861EC14562B54A") &&
        matches(algorithm, 0x1582410, 0xac, "8CA0AD6F0EF6B622A2D86FED1B4F5CEB230695E3502997846157DD7124A8F53F") &&
        matches(algorithm, 0x157dc40, 0x30, "FA90EFD3BC558A91BF08DEFBAB7272456187E0893CEFF4E7718C6CAD0247266F") &&
        matches(algorithm, 0x1529870, 0x60, "016B3020F4A7B26137C43240D4301A2DDECBA828EA0CD1ED654AD7A31067A258") &&
        matches(algorithm, 0x15e94b0, 0x85, "0C39800FC2DFD0E8D92DEA8D3CAFD2DF590F64C6DFC7794560E14D3D2BD10D05");
    BCryptCloseAlgorithmProvider(algorithm, 0);
    if (!valid) return ERROR_REVISION_MISMATCH;
    originalAllocate = reinterpret_cast<Allocate>(image + 0x1586b00);
    originalCurrent = reinterpret_cast<CurrentRender>(image + 0x1529870);
    return ERROR_SUCCESS;
}
void asar::CommitFacialDeformation() noexcept { installed.store(1); }
void asar::RollbackFacialDeformation() noexcept { installed.store(0); }
__declspec(noinline) asar::FacialSlice* __fastcall asar::AllocateFacialOutput(FacialSlice* output, uintptr_t render,
    uint32_t bytes, uint32_t* offset) {
    if (_ReturnAddress() == image + FacialAllocationCallRva + 5 && ValidFacialVertexBytes(bytes)) {
        bytes += FacialCounterBytes; ++allocations;
    }
    return originalAllocate(output, render, bytes, offset);
}
__declspec(noinline) uintptr_t __fastcall asar::CompleteFacialDeformation(uintptr_t render, uintptr_t input, uint32_t bytes) {
    const auto current = originalCurrent();
    const auto incoming = GetLastError();
    ++callbacks;
    DWORD result = ERROR_INVALID_STATE;
    if (_ReturnAddress() == image + FacialSubmitCallRva + 5 && current == render) {
        __try {
            if (fault.load()) { ++skipped; result = ERROR_SUCCESS; }
            else result = submit(render, input, bytes);
            // Also trim a reserved counter after a rejected draw; never
            // expose those extra bytes as vertices to the original consumer.
            uintptr_t address{}; FacialSlice slice{};
            if (ValidFacialVertexBytes(bytes) && read(input + 0x20, address) && read(address, slice) &&
                slice.length == bytes + FacialCounterBytes) reinterpret_cast<FacialSlice*>(address)->length = bytes;
        }
        __except(EXCEPTION_EXECUTE_HANDLER) { result = GetExceptionCode(); }
    }
    if (result) fault.store(result);
    SetLastError(incoming);
    return current;
}
asar::FacialDeformationState asar::ObserveFacialDeformation() noexcept {
    return {installed.load(), allocations.load(), callbacks.load(), draws.load(), skipped.load(), fault.load(),
        pipelineChecks.load(), pipelineStatus.load(), vertices.load(), barrierTransitions.load()};
}

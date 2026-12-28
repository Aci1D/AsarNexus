#include "NativeTests.h"
#include "GpuDeferredRelease.h"
#include "PipelineLibrary.h"

#include <cstring>
#include <d3d12.h>
#include <string_view>

using namespace asar;

namespace {
struct Resource final : IUnknown {
    ULONG references{2};
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID, void** out) override { *out = nullptr; return E_NOINTERFACE; }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++references; }
    ULONG STDMETHODCALLTYPE Release() override { return --references; }
};

struct FakeD3D12Resource final : ID3D12Resource {
    ULONG references{1};
    D3D12_RESOURCE_DESC desc{};

    explicit FakeD3D12Resource(D3D12_RESOURCE_FLAGS flags) noexcept {
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = 1920;
        desc.Height = 1080;
        desc.DepthOrArraySize = 1;
        desc.MipLevels = 1;
        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        desc.SampleDesc = {1, 0};
        desc.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
        desc.Flags = flags;
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** out) override {
        if (!out) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(ID3D12Object) ||
            riid == __uuidof(ID3D12DeviceChild) || riid == __uuidof(ID3D12Pageable) ||
            riid == __uuidof(ID3D12Resource)) {
            *out = static_cast<ID3D12Resource*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++references; }
    ULONG STDMETHODCALLTYPE Release() override { return --references; }
    HRESULT STDMETHODCALLTYPE GetPrivateData(REFGUID, UINT*, void*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE SetPrivateData(REFGUID, UINT, const void*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE SetPrivateDataInterface(REFGUID, const IUnknown*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE SetName(LPCWSTR) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetDevice(REFIID, void**) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE Map(UINT, const D3D12_RANGE*, void**) override { return E_NOTIMPL; }
    void STDMETHODCALLTYPE Unmap(UINT, const D3D12_RANGE*) override {}
    D3D12_RESOURCE_DESC STDMETHODCALLTYPE GetDesc() override { return desc; }
    D3D12_GPU_VIRTUAL_ADDRESS STDMETHODCALLTYPE GetGPUVirtualAddress() override { return 0; }
    HRESULT STDMETHODCALLTYPE WriteToSubresource(UINT, const D3D12_BOX*, const void*, UINT, UINT) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE ReadFromSubresource(void*, UINT, UINT, UINT, const D3D12_BOX*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetHeapProperties(D3D12_HEAP_PROPERTIES*, D3D12_HEAP_FLAGS*) override { return E_NOTIMPL; }
};

struct FakeResourceWrapper {
    unsigned char header[0x18]{};
    IUnknown* resource{};
};

void __fastcall fakeNativeDestroy(void* raw) {
    auto* const wrapper = static_cast<FakeResourceWrapper*>(raw);
    if (auto* const res = wrapper->resource) {
        wrapper->resource = nullptr;
        res->Release();
    }
}

void testRenderTargetBypassesDeferralAndTextureRetiresOnFence() {
    GpuDeferredReleaseQueue queue;
    FakeD3D12Resource backBuffer(D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET);
    FakeD3D12Resource streamingTexture(D3D12_RESOURCE_FLAG_NONE);
    Resource nonD3dResource;

    check(!ShouldDeferGpuResourceRelease(nullptr), "null resource is never deferred");
    check(!ShouldDeferGpuResourceRelease(&backBuffer) && backBuffer.references == 1,
          "render target / swapchain backbuffer bypasses 4-frame deferral without leaking QI refs");
    check(ShouldDeferGpuResourceRelease(&streamingTexture) && streamingTexture.references == 1,
          "read-only streaming texture remains eligible for deferred retirement");
    check(ShouldDeferGpuResourceRelease(&nonD3dResource) && nonD3dResource.references == 2,
          "non-D3D12 IUnknown conservatively stays deferred");

    FakeResourceWrapper rtWrapper{};
    rtWrapper.resource = &backBuffer;
    HandleGpuResourceDestroy(&rtWrapper, &fakeNativeDestroy, queue);
    check(rtWrapper.resource == nullptr && backBuffer.references == 0,
          "swapchain backbuffer / RT releases immediately to zero refcount on native destroy");
    check(queue.Observe().pending == 0 && queue.Observe().released == 0,
          "bypassed RT leaves deferred queue pending count at zero");

    FakeResourceWrapper texWrapper{};
    texWrapper.resource = &streamingTexture;
    HandleGpuResourceDestroy(&texWrapper, &fakeNativeDestroy, queue);
    check(texWrapper.resource == nullptr && streamingTexture.references == 1 && queue.Observe().pending == 1,
          "ordinary streaming texture retains one deferred reference after native destroy");
    for (uint64_t frame = 1; frame <= GpuDeferredReleaseQueue::Frames; ++frame) {
        (void)queue.EndFrame(10, 9, true, frame);
    }
    check(queue.DrainReady() == 0 && streamingTexture.references == 1,
          "streaming texture stays alive until GPU fence completes");
    check(queue.EndFrame(10, 10, true, 5) && queue.DrainReady() == 1 &&
          streamingTexture.references == 0 && queue.Observe().pending == 0 && queue.Observe().released == 1,
          "streaming texture retires to zero refcount after 4 frames and fence completion");
}

void testFenceProgress() {
    GpuDeferredReleaseQueue queue;
    Resource first, second;
    check(queue.HoldOwned(&first), "queue owns the first extra reference");
    check(!queue.EndFrame(9, 9, true, 1), "an unaged entry is not ready");
    check(queue.HoldOwned(&second), "queue owns the second extra reference");
    queue.EndFrame(9, 9, true, 2);
    queue.EndFrame(9, 9, true, 3);
    check(!queue.EndFrame(10, 9, true, 4), "the oldest entry waits for its submission");
    check(!queue.EndFrame(11, 9, true, 5) && queue.DrainReady() == 0, "fence wait spans a later submission");
    check(queue.EndFrame(11, 10, true, 6) && queue.DrainReady() == 1 && first.references == 1 && second.references == 2,
          "only the completed prefix retires");
    check(queue.EndFrame(11, 11, true, 7) && queue.DrainReady() == 1 && second.references == 1,
          "the later submission retires on its own completion");
    const auto state = queue.Observe();
    check(state.pending == 0 && state.released == 2 && state.fenced && state.unsafe == 0 && state.gpuWaits == 1,
          "normal fence progression preserves retirement counters");
}

void testQueueFull() {
    GpuDeferredReleaseQueue queue(1);
    Resource held, rejected;
    check(queue.HoldOwned(&held) && !queue.HoldOwned(&rejected), "queue does not admit a resource beyond capacity");
    check(held.references == 2 && rejected.references == 1 && queue.Observe().overflow == 1,
          "pressure drops the rejected extra reference and retains the admitted reference");
    queue.Stop();
    check(queue.DrainReady() == 1 && held.references == 1, "stop releases the admitted reference once");
}

void testStopAndDeviceLoss() {
    GpuDeferredReleaseQueue queue;
    Resource stopped, lost;
    check(queue.HoldOwned(&stopped) && !queue.EndFrame(1, 0, false, 0), "an unknown fence certifies nothing");
    queue.Stop();
    check(queue.DrainReady() == 1 && stopped.references == 1 && queue.Observe().unsafe == 1,
          "stop drains without waiting on GPU progress");
    check(queue.Reset() && queue.HoldOwned(&lost), "an empty queue can be installed again");
    check(queue.EndFrame(0, UINT64_MAX, true, 1) && queue.DrainReady() == 1 && lost.references == 1,
          "device removal also releases queued references without a wait");
    check(queue.Observe().unsafe == 1, "device removal is distinguishable from a completed submission");
}

struct PatchImage {
    unsigned char* base = static_cast<unsigned char*>(VirtualAlloc(nullptr, 0x6150000, MEM_RESERVE, PAGE_NOACCESS));
    GpuDeferredReleasePatch patch;
    ~PatchImage() {
        if (patch.installed) RollbackGpuDeferredRelease(patch);
        AbandonGpuDeferredRelease(patch);
        if (base) VirtualFree(base, 0, MEM_RELEASE);
    }
    void CommitPage(uint32_t rva) const {
        check(base && VirtualAlloc(base + (rva & ~0xfffu), 4096, MEM_COMMIT, PAGE_EXECUTE_READWRITE), "commit patch fixture page");
    }
};

void testGpuPatchTransaction() {
    PatchImage image;
    auto* base = image.base;
    constexpr uint32_t submit = 0x15d9b3d;
    for (const uint32_t rva : {GpuDestroyRva, GpuFrameEndCallRva, GpuFrameEndStubRva, submit, 0x6141c40u})
        image.CommitPage(rva);
    constexpr unsigned char entry[]{0x40,0x53,0x48,0x83,0xec,0x30,0x48,0xc7,0x44,0x24,0x20,0xfe,0xff,0xff,0xff,
        0x48,0x8b,0xd9,0x48,0x8d,0x05};
    constexpr unsigned char release[]{0x48,0x8b,0x4b,0x18,0x48,0x85,0xc9,0x74,0x0f,0x48,0xc7,0x43,0x18,0,0,0,0,
        0x48,0x8b,0x01,0xff,0x50,0x10,0x90};
    constexpr unsigned char call[]{0x48,0x8d,0x0d,0x85,0x69,0xc1,0x04,0xe8,0xd0,0xe8,0x0a,0x00};
    constexpr unsigned char signal[]{0x4c,0x8b,0x87,0x50,1,0,0,0x48,0x8b,0x97,0x48,1,0,0};
    memcpy(base + GpuDestroyRva, entry, sizeof(entry));
    memcpy(base + GpuDestroyRva + 0x4b, release, sizeof(release));
    memcpy(base + GpuFrameEndCallRva - 7, call, sizeof(call));
    memset(base + GpuFrameEndStubRva, 0xcc, 16);
    memcpy(base + submit, signal, sizeof(signal));
    check(PrepareGpuDeferredRelease(base, image.patch) == ERROR_SUCCESS && GpuDeferredReleaseUnchanged(image.patch),
          "matching native call and fence signatures prepare the transaction");
    base[submit] ^= 1;
    check(!GpuDeferredReleaseUnchanged(image.patch) && CommitGpuDeferredRelease(image.patch) == ERROR_REVISION_MISMATCH &&
        !memcmp(base + GpuDestroyRva, entry, sizeof(entry)), "signature drift blocks both patch writes");
    base[submit] ^= 1;
    check(CommitGpuDeferredRelease(image.patch) == ERROR_SUCCESS && ObserveGpuDeferredRelease().installed &&
        base[GpuDestroyRva] == 0xff && base[GpuFrameEndCallRva] == 0xe8 && base[GpuFrameEndStubRva] == 0xff,
        "commit publishes the eligible destruction and frame-end sites");
    check(RollbackGpuDeferredRelease(image.patch) == ERROR_SUCCESS && !ObserveGpuDeferredRelease().installed &&
        GpuDeferredReleaseUnchanged(image.patch), "rollback restores all checked instructions");
    AbandonGpuDeferredRelease(image.patch);
    check(PrepareGpuDeferredRelease(base, image.patch) == ERROR_SUCCESS, "retirement worker stops and permits a new preparation");
}

void testPipelineKey() {
    D3D12_GRAPHICS_PIPELINE_STATE_DESC desc{};
    const unsigned char original[]{1, 2, 3};
    const unsigned char sameBytes[]{1, 2, 3};
    desc.VS = {original, sizeof(original)};
    std::array<wchar_t, pipelines::NameLength> first{}, second{}, changed{};
    check(pipelines::MakeName(desc, first) && std::wstring_view(first.data()).starts_with(L"asar-"), "stable pipeline key prefix");
    desc.VS.pShaderBytecode = sameBytes;
    check(pipelines::MakeName(desc, second) && first == second, "shader buffer address does not affect the key");
    desc.SampleMask = 1;
    check(pipelines::MakeName(desc, changed) && first != changed, "graphics state changes produce different pipeline keys");
}

void testPipelineLifecycleWithoutDevice() {
    PatchImage image;
    image.CommitPage(0x6141c40);
    check(pipelines::PreparePipelineLibrary(nullptr) == ERROR_INVALID_PARAMETER, "invalid image is rejected");
    for (int attempt = 0; attempt < 2; ++attempt) {
        check(pipelines::PreparePipelineLibrary(image.base) == ERROR_SUCCESS, "a cold device permits Forge's own PSO creation");
        pipelines::CommitPipelineLibrary();
        check(!pipelines::Available() && !pipelines::ObservePipelineLibrary().loaded &&
              pipelines::PipelineLibraryEvidence().find("render-device-not-ready") != std::string::npos,
              "the cache exposes the native fallback state");
        pipelines::RollbackPipelineLibrary();
    }
}
}

void TestGpuDeferredRelease() {
    testFenceProgress();
    testQueueFull();
    testStopAndDeviceLoss();
    testRenderTargetBypassesDeferralAndTextureRetiresOnFence();
    testGpuPatchTransaction();
}

void TestPipelineLibrary() {
    testPipelineKey();
    testPipelineLifecycleWithoutDevice();
}

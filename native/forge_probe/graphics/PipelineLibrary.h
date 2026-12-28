#pragma once
#include <windows.h>
#include <d3d12.h>
#include <array>
#include <cstdint>
#include <string>

// Standard D3D12 pipeline library used by CampaignBridge's graphics creation hook.
namespace asar::pipelines {
// The pipeline name is derived from every descriptor field that selects a
// pipeline; the root signature is left out because it differs per session and
// D3D12 refuses a load whose root signature no longer matches.
constexpr size_t NameLength = 80;

// On success, `name` holds a stable NUL-terminated key for the descriptor.
bool MakeName(const D3D12_GRAPHICS_PIPELINE_STATE_DESC& desc, std::array<wchar_t, NameLength>& name) noexcept;

// Resolves Forge's render device, checks the driver's pipeline-library support,
// loads the cached library and starts the background writer.  A missing device,
// a driver without pipeline libraries or an unreadable file is recorded and
// skipped: the game keeps using Forge's own creation path.
DWORD PreparePipelineLibrary(unsigned char* image) noexcept;
void CommitPipelineLibrary() noexcept;
void RollbackPipelineLibrary() noexcept;

// Serves `out` from the library when the pipeline is already stored.
bool Load(const D3D12_GRAPHICS_PIPELINE_STATE_DESC& desc, const wchar_t* name, REFIID iid, void** out) noexcept;
// Records a pipeline the device just created, for the next session.
void Store(const wchar_t* name, void* pipeline) noexcept;
// True once a library is open: only then is naming a descriptor worth its hash.
bool Available() noexcept;

struct Status {
    uint32_t available, supported, loaded;
    uint64_t hits, misses, stored, refused, saveErrors, size, saves;
};
Status ObservePipelineLibrary() noexcept;
std::string PipelineLibraryEvidence();
}

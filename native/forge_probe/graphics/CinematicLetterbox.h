#pragma once
#include <windows.h>
#include <d3d12.h>
#include <cmath>
#include <cstdint>

namespace asar {
// Forge stores screen rectangles as signed pixels in top/left/bottom/right order.
struct CinematicRect { int16_t top, left, bottom, right; };
struct CinematicBars { D3D12_RECT rectangles[2]{}; UINT count{}; };

// A zero amount does not initialize the native stack rectangles. Never inspect
// them in that state, and never submit a zero-rectangle clear (it clears all).
inline bool BuildCinematicBars(float amount, const D3D12_VIEWPORT& viewport,
    const CinematicRect* source, CinematicBars& result) noexcept {
    result = {};
    if (!std::isfinite(amount) || amount < 0 || amount > 1) return false;
    if (amount == 0) return true;
    if (viewport.TopLeftX != 0 || viewport.TopLeftY != 0 ||
        !std::isfinite(viewport.Width) || !std::isfinite(viewport.Height) ||
        viewport.Width <= 0 || viewport.Width > INT16_MAX || viewport.Height <= 0 || viewport.Height > INT16_MAX ||
        std::trunc(viewport.Width) != viewport.Width || std::trunc(viewport.Height) != viewport.Height || !source) return false;
    const auto width = static_cast<LONG>(viewport.Width), height = static_cast<LONG>(viewport.Height);
    for (unsigned i = 0; i < 2; ++i) {
        const auto& r = source[i];
        if (r.left != 0 || r.right != width || r.top < 0 || r.bottom > height || r.top > r.bottom) return false;
    }
    if (source[0].top != 0 || source[1].bottom != height || source[0].bottom >= source[1].top) return false;
    for (unsigned i = 0; i < 2; ++i) {
        const auto& r = source[i];
        if (r.top != r.bottom) result.rectangles[result.count++] = {r.left, r.top, r.right, r.bottom};
    }
    return true;
}

inline constexpr uint32_t CinematicOverlayCallRva = 0x72925d;
DWORD PrepareCinematicLetterbox(unsigned char* image) noexcept;
void CommitCinematicLetterbox() noexcept;
void RollbackCinematicLetterbox() noexcept;
void __fastcall RenderCinematicOverlay(void* cinematic);
struct CinematicLetterboxState { uint32_t installed, callbacks, fills, skipped, rejected, fault; };
CinematicLetterboxState ObserveCinematicLetterbox() noexcept;
}

#pragma once

#ifndef ASAR_ASYNC_TEXTURE_UPLOAD
#define ASAR_ASYNC_TEXTURE_UPLOAD 1
#endif

#include "NativePatchSet.h"
#include <cstdint>
#include <string>

// FT-RD-03: only the streamer's call uses its non-waiting native twin.
namespace asar::uploads {
inline constexpr uint32_t CallRva = 0x6D9592;
inline constexpr uint32_t WaitingRva = 0x1560B70;
inline constexpr uint32_t NotWaitingRva = 0x1560B40;
// Both wrappers' prologues up to the wait flag; they differ in that byte only.
inline constexpr unsigned char Prologue[] = {
    0x40, 0x53, 0x48, 0x83, 0xec, 0x30, 0x48, 0x8b, 0x44, 0x24, 0x60, 0x48, 0x8b, 0xd9, 0xc6, 0x44, 0x24, 0x28};
// `mov byte ptr [rsp+0x28], 0` (do not wait) against `, 1` (wait).
inline constexpr uint32_t FlagOffset = sizeof(Prologue);
}
namespace asar {
// Queues the one rel32 exchange.  ERROR_SUCCESS when every byte was verified;
// ERROR_REVISION_MISMATCH when the call or either wrapper is not this build.
DWORD PrepareAsyncTextureUpload(unsigned char* image, NativePatchSet& patches);
// Mark the candidate live / rolled back around the transaction's commit.
void CommitAsyncTextureUpload() noexcept;
void RollbackAsyncTextureUpload() noexcept;
bool AsyncTextureUploadInstalled() noexcept;
std::string AsyncTextureUploadEvidence();
}

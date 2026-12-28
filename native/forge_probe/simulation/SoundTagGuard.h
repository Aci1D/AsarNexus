#pragma once
#include "NativePatchSet.h"
#include <cstdint>
#include <string>

namespace asar::sounds {
inline constexpr uint32_t SoundStartRva = 0xa8de80, CallRva = 0xa8debf, LookupRva = 0x29efb20;
inline constexpr uint32_t SoundVtableRva = 0x340c5d0, TagPoolRva = 0x5f20768;
inline constexpr uint32_t SoundGroup = 0x736e6421, RowBytes = 88;

enum class Verdict { Sound, Mismatch, Unreadable };
struct DefinitionCheck {
    Verdict verdict;
    uint32_t identifier{};
    uintptr_t vtable{};
};
DefinitionCheck CheckDefinition(uintptr_t image, uint32_t handle, uintptr_t definition) noexcept;

struct Status {
    uint32_t available, refused, kept, unreadable;
    uint32_t lastHandle, lastIdentifier, lastVtable;
};
}

namespace asar {
sounds::Status ObserveSoundTagGuard() noexcept;
std::string SoundTagGuardEvidence();
DWORD PrepareSoundTagGuard(unsigned char* image, NativePatchSet& patches);
void CommitSoundTagGuard() noexcept;
void RollbackSoundTagGuard() noexcept;
}

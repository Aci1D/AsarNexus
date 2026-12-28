#pragma once

#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <unordered_map>

namespace dsprobe {

bool verifyServiceLinkStreamTables(uintptr_t serviceLink) noexcept;

// Bind the verified native tables once, before publishing any response streams.
bool bindOwnedRefCountTables(const void* const (&refCount)[4], const void* const (&rawPtr)[47]) noexcept;
bool retainOwnedRefCountBody(void* impl, void* ctrl, void* heapBlock) noexcept;

DWORD initializeInboundTasks(uintptr_t exeModuleBase, uintptr_t serviceLinkBase,
    uintptr_t* outMismatchRva = nullptr) noexcept;
void releaseRefCountPair(uint64_t pair[2]) noexcept;
bool answerInboundStatusTask(void* outTask, int requestState, uint16_t httpStatus = 0,
    DWORD* outExceptionCode = nullptr) noexcept;
bool answerInboundBodyTask(void* outTask, const void* data, size_t length,
    const char* contentType, size_t contentTypeLen, DWORD* outExceptionCode = nullptr) noexcept;

void* cloneBodyToProcessHeap(const void* data, size_t length) noexcept;
void freeProcessHeapBody(void* block) noexcept;

class OwnedStreamBodyVault {
public:
    bool retain(void* ctrl, void* heapBlock) noexcept;
    void* take(void* ctrl) noexcept;
    bool release(void* ctrl) noexcept;
    size_t activeCount() const noexcept;

private:
    mutable SRWLOCK gate_ = SRWLOCK_INIT;
    std::unordered_map<void*, void*> blocks_;
};

OwnedStreamBodyVault& globalOwnedBodyVault() noexcept;

} // namespace dsprobe

#pragma once
#include <windows.h>
#include <cstddef>

// Native default scheduler and cancellation context used by Forge's own
// 9FA060 completed-response path. Only initialize on a native call thread.
class CoopNativeTaskOptions final {
public:
    CoopNativeTaskOptions() noexcept = default;
    ~CoopNativeTaskOptions() noexcept;
    CoopNativeTaskOptions(const CoopNativeTaskOptions&) = delete;
    CoopNativeTaskOptions& operator=(const CoopNativeTaskOptions&) = delete;
    DWORD Initialize() noexcept;
    const void* Data() const noexcept { return destroy_ ? bytes_ : nullptr; }
private:
    alignas(8) unsigned char bytes_[0x58]{};
    void(__fastcall* destroy_)(void*){};
};

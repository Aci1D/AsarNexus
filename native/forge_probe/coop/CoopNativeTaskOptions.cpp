#include "CoopNativeTaskOptions.h"
#include "ForgeImageProfile.h"
#include <cstring>

namespace {
using SchedulerFn = void*(__fastcall*)(void*);
using InitializeFn = void*(__fastcall*)(void*, void*);
using DestroyFn = void(__fastcall*)(void*);
struct Api { SchedulerFn scheduler; InitializeFn initialize; DestroyFn destroy; };

DWORD Resolve(Api& api) noexcept {
    __try {
        auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
        if (!base) return ERROR_MOD_NOT_FOUND;
        if (!asar::VerifyForgePeHeaders(base))
            return ERROR_REVISION_MISMATCH;
        constexpr unsigned char schedulerBytes[]{0x40,0x53,0x48,0x83,0xec,0x30,0x48,0x8b,0xd9};
        constexpr unsigned char initializeBytes[]{0x48,0x89,0x5c,0x24,0x10,0x57,0x48,0x83,0xec,0x20,0x48,0x8b,0x02};
        constexpr unsigned char destroyBytes[]{0x40,0x57,0x48,0x83,0xec,0x30,0x48,0xc7,0x44,0x24,0x20,0xfe,0xff,0xff,0xff};
        if (memcmp(base + 0x10DF090, schedulerBytes, sizeof(schedulerBytes)) ||
            memcmp(base + 0x65D8B0, initializeBytes, sizeof(initializeBytes)) ||
            memcmp(base + 0x65F130, destroyBytes, sizeof(destroyBytes)))
            return ERROR_REVISION_MISMATCH;
        api = {reinterpret_cast<SchedulerFn>(base + 0x10DF090),
            reinterpret_cast<InitializeFn>(base + 0x65D8B0),
            reinterpret_cast<DestroyFn>(base + 0x65F130)};
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return GetExceptionCode(); }
}

// If initialization fails, this scheduler reference still belongs to us unless
// the native move constructor has cleared it. Never release a moved reference.
void ReleaseScheduler(void* (&pair)[2]) noexcept {
    if (!pair[1]) return;
    auto* count = static_cast<volatile LONG*>(pair[1]);
    auto** table = *static_cast<void***>(pair[1]);
    if (InterlockedDecrement(count + 2) == 0) {
        reinterpret_cast<DestroyFn>(table[0])(pair[1]);
        if (InterlockedDecrement(count + 3) == 0)
            reinterpret_cast<DestroyFn>(table[1])(pair[1]);
    }
    pair[0] = pair[1] = nullptr;
}
}

DWORD CoopNativeTaskOptions::Initialize() noexcept {
    if (destroy_) return ERROR_ALREADY_INITIALIZED;
    const auto incomingError = GetLastError();
    Api api{};
    auto error = Resolve(api);
    if (!error) {
        void* scheduler[2]{};
        memset(bytes_, 0, sizeof(bytes_));
        try {
            api.scheduler(scheduler);
            api.initialize(bytes_, scheduler);
            destroy_ = api.destroy;
        } catch (...) {
            // All fields not installed by the native move were zeroed above.
            // Its destructor can release the moved prefix on this error path.
            api.destroy(bytes_);
            error = ERROR_UNHANDLED_EXCEPTION;
        }
        ReleaseScheduler(scheduler);
    }
    SetLastError(incomingError);
    return error;
}

CoopNativeTaskOptions::~CoopNativeTaskOptions() noexcept {
    const auto incomingError = GetLastError();
    if (destroy_) destroy_(bytes_);
    SetLastError(incomingError);
}

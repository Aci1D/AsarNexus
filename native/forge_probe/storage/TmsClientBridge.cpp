#include "TmsClientBridge.h"
#include "TmsClientHooks.h"

namespace asar::storage {
namespace {

DWORD liveConfigure(
    TmsClientMode mode,
    uint64_t expectedXuid,
    std::span<const wchar_t> localRoot,
    bool triggerRecheck,
    bool clearDirtyFlags,
    void*) noexcept {
    return ConfigureTmsHooksAndMode(mode, expectedXuid, localRoot, triggerRecheck, clearDirtyFlags);
}

DWORD liveForceRecheck(bool remountIfOnTheater, void*) noexcept {
    return InvokeForceRecheckTms(remountIfOnTheater);
}

void liveFillReply(TmsClientEventReply& reply, uint32_t ackSlots, uint32_t through, void*) noexcept {
    FillTmsEventReply(reply, ackSlots, through);
}

constexpr TmsClientDispatchOps kLiveDispatchOps{
    &liveConfigure,
    &liveForceRecheck,
    &liveFillReply,
    nullptr,
};

} // namespace

DWORD DispatchTmsClientCommand(
    std::span<const unsigned char> input,
    std::span<unsigned char> output,
    uint32_t* writtenBytes) noexcept {
    return DispatchTmsClientCommandWithOps(input, output, writtenBytes, kLiveDispatchOps);
}

DWORD TmsClientBridgeRequest(ProbeFrame& request) noexcept {
    if (request.requested < sizeof(TmsClientCommand) || request.requested > sizeof(request.bytes)) {
        request.returned = 0;
        return ERROR_INVALID_PARAMETER;
    }
    uint32_t written = 0;
    const DWORD dispatchErr = DispatchTmsClientCommand(
        std::span<const unsigned char>(request.bytes, request.requested),
        std::span<unsigned char>(request.bytes, sizeof(request.bytes)),
        &written);
    request.returned = written;
    request.error = dispatchErr;
    return dispatchErr;
}

DWORD PrepareTmsClientBridge(unsigned char* image, NativePatchSet& patches) noexcept {
    return PrepareTmsHooksTransaction(image, patches);
}

void CommitTmsClientBridge(unsigned char* image) noexcept {
    CommitTmsHooksTransaction(image);
}

void RollbackTmsClientBridge() noexcept {
    RollbackTmsHooksTransaction();
}

TmsClientMode ObservedTmsClientMode() noexcept {
    return CurrentLockedTmsMode();
}

} // namespace asar::storage

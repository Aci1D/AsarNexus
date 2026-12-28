#pragma once

#include <windows.h>
#include <cstdint>

inline DWORD ClearCoreLobbyLan(void* lobby, uint8_t (__fastcall* isLan)(void*),
    void (__fastcall* setLan)(void*, uint8_t)) noexcept {
    if (!lobby) return ERROR_NOT_READY;
    if (isLan(lobby)) setLan(lobby, 0);
    return isLan(lobby) ? ERROR_RETRY : ERROR_SUCCESS;
}

template<class HasActiveGrant, class ClearLan>
DWORD PrepareCoreLobbyLanJoin(bool wasLan, HasActiveGrant&& hasActiveGrant, ClearLan&& clearLan) noexcept {
    if (!wasLan) return ERROR_SUCCESS;
    if (hasActiveGrant()) return ERROR_ALREADY_EXISTS;
    return clearLan();
}

template<class Owner, class ApplyRoot, class ArmLan, class VerifyRoot, class RestoreRoot, class DisarmLan, class PublishActive>
DWORD ExecuteCoopEndpointAcquire(
    Owner& currentOwner,
    bool& isOwned,
    const Owner& claim,
    ApplyRoot&& applyRoot,
    ArmLan&& armLan,
    VerifyRoot&& verifyRoot,
    RestoreRoot&& restoreRoot,
    DisarmLan&& disarmLan,
    PublishActive&& publishActive) noexcept {
    applyRoot();
    const DWORD lanError = armLan();
    const bool valid = lanError == ERROR_SUCCESS && verifyRoot();
    if (!valid) {
        restoreRoot();
        (void)disarmLan();
        isOwned = false;
        currentOwner = {};
        publishActive(false);
        return lanError != ERROR_SUCCESS ? lanError : ERROR_INVALID_DATA;
    }
    currentOwner = claim;
    isOwned = true;
    publishActive(true);
    return ERROR_SUCCESS;
}

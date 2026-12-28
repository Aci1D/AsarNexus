#pragma once

#include <windows.h>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>

// ServiceLink-local outbound wrapper for requests already returned by
// Dispatcher::Send. The caller must apply the strict lobby route/grant gate
// before calling WrapSend. This layer repeats the URI check and only accepts
// the current lobby service host.
namespace asar::lobby_outbound {

constexpr char LobbyHost[] = "lobby.svc.halowaypoint.com";
constexpr char LobbyPluralHost[] = "lobbies.svc.halowaypoint.com";
constexpr char LobbyPathPrefix[] = "/lobbies/";
constexpr char BondContentType[] = "application/x-bond-compact-binary";

inline const char* UnqualifiedLobbyServiceTypeName(const char* typeName) noexcept {
    if (!typeName) return nullptr;
    constexpr char dotPrefix[] = "i343.NetProtocol.LobbyService.";
    constexpr size_t dotPrefixBytes = sizeof(dotPrefix) - 1;
    if (strncmp(typeName, dotPrefix, dotPrefixBytes) == 0)
        return typeName + dotPrefixBytes;
    constexpr char cppPrefix[] = "i343::NetProtocol::LobbyService::";
    constexpr size_t cppPrefixBytes = sizeof(cppPrefix) - 1;
    return strncmp(typeName, cppPrefix, cppPrefixBytes) == 0
        ? typeName + cppPrefixBytes
        : typeName;
}

inline bool IsLobbyJoinTypeName(const char* typeName) noexcept {
    const auto* name = UnqualifiedLobbyServiceTypeName(typeName);
    return name && strcmp(name, "JoinLobbyRequest") == 0;
}

inline bool IsLobbyCommandTypeName(const char* typeName) noexcept {
    const auto* name = UnqualifiedLobbyServiceTypeName(typeName);
    if (!name) return false;
    constexpr const char* kSupported[]{
        "LobbyMessage",
        "PartyRosterUpdateRequest",
        "InitializeLobby",
        "LocalPlayerInfo",
        "LocalMachineInfo",
        "LobbyMenuActivityFocus",
        "UpdatedCurrentFireteamJoinabilityStatus",
        "SetJoinability",
        "FireteamLeaderAck",
        "CurrentlyHighlightedHopper",
        "MatchmakingPreferencesChanged",
        "PlayerAppearanceChanged",
        "UpdateCampaignUi",
        "UpdateForgeUi",
        "UpdateCustomGameUi",
        "UpdateMultiplayerTeam",
        "UpdateObserversAllowed",
        "UpdateObserverUIEnabled",
        "UpdateMaxFireteamSize",
        "StartCampaign",
        "StartForge",
        "StartCustomGame",
        "StartArenaMatchmaking",
        "StartWarzoneMatchmaking",
        "CancelLobbyActivity",
        "LeaveGameRequest",
        "LeaveGameWithFireteam",
        "LeaveLobby",
        "KickMemberFromFireteam",
        "PromoteToFireteamLeader"};
    for (const auto* candidate : kSupported) {
        if (strcmp(name, candidate) == 0) return true;
    }
    return false;
}

struct Authorization {
    uint64_t xuid;
    uint64_t identityRevision;
    uint64_t leaseId;
    GUID lobbyGuid;
    // Production lobby-only wrappers set this bit. Once a request has crossed
    // that authority boundary, an expired lease, malformed request or failed
    // local responder may fail locally but must never fall through to public
    // ServiceLink Execute.
    uint32_t flags;
};

inline constexpr uint32_t AuthorizationBlockNativeFallback = 1u;
using Authorizer = bool(__fastcall*)(const Authorization&);

struct Request {
    const char* path;
    const char* host;
    const char* typeName;
    const void* body;
    uint32_t bodyBytes;
    uint32_t method;
    Authorization authorization;
    const char* query = nullptr;
};

// A bounded, privacy-preserving view of requests that crossed WrapSend.
// Bodies, headers, query text and tokens are never retained here.
using Responder = bool(__fastcall*)(void* context, const Request& request,
    void* taskOutput);

struct Status {
    uint64_t wrapped;
    uint64_t nativeExecuted;
    uint64_t locallyAnswered;
    uint64_t responderRejected;
    uint64_t responderFaulted;
    uint64_t responderPollutedTask;
    uint64_t invalidTask;
    uint64_t published;
    uint64_t mailboxErrors;
    uint64_t commitFailures;
    uint64_t rollbackFailures;
    uint64_t taskRestoreFailures;
    uint64_t released;
    uint32_t active;
    uint32_t lastError;
    uint32_t lastThread;
};

// On success, WrapSend moves the native shared_ptr currently in sendOutput into
// an owned message. HookSend must then return sendOutput without releasing the
// native pair. On failure, the native pair in sendOutput remains unchanged and
// the caller can return it normally. Production admits only an explicit lobby
// command for one non-empty Party. The owned message has
// Forge's four observed slots:
//   +0x58(blob), +0x80(contentType), +0x88(typeName), +0x18(taskOutput)
// The three setters forward to the moved native message. Execute uses responder
// when it succeeds, otherwise it forwards to the native message.
DWORD WrapSend(void* sendOutput, const char* path, const char* host,
    uint32_t method, const void* serviceLinkBase, size_t serviceLinkSize,
    Responder responder, void* context,
    const Authorization* authorization = nullptr,
    Authorizer authorizer = nullptr,
    const char* query = nullptr) noexcept;

// Safe for arbitrary strings and only used to avoid wrapping non-lobby calls.
bool IsLobbyUri(const char* path, const char* host) noexcept;
// Party control (method 2) or the projected local hopper definition (GET);
// see asar::lobby_route::IsLocallyAnsweredLobbyRoute.
bool IsLobbyControlUri(const char* path, const char* host,
    uint32_t method) noexcept;

// Owned messages release through the native shared_ptr control block used by
// ServiceLink. Cleanup is diagnostic only; it does not retain native objects.
Status Snapshot() noexcept;

// Returns ERROR_INVALID_PARAMETER when after is newer than the next sequence
// to be assigned. Page.sequence is the cursor of the last returned entry, or
// `after` when the page is empty.

// Called by the local response path. A pending task first reports 202, then
// the completion path replaces it with 200 or 503.


} // namespace asar::lobby_outbound

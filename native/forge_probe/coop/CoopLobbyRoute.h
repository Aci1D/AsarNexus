#pragma once
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>

namespace asar::lobby_route {
inline int HexNibble(char c) noexcept {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

inline bool ParseHexByte(const char* text, unsigned char& out) noexcept {
    const int hi = HexNibble(text[0]);
    const int lo = HexNibble(text[1]);
    if (hi < 0 || lo < 0) return false;
    out = static_cast<unsigned char>((hi << 4) | lo);
    return true;
}

inline bool MatchRoutePrefix(const char* path, const char*& id) noexcept {
    if (!path) return false;
    constexpr const char* kPrefixes[]{
        "/h5pc/lobbies/",
        "/h5pc/lobby/",
        "/lobbies/",
        "/lobby/",
    };
    for (const auto* prefix : kPrefixes) {
        const auto len = strlen(prefix);
        if (strncmp(path, prefix, len) == 0) {
            id = path + len;
            return true;
        }
    }
    return false;
}

inline bool TryParseDashedGuid(const char* id, GUID& guid) noexcept {
    guid = {};
    if (!id) return false;
    for (size_t i = 0; i < 36; ++i) {
        if (!id[i]) return false;
        const bool dash = i == 8 || i == 13 || i == 18 || i == 23;
        if (dash ? (id[i] != '-') : (HexNibble(id[i]) < 0)) return false;
    }
    unsigned char b[16]{};
    if (!ParseHexByte(id + 0, b[0]) || !ParseHexByte(id + 2, b[1]) ||
        !ParseHexByte(id + 4, b[2]) || !ParseHexByte(id + 6, b[3]) ||
        !ParseHexByte(id + 9, b[4]) || !ParseHexByte(id + 11, b[5]) ||
        !ParseHexByte(id + 14, b[6]) || !ParseHexByte(id + 16, b[7]) ||
        !ParseHexByte(id + 19, b[8]) || !ParseHexByte(id + 21, b[9]) ||
        !ParseHexByte(id + 24, b[10]) || !ParseHexByte(id + 26, b[11]) ||
        !ParseHexByte(id + 28, b[12]) || !ParseHexByte(id + 30, b[13]) ||
        !ParseHexByte(id + 32, b[14]) || !ParseHexByte(id + 34, b[15]))
        return false;
    bool nonZero = false;
    for (const auto byte : b) nonZero |= byte != 0;
    if (!nonZero) return false;
    guid.Data1 = (static_cast<unsigned long>(b[0]) << 24) |
                 (static_cast<unsigned long>(b[1]) << 16) |
                 (static_cast<unsigned long>(b[2]) << 8) |
                 static_cast<unsigned long>(b[3]);
    guid.Data2 = static_cast<unsigned short>((b[4] << 8) | b[5]);
    guid.Data3 = static_cast<unsigned short>((b[6] << 8) | b[7]);
    memcpy(guid.Data4, b + 8, 8);
    return true;
}

inline bool TryParsePartyRoute(const char* path, GUID& party, const char*& suffix) noexcept {
    party = {};
    suffix = nullptr;
    const char* id{};
    if (!MatchRoutePrefix(path, id)) return false;
    const bool braces = *id == '{';
    if (braces) ++id;
    GUID parsed{};
    if (!TryParseDashedGuid(id, parsed)) return false;
    id += 36;
    if (braces && *id++ != '}') return false;
    if (*id != 0 && *id != '/' && *id != '?') return false;
    party = parsed;
    suffix = id;
    return true;
}

inline bool TryParseJoinPartyGuid(const char* path, GUID& party) noexcept {
    const char* suffix{};
    if (!TryParsePartyRoute(path, party, suffix) || !suffix) return false;
    if (_strnicmp(suffix, "/players/", 9) == 0 && suffix[9] != 0 && suffix[9] != '?')
        return true;
    return _strnicmp(suffix, "/join", 5) == 0 &&
        (suffix[5] == 0 || suffix[5] == '?');
}

// Match a complete GUID segment, never a textual prefix or a later occurrence
// of the authorized party. Request type and method are checked separately.
inline bool MatchesParty(const char* path, const GUID& party) noexcept {
    const char* id{};
    if (!MatchRoutePrefix(path, id)) return false;
    const bool braces = *id == '{';
    if (braces) ++id;
    char expected[37]{};
    const auto written = sprintf_s(expected, sizeof(expected),
        "%08lx-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x",
        party.Data1, party.Data2, party.Data3,
        party.Data4[0], party.Data4[1], party.Data4[2], party.Data4[3],
        party.Data4[4], party.Data4[5], party.Data4[6], party.Data4[7]);
    if (written != 36) return false;
    for (size_t i = 0; i < 36; ++i) {
        auto value = id[i];
        if (!value) return false;
        if (value >= 'A' && value <= 'F') value = static_cast<char>(value + ('a' - 'A'));
        if (value != expected[i]) return false;
    }
    id += 36;
    if (braces && *id++ != '}') return false;
    return *id == 0 || *id == '/' || *id == '?';
}

inline bool HostEqualsIgnoreCase(const char* host, const char* expected) noexcept {
    if (!host || !expected) return false;
    const auto expectedLen = strlen(expected);
    const auto actualLen = strnlen_s(host, 128);
    if (actualLen != expectedLen) return false;
    return _strnicmp(host, expected, expectedLen) == 0;
}

inline bool IsLobbyServiceHost(const char* host) noexcept {
    return HostEqualsIgnoreCase(host, "lobby.svc.halowaypoint.com") ||
        HostEqualsIgnoreCase(host, "lobbies.svc.halowaypoint.com");
}

// Only an explicit lobby command for one non-empty Party is part of the
// locally authoritative control plane. Prelobby/settings/profile traffic and
// non-Party lobby routes stay on their native path.
inline bool IsLobbyControlRoute(const char* path, const char* host,
    unsigned int method, GUID* party = nullptr) noexcept {
    if (method != 2 || !path || !IsLobbyServiceHost(host)) return false;
    GUID parsed{};
    const char* suffix{};
    if (!TryParsePartyRoute(path, parsed, suffix)) return false;
    if (party) *party = parsed;
    return true;
}

// Hopper definition referenced by the one ArenaHoppers entry the room projects
// (FP-1A.1). Only this id is answered locally; any other hopper keeps its
// native route.
inline constexpr char LocalHopperId[] = "123de4a1-4132-4aef-9ff5-b9a539b0510a";

// GET /h5pc/lobbies/{party}/hoppers/{LocalHopperId}, nothing else.
// OnlineURI GET is 0; the ServiceFile Dispatcher::Send caller uses 1.
// Accept both only for this immutable resource. The remaining checks require
// the lobby service host, the plural h5pc prefix, a dashed GUID without
// braces, and no extra segment, query, fragment or percent-encoding.
inline bool IsLobbyHopperGetRoute(const char* path, const char* host,
    unsigned int method, GUID* party = nullptr) noexcept {
    if ((method != 0 && method != 1) || !path || !IsLobbyServiceHost(host)) return false;
    constexpr char prefix[] = "/h5pc/lobbies/";
    if (strncmp(path, prefix, sizeof(prefix) - 1) != 0 ||
        path[sizeof(prefix) - 1] == '{')
        return false;
    for (const char* p = path; *p; ++p)
        if (*p == '%' || *p == '?' || *p == '#' || *p == '\\') return false;
    GUID parsed{};
    const char* suffix{};
    if (!TryParsePartyRoute(path, parsed, suffix) || !suffix) return false;
    constexpr char segment[] = "/hoppers/";
    constexpr size_t segmentLen = sizeof(segment) - 1;
    constexpr size_t idLen = sizeof(LocalHopperId) - 1;
    if (strncmp(suffix, segment, segmentLen) != 0 ||
        strnlen_s(suffix + segmentLen, idLen + 1) != idLen ||
        _strnicmp(suffix + segmentLen, LocalHopperId, idLen) != 0)
        return false;
    if (party) *party = parsed;
    return true;
}

inline bool IsLowerHex(char c) noexcept {
    return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
}

struct JoinHandleRoute {
    uint64_t xuid;
    unsigned char handle[16];
};

inline bool TryParseXuidSegment(const char*& p, uint64_t& xuid) noexcept {
    constexpr char kXuidPrefix[] = "xuid(";
    constexpr size_t kXuidPrefixLen = sizeof(kXuidPrefix) - 1;
    if (!p || strncmp(p, kXuidPrefix, kXuidPrefixLen) != 0) return false;
    p += kXuidPrefixLen;
    if (*p < '1' || *p > '9') return false;
    uint64_t parsed = 0;
    for (size_t digits = 0; *p >= '0' && *p <= '9'; ++p, ++digits) {
        const auto digit = static_cast<uint64_t>(*p - '0');
        if (digits == 20 || parsed > (UINT64_MAX - digit) / 10) return false;
        parsed = parsed * 10 + digit;
    }
    if (*p != ')') return false;
    ++p;
    xuid = parsed;
    return true;
}

inline bool TryParseLowerHexHandle(const char*& p, unsigned char (&handle)[16]) noexcept {
    if (!p) return false;
    for (size_t i = 0; i < 16; ++i) {
        if (!IsLowerHex(p[i * 2]) || !IsLowerHex(p[i * 2 + 1]) ||
            !ParseHexByte(p + i * 2, handle[i]))
            return false;
    }
    p += 32;
    return true;
}

// Lobby_RegisterJoinLobbyHandle sent by NetJoinLanSession (FP C1):
// PUT /h5pc/handles/{handle}/players/xuid(N) (live xboxservices.config order)
// or legacy /h5pc/lobby(ies)/players/xuid(N)/handles/{handle}, no body.
// Only the canonical forms are local: a nonzero decimal XUID without leading
// zeros and a 32-character lowercase hex handle as issued by op39 action 35,
// then end of path. Any other byte, segment, query or encoding is not this route.
inline bool TryParseJoinHandleRoute(const char* path, const char* host,
    unsigned int method, JoinHandleRoute* route = nullptr) noexcept {
    if (method != 2 || !path || !IsLobbyServiceHost(host)) return false;
    uint64_t xuid = 0;
    unsigned char handle[16]{};
    constexpr char kHandleFirstPrefix[] = "/h5pc/handles/";
    constexpr size_t kHandleFirstPrefixLen = sizeof(kHandleFirstPrefix) - 1;
    if (strncmp(path, kHandleFirstPrefix, kHandleFirstPrefixLen) == 0) {
        const char* p = path + kHandleFirstPrefixLen;
        if (!TryParseLowerHexHandle(p, handle)) return false;
        constexpr char kPlayersSeg[] = "/players/";
        constexpr size_t kPlayersSegLen = sizeof(kPlayersSeg) - 1;
        if (strncmp(p, kPlayersSeg, kPlayersSegLen) != 0) return false;
        p += kPlayersSegLen;
        if (!TryParseXuidSegment(p, xuid) || *p != 0) return false;
    } else {
        constexpr const char* kPrefixes[]{
            "/h5pc/lobby/players/",
            "/h5pc/lobbies/players/",
        };
        const char* p = nullptr;
        for (const auto* prefix : kPrefixes) {
            const auto len = strlen(prefix);
            if (strncmp(path, prefix, len) == 0) {
                p = path + len;
                break;
            }
        }
        if (!TryParseXuidSegment(p, xuid)) return false;
        constexpr char kHandlesSeg[] = "/handles/";
        constexpr size_t kHandlesSegLen = sizeof(kHandlesSeg) - 1;
        if (strncmp(p, kHandlesSeg, kHandlesSegLen) != 0) return false;
        p += kHandlesSegLen;
        if (!TryParseLowerHexHandle(p, handle) || *p != 0) return false;
    }
    if (route) {
        route->xuid = xuid;
        memcpy(route->handle, handle, sizeof(handle));
    }
    return true;
}

// Lobby_GameConnection WebSocket/AMQP topic (FP C4):
// Listen/Stop topic PUT /h5pc/gamesession/{gameSessionId} (plus plural/session
// host aliases), no %/?#\{}, exact non-zero dashed GUID ending at NUL.
inline bool TryParseGameConnectionRoute(const char* path, const char* host,
    unsigned int method, GUID* gameSessionId = nullptr) noexcept {
    if (method != 2 || !path || !IsLobbyServiceHost(host)) return false;
    for (const char* c = path; *c; ++c)
        if (*c == '%' || *c == '?' || *c == '#' || *c == '\\' || *c == '{' || *c == '}')
            return false;
    constexpr const char* kPrefixes[]{
        "/h5pc/gamesession/",
        "/h5pc/gamesessions/",
        "/h5pc/sessions/",
        "/h5pc/session/",
    };
    const char* id = nullptr;
    for (const auto* prefix : kPrefixes) {
        const auto len = strlen(prefix);
        if (strncmp(path, prefix, len) == 0) {
            id = path + len;
            break;
        }
    }
    GUID parsed{};
    if (!id || !TryParseDashedGuid(id, parsed) || id[36] != 0) return false;
    if (gameSessionId) *gameSessionId = parsed;
    return true;
}

inline bool HasNonEmptySegmentBefore(const char* start, const char* needle) noexcept {
    if (!start || *start == 0 || *start == '/') return false;
    const auto needleLen = strlen(needle);
    for (const char* p = start; *p != 0 && *p != '?' && *p != '#'; ++p) {
        if (_strnicmp(p, needle, needleLen) == 0) {
            const char tail = p[needleLen];
            return tail != 0 && tail != '/' && tail != '?' && tail != '#';
        }
    }
    return false;
}

inline bool IsRegisterJoinHandleRoute(const char* path, const char* host,
    unsigned int method) noexcept {
    if ((method != 2 && method != 3) || !path || !IsLobbyServiceHost(host))
        return false;
    constexpr const char* kHandlePrefixes[]{
        "/h5pc/handles/",
        "/handles/",
    };
    for (const auto* prefix : kHandlePrefixes) {
        const auto len = strlen(prefix);
        if (_strnicmp(path, prefix, len) == 0)
            return HasNonEmptySegmentBefore(path + len, "/players/");
    }
    constexpr const char* kPlayerPrefixes[]{
        "/h5pc/lobby/players/",
        "/h5pc/lobbies/players/",
        "/lobby/players/",
        "/lobbies/players/",
    };
    for (const auto* prefix : kPlayerPrefixes) {
        const auto len = strlen(prefix);
        if (_strnicmp(path, prefix, len) == 0)
            return HasNonEmptySegmentBefore(path + len, "/handles/");
    }
    return false;
}

// Any RegisterJoinLobbyHandle-shaped request. In local lobby mode all of them
// are answered locally: only the canonical, granted form (TryParseJoinHandleRoute
// plus op39 action 35) receives 200; every other shape is a local 503 and never
// reaches the public lobby host.
inline bool IsLobbyJoinHandleRoute(const char* path, const char* host,
    unsigned int method) noexcept {
    return IsRegisterJoinHandleRoute(path, host, method);
}

// Every route the local lobby plane answers: Party control (PUT/POST), the
// projected hopper definition (GET) and LAN join handles (PUT).
// Settings/profile/prelobby stay native.
inline bool IsLocallyAnsweredLobbyRoute(const char* path, const char* host,
    unsigned int method, GUID* party = nullptr) noexcept {
    return IsLobbyControlRoute(path, host, method, party) ||
        IsLobbyHopperGetRoute(path, host, method, party) ||
        IsLobbyJoinHandleRoute(path, host, method);
}

// ---------------------------------------------------------------------------
// E-01 Unified Send / Listen / Stop Scope Routing Table (02 §5.2)
// Shared directly between CoopLobbyHooks.cpp and native/tests/LobbyTransport.cpp.
// ---------------------------------------------------------------------------
enum class LobbyGrantScopeKind : uint8_t {
    None = 0,
    RoomBound = 1,
    LocalStandby = 2,
};

// Accessed under the source hook's lock. The manager GUID comes from the
// Wrapper export, so this check is independent of the main-thread sample.
struct LocalPartyOrigin {
    bool localPartyOriginActive{};
    GUID lastForeignSetParty{};

    void Created() noexcept {
        localPartyOriginActive = true;
        lastForeignSetParty = {};
    }

    bool Set(const GUID& party, bool authorizedPendingJoin) noexcept {
        if (authorizedPendingJoin) return false;
        localPartyOriginActive = false;
        lastForeignSetParty = party;
        return true;
    }

    bool Matches(const GUID& managerParty, const GUID& routeParty) const noexcept {
        return localPartyOriginActive && MayOwnStandby(managerParty) &&
            InlineIsEqualGUID(managerParty, routeParty);
    }

    bool MayOwnStandby(const GUID& party) const noexcept {
        return !InlineIsEqualGUID(party, GUID{}) && !InlineIsEqualGUID(party, lastForeignSetParty);
    }
};

enum class LobbySendDisposition : uint8_t {
    PassThrough = 0,        // Unrelated/official route stays on native ServiceLink
    WrapActiveGrant = 1,    // Owned active grant Party or matching issued JoinHandle
    WrapPendingTarget = 2,  // Authorized pending target or proven locally created Party
    WrapRejectLocal503 = 3, // Controlled RoomBound namespace violation -> local 503 (zero public leak)
};

enum class LobbyListenDisposition : uint8_t {
    PassThrough = 0,
    LocalActiveGrant = 1,
    LocalPending = 2,
};

enum class GameSessionDisposition : uint8_t {
    PassThrough = 0,
    LocalOwned = 1,      // Active or historical local GameSession grant
    LocalRoomGrace = 2,  // RoomBound coop lobby grant active (zero public leak during handoff)
};

constexpr LobbySendDisposition DecideJoinHandleSend(
    bool hasMatchingIssuedHandle,
    LobbyGrantScopeKind lobbyScope) noexcept {
    if (hasMatchingIssuedHandle) return LobbySendDisposition::WrapActiveGrant;
    return lobbyScope == LobbyGrantScopeKind::RoomBound
        ? LobbySendDisposition::WrapRejectLocal503
        : LobbySendDisposition::PassThrough;
}

constexpr LobbySendDisposition DecidePartySend(
    bool matchesActiveGrantParty,
    bool matchesPendingJoinTargetParty,
    bool matchesProvenLocalCreatedParty,
    bool isLocalHopperGet,
    unsigned int method,
    LobbyGrantScopeKind lobbyScope) noexcept {
    if (matchesActiveGrantParty) return LobbySendDisposition::WrapActiveGrant;
    if (isLocalHopperGet) {
        return lobbyScope != LobbyGrantScopeKind::None
            ? LobbySendDisposition::WrapRejectLocal503
            : LobbySendDisposition::PassThrough;
    }
    if (method == 2u && (matchesPendingJoinTargetParty || matchesProvenLocalCreatedParty)) {
        return LobbySendDisposition::WrapPendingTarget;
    }
    return LobbySendDisposition::PassThrough;
}

constexpr LobbyListenDisposition DecidePartyListen(
    bool matchesActiveGrantParty,
    bool matchesPendingJoinTargetParty,
    bool matchesProvenLocalCreatedParty,
    unsigned int method) noexcept {
    if (method != 2u) return LobbyListenDisposition::PassThrough;
    if (matchesActiveGrantParty) return LobbyListenDisposition::LocalActiveGrant;
    if (matchesPendingJoinTargetParty || matchesProvenLocalCreatedParty) {
        return LobbyListenDisposition::LocalPending;
    }
    return LobbyListenDisposition::PassThrough;
}

constexpr GameSessionDisposition DecideGameSessionListen(
    bool activeGameGrant,
    LobbyGrantScopeKind lobbyScope) noexcept {
    if (activeGameGrant) return GameSessionDisposition::LocalOwned;
    return lobbyScope == LobbyGrantScopeKind::RoomBound
        ? GameSessionDisposition::LocalRoomGrace
        : GameSessionDisposition::PassThrough;
}

constexpr GameSessionDisposition DecideGameSessionStop(
    bool activeGameGrant,
    bool historicalLocalGameGrant,
    LobbyGrantScopeKind lobbyScope) noexcept {
    if (activeGameGrant || historicalLocalGameGrant) return GameSessionDisposition::LocalOwned;
    return lobbyScope == LobbyGrantScopeKind::RoomBound
        ? GameSessionDisposition::LocalRoomGrace
        : GameSessionDisposition::PassThrough;
}
} // namespace asar::lobby_route

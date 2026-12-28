#pragma once

#include "AbiContracts.h"
#include <cstring>

namespace dsprobe {
struct ProtocolTicket {
    uint64_t hostObject{};
    uint8_t gameId[16]{};
    uint8_t enabled{};
    uint8_t peerCount{};
    uint8_t peerIpv4s[4][4]{};
};

inline bool validIpv4Octets(const uint8_t ip[4]) noexcept {
    return ip[0] != 0 && ip[0] < 224;
}

inline bool TicketMatchesSession(const ProtocolTicket& ticket, uint32_t lifecycle,
    uint64_t gsg, const uint8_t (&gameId)[16]) noexcept {
    return ticket.enabled && ticket.peerCount >= 1 && ticket.peerCount <= 4 &&
        gsg && gsg == ticket.hostObject && lifecycle >= 12 && lifecycle <= 17 &&
        memcmp(gameId, ticket.gameId, 16) == 0;
}

inline bool TicketAllowsPeer(const ProtocolTicket& ticket, const uint8_t ip[4],
    bool anyUnicast, uint32_t lifecycle, uint64_t gsg, const uint8_t (&gameId)[16]) noexcept {
    if (!TicketMatchesSession(ticket, lifecycle, gsg, gameId) || !validIpv4Octets(ip)) return false;
    if (anyUnicast) return true;
    for (uint8_t i = 0; i < ticket.peerCount; ++i)
        if (memcmp(ip, ticket.peerIpv4s[i], 4) == 0) return true;
    return false;
}

inline bool DecodeProtocolTicket(
    const void* data,
    size_t bytes,
    uint64_t expectedCreation,
    uint32_t expectedPid,
    uint64_t liveGsg, const unsigned char (&liveId)[16],
    ProtocolTicket& parsed,
    uint64_t& sequence) noexcept {
    parsed = {};
    sequence = 0;
    if (!data) return false;
    constexpr uint8_t zeroIp[4]{};
    constexpr uint8_t loopback[4] = {127, 0, 0, 1};

    if (bytes == sizeof(ProtocolCommand)) {
        ProtocolCommand command{};
        memcpy(&command, data, sizeof(command));
        if (command.magic != 0x31435344 || command.version != 1 || command.bytes != bytes ||
            command.pid != expectedPid || command.creation != expectedCreation ||
            command.enabled > 1 || command.reserved != 0)
            return false;
        sequence = command.sequence;
        if (!command.enabled)
            return memcmp(command.peerIpv4, zeroIp, 4) == 0;
        if (memcmp(command.peerIpv4, loopback, 4) != 0 ||
            !command.hostObject || command.hostObject != liveGsg ||
            memcmp(command.gameId, liveId, 16) != 0)
            return false;
        parsed.hostObject = command.hostObject;
        memcpy(parsed.gameId, command.gameId, 16);
        parsed.enabled = 1;
        parsed.peerCount = 1;
        memcpy(parsed.peerIpv4s[0], loopback, 4);
        return true;
    }

    if (bytes == sizeof(ProtocolCommandV2)) {
        ProtocolCommandV2 command{};
        memcpy(&command, data, sizeof(command));
        if (command.magic != 0x31435344 || command.version != 2 || command.bytes != bytes ||
            command.pid != expectedPid || command.creation != expectedCreation ||
            command.enabled > 1 || command.peerCount > 4 || command.reserved != 0)
            return false;
        sequence = command.sequence;
        if (!command.enabled) {
            if (command.peerCount != 0) return false;
            for (int i = 0; i < 4; ++i) {
                if (memcmp(command.peerIpv4s[i], zeroIp, 4) != 0) return false;
            }
            return true;
        }
        if (command.peerCount == 0 || !command.hostObject || command.hostObject != liveGsg ||
            memcmp(command.gameId, liveId, 16) != 0)
            return false;
        for (uint32_t i = 0; i < command.peerCount; ++i) {
            if (!validIpv4Octets(command.peerIpv4s[i])) return false;
            for (uint32_t j = 0; j < i; ++j) {
                if (memcmp(command.peerIpv4s[i], command.peerIpv4s[j], 4) == 0) return false;
            }
        }
        for (uint32_t i = command.peerCount; i < 4; ++i) {
            if (memcmp(command.peerIpv4s[i], zeroIp, 4) != 0) return false;
        }
        parsed.hostObject = command.hostObject;
        memcpy(parsed.gameId, command.gameId, 16);
        parsed.enabled = 1;
        parsed.peerCount = static_cast<uint8_t>(command.peerCount);
        memcpy(parsed.peerIpv4s, command.peerIpv4s, sizeof(parsed.peerIpv4s));
        return true;
    }

    return false;
}
} // namespace dsprobe

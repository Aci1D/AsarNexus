#pragma once
#include "DsProbe.h"
#include <cstring>

namespace dsprobe::platform_wire {
void servePlatformConnection(HANDLE pipe, uint64_t creation, DWORD headerTimeout) noexcept;
inline bool validExpectation(const Expectation& pending) noexcept {
    if(pending.count<1||pending.count>4||pending.reserved||pending.reserved2||pending.interval!=1000||pending.activity!=1||
        !pending.starter||!pending.scenario[0]||pending.scenario[259])return false;
    bool leader=false;
    for(uint32_t i=0;i<4;++i){
        if(i<pending.count){
            if(!pending.xuids[i]||(i&&pending.xuids[i]<=pending.xuids[i-1]))return false;
            if(pending.xuids[i]==pending.starter)leader=true;
        }else if(pending.xuids[i]!=0)return false;
    }
    return leader;
}
inline bool validRuntimeRoster(const Expectation& base, const Expectation& next) noexcept {
    if (!validExpectation(next) || memcmp(next.party, base.party, 16) ||
        next.interval != base.interval || next.activity != base.activity ||
        next.starter != base.starter || next.count > base.count) return false;
    uint32_t i = 0;
    for (uint32_t j = 0; j < base.count && i < next.count; ++j)
        if (next.xuids[i] == base.xuids[j]) ++i;
    return i == next.count;
}
inline bool validRuntimeUpdateExpectation(const Expectation& base, const Expectation& next) noexcept {
    return validRuntimeRoster(base, next) && !memcmp(next.match, base.match, 16) &&
        next.mapId == base.mapId && !strncmp(next.scenario, base.scenario, sizeof(next.scenario));
}
inline bool validMissionAdvanceExpectation(const Expectation& base, const Expectation& next) noexcept {
    constexpr unsigned char zero[16]{};
    return validRuntimeRoster(base, next) && memcmp(next.match, zero, sizeof(zero)) &&
        memcmp(next.match, base.match, sizeof(zero));
}
inline bool protocolStateMatchesExpectation(const HeaderV4Tail& tail,uint64_t gsg,const unsigned char gameId[16],const ProtocolAppliedState& ps) noexcept {
    if(!tail.expectedProtocolEnabled)return ps.enabled==0;
    if(!ps.enabled||ps.hostObject!=gsg||memcmp(ps.gameId,gameId,16)!=0)return false;
    if(ps.appliedSequence<tail.expectedProtocolSequence)return false;
    if(tail.expectedPeerCount==0||tail.expectedPeerCount>4||ps.peerCount!=tail.expectedPeerCount)return false;
    return memcmp(ps.peerIpv4s,tail.expectedPeerIpv4s,static_cast<size_t>(ps.peerCount)*4)==0;
}

inline void fillProtocolAck(const HeaderV4& request, const ProtocolAppliedState& state, AckV4& ack) noexcept {
    ack.protocolSequence = state.appliedSequence;
    ack.protocolEnabled = state.enabled;
    ack.protocolPeerCount = state.peerCount;
    ack.protocolReserved = 0;
    memcpy(ack.protocolPeers, state.peerIpv4s, sizeof(ack.protocolPeers));
    ack.protocolMatchedFlags = ack.base.error == 0 &&
        protocolStateMatchesExpectation(request.tail, request.base.gsg, request.base.gameId, state) ? 1u : 0u;
}
} // namespace dsprobe::platform_wire

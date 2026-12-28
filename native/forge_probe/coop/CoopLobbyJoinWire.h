#pragma once
#include <windows.h>
#include <cstddef>
#include <cstdint>
#include <cstring>

// CompactBinary v2 JoinLobbyResponse { f0 INT32 status=0, f1 INT32 nonce }.
// RoomService owns the nonce; this transport encoder adds no room facts.
struct CoopAcceptedJoinBody {
    unsigned char bytes[10]{};
    size_t size{};
};
inline CoopAcceptedJoinBody EncodeCoopAcceptedJoin(int32_t nonce) noexcept {
    CoopAcceptedJoinBody out{};
    out.bytes[1]=0x10;out.bytes[2]=0;out.bytes[3]=0x30;
    size_t cursor=4;
    auto value=nonce<0?static_cast<uint64_t>(-static_cast<int64_t>(nonce)*2-1):
        static_cast<uint64_t>(nonce)*2;
    do {
        auto next=static_cast<unsigned char>(value&0x7f);
        value>>=7;
        if(value)next|=0x80;
        out.bytes[cursor++]=next;
    }while(value);
    out.bytes[cursor++]=0;
    out.bytes[0]=static_cast<unsigned char>(cursor-1);
    out.size=cursor;
    return out;
}

// CompactBinary v2 RegisterJoinLobbyHandleResponse { f0 INT32 joinLobbyError,
// f1 GUID lobbyId { f0 UINT32 Data1, f1 UINT16 Data2, f2 UINT16 Data3,
// f3 UINT64 Data4 } }. Only the success answer exists locally: error 0 and
// every zero GUID field are omitted, as the Corinth writer does. Golden
// vectors: evidence/FP-20261114-c1-lan-join/joinhandle-response-vectors.json.
struct CoopJoinHandleBody {
    unsigned char bytes[32]{};
    size_t size{};
};
inline CoopJoinHandleBody EncodeCoopJoinHandleAccepted(const GUID& lobbyId) noexcept {
    unsigned char guid[26]{};
    size_t inner=0;
    const auto field=[&](unsigned char header,uint64_t value) noexcept {
        if(!value)return;
        guid[inner++]=header;
        do {
            auto next=static_cast<unsigned char>(value&0x7f);
            value>>=7;
            if(value)next|=0x80;
            guid[inner++]=next;
        }while(value);
    };
    uint64_t data4{};memcpy(&data4,lobbyId.Data4,sizeof(data4));
    field(0x05,lobbyId.Data1);field(0x24,lobbyId.Data2);
    field(0x44,lobbyId.Data3);field(0x66,data4);
    guid[inner++]=0;
    CoopJoinHandleBody out{};
    size_t cursor=1;
    out.bytes[cursor++]=0x2a;
    out.bytes[cursor++]=static_cast<unsigned char>(inner);
    memcpy(out.bytes+cursor,guid,inner);cursor+=inner;
    out.bytes[cursor++]=0;
    out.bytes[0]=static_cast<unsigned char>(cursor-1);
    out.size=cursor;
    return out;
}

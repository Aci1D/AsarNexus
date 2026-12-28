#pragma once
#include <cstdint>
#include <limits>

// Process-local identity lifetime. A logout, XUID change or failed identity
// read retires queued commands even when the same XUID signs in again.
struct CoopIdentityState {
    uint64_t revision{},xuid{};
    uint32_t signedIn{},error{};
    bool exhausted{};
    uint64_t observe(uint64_t nextXuid,uint32_t nextSignedIn,uint32_t nextError) noexcept {
        if(exhausted)return 0;
        if(!revision||xuid!=nextXuid||signedIn!=nextSignedIn||error!=nextError){
            if(revision==std::numeric_limits<uint64_t>::max()){exhausted=true;return 0;}
            ++revision;
        }
        xuid=nextXuid;signedIn=nextSignedIn;error=nextError;return revision;
    }
    bool permits(uint64_t expectedXuid,uint64_t expectedRevision) const noexcept {
        return !exhausted&&signedIn&&error==0&&expectedXuid!=0&&expectedRevision!=0&&
            xuid==expectedXuid&&revision==expectedRevision;
    }
};

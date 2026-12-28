#include "DsProbe.h"
#include "DsPlatformValidation.h"
#include "DsSelectionObserver.h"
#include "DsStateEvents.h"
#include <cstring>
#include <cstdio>

namespace dsprobe {
namespace {
using namespace platform_wire;
// Before the first protocol command on revision 1, startup GSG churn may rebind
// identical input; once armed, revisions are bound to this process and GSG.
constexpr uint32_t kMaximumBody = kMaximumPlatformBodyBytes;
SRWLOCK gate=SRWLOCK_INIT;
Header active{};
Expectation expected{};
unsigned char heartbeat[kMaximumBody]{}, settings[kMaximumBody]{};
unsigned char frozenCampaignWire[kMaximumBody]{};
size_t frozenCampaignWireBytes{};
DecodedCampaignVariant frozenVariant{};
bool campaignSeeded{};
int startupResumeSlot{-1};
volatile LONG parsedFlags{};
uint64_t appliedRosterRevision{};
bool connected{};
bool settingsReadback{};
struct Member {uint64_t key,xuid;unsigned char party[16];uint16_t team;bool noTeam;double mmr;bool noMmr;uint8_t keyId;};
struct Roster {uint64_t count{};Member members[4]{};unsigned char match[16]{};};
Roster expectedRoster{};
bool readVarUInt(const unsigned char* data,size_t& pos,size_t end,uint64_t& value) noexcept {
    value=0;
    for(int shift=0;shift<64;shift+=7) {
        if(pos>=end)return false;
        const unsigned char b=data[pos++];
        value|=static_cast<uint64_t>(b&0x7Fu)<<shift;
        if((b&0x80u)==0)return true;
    }
    return false;
}
bool skipBondValue(const unsigned char* data,size_t& pos,size_t end,unsigned char type,int depth) noexcept {
    if(depth>24)return false;
    uint64_t count{};
    switch(type) {
    case 2: case 3: case 14:
        if(pos>=end)return false;
        ++pos; return true;
    case 4: case 5: case 6: case 15: case 16: case 17:
        return readVarUInt(data,pos,end,count);
    case 8:
        if(end-pos<8)return false;
        pos+=8; return true;
    case 9:
        if(!readVarUInt(data,pos,end,count)||count>end-pos)return false;
        pos+=static_cast<size_t>(count); return true;
    case 18:
        if(!readVarUInt(data,pos,end,count)||count>(end-pos)/2)return false;
        pos+=static_cast<size_t>(count)*2; return true;
    case 10:
        if(!readVarUInt(data,pos,end,count)||count==0||count>end-pos)return false;
        pos+=static_cast<size_t>(count); return true;
    case 11: case 12: {
        if(pos>=end)return false;
        const unsigned char head=data[pos++];
        const unsigned char elemType=head&31u;
        const unsigned char packed=head>>5;
        if(packed)count=packed-1; else if(!readVarUInt(data,pos,end,count))return false;
        if(count>512)return false;
        for(uint64_t i=0;i<count;++i)if(!skipBondValue(data,pos,end,elemType,depth+1))return false;
        return true;
    }
    case 13: {
        if(end-pos<2)return false;
        const unsigned char kt=data[pos++], vt=data[pos++];
        if(!readVarUInt(data,pos,end,count)||count>512)return false;
        for(uint64_t i=0;i<count;++i)if(!skipBondValue(data,pos,end,kt,depth+1)||!skipBondValue(data,pos,end,vt,depth+1))return false;
        return true;
    }
    default: return false;
    }
}
bool findStructField(const unsigned char* data,size_t frameStart,size_t frameEnd,uint16_t targetId,
    unsigned char& outType,size_t& outStart,size_t& outEnd) noexcept {
    size_t pos=frameStart;
    uint64_t bodyLen{};
    if(!readVarUInt(data,pos,frameEnd,bodyLen)||bodyLen==0||bodyLen>frameEnd-pos)return false;
    const size_t structEnd=pos+static_cast<size_t>(bodyLen);
    while(pos<structEnd) {
        const unsigned char head=data[pos++];
        if(head==0)return false;
        if(head==1)continue;
        uint16_t id=head>>5;
        const unsigned char type=head&31u;
        if(id==6){if(pos>=structEnd)return false;id=data[pos++];}
        else if(id==7){if(structEnd-pos<2)return false;id=static_cast<uint16_t>(data[pos])|(static_cast<uint16_t>(data[pos+1])<<8);pos+=2;}
        const size_t valStart=pos;
        if(!skipBondValue(data,pos,structEnd,type,1))return false;
        if(id==targetId){outType=type;outStart=valStart;outEnd=pos;return true;}
    }
    return false;
}
bool extractSingleNullableStruct(const unsigned char* data,size_t listStart,size_t listEnd,size_t& outStart,size_t& outEnd) noexcept {
    if(listStart>=listEnd)return false;
    size_t pos=listStart;
    const unsigned char head=data[pos++];
    const unsigned char elemType=head&31u;
    const unsigned char packed=head>>5;
    uint64_t count=packed?(packed-1):0;
    if(!packed&&!readVarUInt(data,pos,listEnd,count))return false;
    if(elemType!=10||count!=1)return false;
    outStart=pos;
    if(!skipBondValue(data,pos,listEnd,10,1)||pos!=listEnd)return false;
    outEnd=pos;
    return outEnd>outStart;
}
bool tryExtractMatchCampaignStateWire(const unsigned char* matchBytes,size_t matchLen,const unsigned char** outPtr,size_t* outSize) noexcept {
    *outPtr=nullptr;*outSize=0;
    unsigned char uiType{};size_t uiListStart{},uiListEnd{},uiStart{},uiEnd{};
    if(!findStructField(matchBytes,0,matchLen,20,uiType,uiListStart,uiListEnd)||uiType!=11)return false;
    if(!extractSingleNullableStruct(matchBytes,uiListStart,uiListEnd,uiStart,uiEnd))return false;
    unsigned char cdType{};size_t cdListStart{},cdListEnd{},cdStart{},cdEnd{};
    if(!findStructField(matchBytes,uiStart,uiEnd,0,cdType,cdListStart,cdListEnd)||cdType!=11)return false;
    if(!extractSingleNullableStruct(matchBytes,cdListStart,cdListEnd,cdStart,cdEnd))return false;
    *outPtr=matchBytes+cdStart;*outSize=cdEnd-cdStart;
    return true;
}
bool readRoster(const void* response,Roster* out) noexcept {
    __try {
        const auto* bytes=static_cast<const unsigned char*>(response);
        out->count=*reinterpret_cast<const uint64_t*>(bytes+8);
        if(out->count<1||out->count>4)return false;
        memcpy(out->match,bytes+0x18,16);
        auto* head=*reinterpret_cast<const unsigned char* const*>(bytes);
        auto* node=*reinterpret_cast<const unsigned char* const*>(head);
        for(uint64_t i=0;i<out->count;++i){
            if(node==head||node[0x19])return false;
            auto& m=out->members[i];m.key=*reinterpret_cast<const uint64_t*>(node+0x20);
            const auto* value=node+0x28;m.xuid=*reinterpret_cast<const uint64_t*>(value);
            memcpy(m.party,value+8,16);m.team=*reinterpret_cast<const uint16_t*>(value+0x18);m.noTeam=value[0x1a]!=0;
            m.mmr=*reinterpret_cast<const double*>(value+0x20);m.noMmr=value[0x28]!=0;m.keyId=value[0x30];
            if(m.key!=m.xuid)return false;
            auto* right=*reinterpret_cast<const unsigned char* const*>(node+0x10);
            if(!right[0x19]){node=right;while(!(*reinterpret_cast<const unsigned char* const*>(node))[0x19])node=*reinterpret_cast<const unsigned char* const*>(node);}
            else {auto* parent=*reinterpret_cast<const unsigned char* const*>(node+8);
                unsigned guard=0;while(!parent[0x19]&&node==*reinterpret_cast<const unsigned char* const*>(parent+0x10)){
                    if(++guard>4)return false;node=parent;parent=*reinterpret_cast<const unsigned char* const*>(parent+8);}
                node=parent;}
        }
        return node==head;
    } __except(EXCEPTION_EXECUTE_HANDLER){return false;}
}
bool sameRoster(const Roster& a,const Roster& b) {
    if(a.count!=b.count||memcmp(a.match,b.match,16))return false;
    for(uint64_t i=0;i<a.count;++i){const auto& x=a.members[i];const auto& y=b.members[i];
        if(x.key!=y.key||x.xuid!=y.xuid||memcmp(x.party,y.party,16)||x.noTeam!=y.noTeam||
            (!x.noTeam&&x.team!=y.team)||x.noMmr!=y.noMmr||(!x.noMmr&&x.mmr!=y.mmr)||x.keyId!=y.keyId)return false;}
    return true;
}
bool matchesIntent(const Roster& roster) {
    if(roster.count!=expected.count||memcmp(roster.match,expected.match,16))return false;
    for(uint32_t i=0;i<expected.count;++i){const auto& m=roster.members[i];
        if(m.xuid!=expected.xuids[i]||m.key!=m.xuid||memcmp(m.party,expected.party,16)||
            !m.noTeam||!m.noMmr||m.keyId!=0)return false;}
    return true;
}
enum class TransferResult { Complete, Idle, Failed };
TransferResult transfer(HANDLE pipe, void* bytes, DWORD count, bool write, DWORD timeout = 2000) noexcept {
    const auto deadline = GetTickCount64() + timeout;
    DWORD offset = 0;
    while (offset < count) {
        const auto now = GetTickCount64();
        if (now >= deadline) return TransferResult::Failed;
        OVERLAPPED ov{};
        ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!ov.hEvent) return TransferResult::Failed;
        DWORD done{};
        bool ok = (write ? WriteFile(pipe, static_cast<char*>(bytes) + offset, count - offset, &done, &ov)
                         : ReadFile(pipe, static_cast<char*>(bytes) + offset, count - offset, &done, &ov)) != FALSE;
        bool idle = false;
        if (!ok && GetLastError() == ERROR_IO_PENDING) {
            const auto wait = WaitForSingleObject(ov.hEvent, static_cast<DWORD>(deadline - now));
            if (wait != WAIT_OBJECT_0) CancelIoEx(pipe, &ov);
            // A read may finish while cancellation is in flight. Reap it before
            // releasing the OVERLAPPED and use the actual completion.
            ok = GetOverlappedResult(pipe, &ov, &done, TRUE) != FALSE;
            idle = !ok && GetLastError() == ERROR_OPERATION_ABORTED &&
                wait == WAIT_TIMEOUT && !write && offset == 0 && done == 0;
        }
        CloseHandle(ov.hEvent);
        if (!ok || !done) return idle ? TransferResult::Idle : TransferResult::Failed;
        offset += done;
    }
    return TransferResult::Complete;
}
DWORD platformAckBytes(const Header& header) noexcept {
    if (header.magic != 0x31435044) return 0;
    if (header.version == 3 && header.bytes == sizeof(Header)) return sizeof(Ack);
    if (header.version == 4 && header.bytes == sizeof(HeaderV4)) return sizeof(AckV4);
    return 0;
}
AckV4 platformAck(const Header& header, uint64_t creation) noexcept {
    AckV4 ack{};
    ack.base.version = header.version;
    ack.base.bytes = static_cast<uint16_t>(platformAckBytes(header));
    ack.base.creation = creation;
    ack.base.gsg = header.gsg;
    ack.base.revision = header.revision;
    memcpy(ack.base.gameId, header.gameId, 16);
    return ack;
}
bool validPlatformHeader(const Header& h, uint64_t creation) noexcept {
    return h.pid == GetCurrentProcessId() && h.expectationBytes == sizeof(Expectation) &&
        h.creation == creation && h.gsg && h.revision &&
        h.heartbeatBytes && h.heartbeatBytes <= kMaximumBody &&
        h.settingsBytes && h.settingsBytes <= kMaximumBody;
}
bool matchesPlatformSession(uintptr_t gsg, const unsigned char id[16]) noexcept {
    return active.gsg == gsg && memcmp(active.gameId, id, 16) == 0;
}
void rebindStartupSession(uintptr_t gsg, const unsigned char id[16]) noexcept {
    active.gsg = gsg;
    memcpy(active.gameId, id, 16);
    settingsReadback = false;
    appliedRosterRevision = 0;
    expectedRoster = {};
    InterlockedExchange(&parsedFlags, 0);
}
bool processPlatformRequest(
    const HeaderV4& req,
    const Expectation& pending,
    const unsigned char* pendingHb,
    const unsigned char* pendingSt,
    uint64_t creation,
    AckV4& out) noexcept {
    const Header& h = req.base;
    out = platformAck(h, creation);

    if (!pendingHb || !pendingSt ||
        (h.version == 4 && (req.tail.reserved4 || req.tail.reserved5))) {
        out.base.error = ERROR_INVALID_DATA;
        return false;
    }

    if (!validExpectation(pending)) {
        out.base.error = ERROR_INVALID_DATA;
        return false;
    }

    uintptr_t previousGsg{};
    bool wasSteady{};
    AcquireSRWLockExclusive(&gate);
    uintptr_t liveGsg{};
    unsigned char liveId[16]{};
    readSession(&liveGsg, liveId);
    ProtocolAppliedState ps{};
    protocolAppliedState(&ps);
    if (liveGsg != h.gsg || memcmp(liveId, h.gameId, 16) != 0) {
        out.base.error = ERROR_RETRY;
    } else if (!active.revision) {
        const unsigned char* extractedPtr{}; size_t extractedLen{};
        DecodedCampaignVariant candidateVariant{};
        const bool hasCampaignWire = tryExtractMatchCampaignStateWire(pendingSt, h.settingsBytes, &extractedPtr, &extractedLen);
        if (campaignSeeded && (!hasCampaignWire || extractedLen != frozenCampaignWireBytes ||
            memcmp(extractedPtr, frozenCampaignWire, extractedLen) != 0)) {
            out.base.error = ERROR_REVISION_MISMATCH;
            ReleaseSRWLockExclusive(&gate);
            return false;
        }
        if (hasCampaignWire &&
            (extractedLen > sizeof(frozenCampaignWire) ||
             !tryDecodeCampaignVariantFromClientState(extractedPtr, extractedLen, &candidateVariant) ||
             !candidateVariant.valid)) {
            log("platform-variant-rejected rev=%llu len=%zu", h.revision, extractedLen);
            out.base.error = ERROR_INVALID_DATA;
            ReleaseSRWLockExclusive(&gate);
            return false;
        }
        expected = pending;
        memcpy(heartbeat, pendingHb, h.heartbeatBytes);
        memcpy(settings, pendingSt, h.settingsBytes);
        if (hasCampaignWire) {
            memcpy(frozenCampaignWire, extractedPtr, extractedLen);
            frozenCampaignWireBytes = extractedLen;
            frozenVariant = candidateVariant;
            log("platform-variant-frozen hasOptions=%d difficulty=%u skullMask=0x%04x options=%u",
                frozenVariant.hasOptions ? 1 : 0, frozenVariant.difficulty, frozenVariant.skullMask, frozenVariant.optionCount);
        } else {
            frozenCampaignWireBytes = 0;
            frozenVariant = {};
        }
        active = h;
        appliedRosterRevision = 0;
        connected = true;
        LONG flags = InterlockedCompareExchange(&parsedFlags, 0, 0);
        if (appliedRosterRevision != active.revision) flags &= ~(8 | 16);
        out.base.flags = 1u | static_cast<uint32_t>(flags);
    } else if (h.revision < active.revision) {
        out.base.error = ERROR_REVISION_MISMATCH;
    } else if (h.revision == active.revision) {
        const bool sessionChanged = !matchesPlatformSession(h.gsg, h.gameId);
        const bool startupRebindAllowed = h.revision == 1 && !ps.hasAcceptedControl &&
            (h.version != 4 || req.tail.expectedProtocolEnabled == 0);
        if ((sessionChanged && !startupRebindAllowed) ||
            active.heartbeatBytes != h.heartbeatBytes ||
            active.settingsBytes != h.settingsBytes ||
            memcmp(heartbeat, pendingHb, h.heartbeatBytes) != 0 ||
            memcmp(settings, pendingSt, h.settingsBytes) != 0 ||
            memcmp(&expected, &pending, sizeof(expected)) != 0) {
            out.base.error = ERROR_REVISION_MISMATCH;
        } else {
            if (sessionChanged) {
                previousGsg = active.gsg;
                wasSteady = settingsReadback && appliedRosterRevision == active.revision;
                rebindStartupSession(h.gsg, h.gameId);
            }
            active = h;
            connected = true;
            LONG flags = InterlockedCompareExchange(&parsedFlags, 0, 0);
            if (appliedRosterRevision != active.revision) flags &= ~(8 | 16);
            out.base.flags = 1u | static_cast<uint32_t>(flags);
        }
    } else {
        const bool sameSession = active.pid == h.pid && active.creation == h.creation &&
            active.gsg == h.gsg && !memcmp(active.gameId, h.gameId, 16);
        const bool missionAdvance = memcmp(expected.match, pending.match, 16) != 0;
        const unsigned char* campaignWire{};
        size_t campaignWireBytes{};
        DecodedCampaignVariant variant{};
        const bool validUpdate = missionAdvance
            ? h.version == 4 && validMissionAdvanceExpectation(expected, pending) &&
              tryExtractMatchCampaignStateWire(pendingSt, h.settingsBytes, &campaignWire, &campaignWireBytes) &&
              campaignWireBytes <= sizeof(frozenCampaignWire) &&
              tryDecodeCampaignVariantFromClientState(campaignWire, campaignWireBytes, &variant) && variant.valid
            : active.settingsBytes == h.settingsBytes && !memcmp(settings, pendingSt, h.settingsBytes) &&
              validRuntimeUpdateExpectation(expected, pending);
        if (!sameSession || !validUpdate || (missionAdvance && !consumeObservedStateRequest(h.gsg))) {
            out.base.error = ERROR_REVISION_MISMATCH;
        } else {
            expected = pending;
            memcpy(heartbeat, pendingHb, h.heartbeatBytes);
            if (missionAdvance) {
                memcpy(settings, pendingSt, h.settingsBytes);
                memcpy(frozenCampaignWire, campaignWire, campaignWireBytes);
                frozenCampaignWireBytes = campaignWireBytes;
                frozenVariant = variant;
                startupResumeSlot = -1;
                settingsReadback = false;
                setExpectedScenario(expected.scenario);
                log("platform-mission-advance gsg=%p rev=%llu map=%u", reinterpret_cast<void*>(h.gsg), h.revision, expected.mapId);
            }
            active = h;
            connected = true;
            expectedRoster = {};
            appliedRosterRevision = 0;
            const LONG reset = missionAdvance ? (2 | 4 | 8 | 16) : (2 | 8 | 16);
            InterlockedAnd(&parsedFlags, ~reset);
            LONG flags = InterlockedCompareExchange(&parsedFlags, 0, 0);
            if (appliedRosterRevision != active.revision) flags &= ~(8 | 16);
            out.base.flags = 1u | static_cast<uint32_t>(flags);
        }
    }
    ReleaseSRWLockExclusive(&gate);

    if (previousGsg) {
        log("platform-startup-rebind oldGsg=%p newGsg=%p wasSteady=%d",
            reinterpret_cast<void*>(previousGsg), reinterpret_cast<void*>(static_cast<uintptr_t>(h.gsg)),
            wasSteady ? 1 : 0);
    }
    if (h.version == 4) fillProtocolAck(req, ps, out);
    return out.base.error == 0;
}

DWORD WINAPI worker(void*) {
    FILETIME created{},unused{};GetProcessTimes(GetCurrentProcess(),&created,&unused,&unused,&unused);
    const uint64_t creation=(uint64_t(created.dwHighDateTime)<<32)|created.dwLowDateTime;
    wchar_t path[160];swprintf_s(path,LR"(\\.\pipe\asarnexus-ds-platform-%lu-%llu)",GetCurrentProcessId(),creation);
    for(;;) {
        HANDLE pipe=CreateFileW(path,GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,FILE_FLAG_OVERLAPPED,nullptr);
        if(pipe==INVALID_HANDLE_VALUE){Sleep(20);continue;}
        servePlatformConnection(pipe,creation,60000);
        CloseHandle(pipe);
    }
}
}
void platform_wire::servePlatformConnection(HANDLE pipe, uint64_t creation, DWORD headerTimeout) noexcept {
    unsigned char pendingHeartbeat[kMaximumBody],pendingSettings[kMaximumBody];
    bool configured = false;
    for (;;) {
        HeaderV4 req{};
        const auto header = transfer(pipe, &req.base, sizeof(req.base), false, headerTimeout);
        if (configured && header == TransferResult::Idle) continue;
        if (header != TransferResult::Complete) break;
        const auto ackBytes = platformAckBytes(req.base);
        if (!ackBytes) break;
        if (!validPlatformHeader(req.base, creation)) {
            auto bad = platformAck(req.base, creation);
            bad.base.error = ERROR_INVALID_DATA;
            transfer(pipe, &bad, ackBytes, true);
            break;
        }
        if (req.base.version == 4 &&
            transfer(pipe, &req.tail, sizeof(req.tail), false) != TransferResult::Complete) break;
        Expectation pending{};
        if (transfer(pipe, &pending, sizeof(pending), false) != TransferResult::Complete ||
            transfer(pipe, pendingHeartbeat, req.base.heartbeatBytes, false) != TransferResult::Complete ||
            transfer(pipe, pendingSettings, req.base.settingsBytes, false) != TransferResult::Complete) break;
        AckV4 ack{};
        if (processPlatformRequest(req, pending, pendingHeartbeat, pendingSettings, creation, ack))
            configured = true;
        if (transfer(pipe, &ack, ackBytes, true) != TransferResult::Complete) break;
    }
    AcquireSRWLockExclusive(&gate);connected=false;ReleaseSRWLockExclusive(&gate);
}
// Called during synchronous early init before the platform worker and start consumer exist.
bool seedPlatformCampaign(const unsigned char* initialSettings, size_t length) noexcept {
    const unsigned char* wire{};
    size_t size{};
    DecodedCampaignVariant options{};
    if (!initialSettings || !length || length > kMaximumBody ||
        !tryExtractMatchCampaignStateWire(initialSettings, length, &wire, &size) ||
        !tryDecodeCampaignVariantFromClientState(wire, size, &options) || !options.valid)
        return false;
    unsigned char type{};
    size_t start{}, end{};
    int slot = -1;
    if (findStructField(wire, 0, size, 3, type, start, end)) {
        if (type != 3 || end != start + 1 || wire[start] < 5 || wire[start] > 9) return false;
        slot = wire[start];
    }
    memcpy(frozenCampaignWire, wire, size);
    frozenCampaignWireBytes = size;
    frozenVariant = options;
    startupResumeSlot = slot;
    campaignSeeded = true;
    log("start campaign seeded len=%zu slot=%d difficulty=%u skullMask=0x%04x", size, slot, options.difficulty, options.skullMask);
    return true;
}

bool installPlatform() noexcept {
    HANDLE thread=CreateThread(nullptr,0,worker,nullptr,0,nullptr);if(!thread)return false;CloseHandle(thread);return true;
}
bool copyPlatformBody(bool isHeartbeat, uintptr_t gsg, const unsigned char id[16],
    unsigned char (&data)[kMaximumPlatformBodyBytes], size_t& size) noexcept {
    uintptr_t previousGsg{};
    AcquireSRWLockExclusive(&gate);
    if (isHeartbeat && connected && active.revision == 1 && !matchesPlatformSession(gsg, id)) {
        // The live session can send its first heartbeat before DSR1/DPC1 catches up.
        constexpr unsigned char emptyId[16]{};
        uintptr_t liveGsg{};
        unsigned char liveId[16]{};
        readSession(&liveGsg, liveId);
        if (gsg && gsg != ~uintptr_t{} && gsg == liveGsg && memcmp(id, emptyId, 16) && !memcmp(id, liveId, 16)) {
            ProtocolAppliedState ps{};
            protocolAppliedState(&ps);
            if (!ps.hasAcceptedControl) {
                previousGsg = active.gsg;
                rebindStartupSession(gsg, id);
            }
        }
    }
    const bool ok = connected && gsg && matchesPlatformSession(gsg, id);
    size = ok ? (isHeartbeat ? active.heartbeatBytes : active.settingsBytes) : 0;
    if (ok) memcpy(data, isHeartbeat ? heartbeat : settings, size);
    ReleaseSRWLockExclusive(&gate);
    if (previousGsg) {
        log("platform-startup-rebind oldGsg=%p newGsg=%p source=heartbeat",
            reinterpret_cast<void*>(previousGsg), reinterpret_cast<void*>(gsg));
    }
    return ok;
}
bool copyPlatformCampaignClientStateWire(unsigned char (&data)[kMaximumPlatformBodyBytes], size_t& size) noexcept {
    AcquireSRWLockShared(&gate);
    size = campaignSeeded || (connected && active.revision) ? frozenCampaignWireBytes : 0;
    if (size) memcpy(data, frozenCampaignWire, size);
    ReleaseSRWLockShared(&gate);
    return size != 0;
}
bool platformFrozenCampaignVariant(DecodedCampaignVariant* out, int* resumeSlot) noexcept {
    if (!out) return false;
    AcquireSRWLockShared(&gate);
    const bool ok = (campaignSeeded || (connected && active.revision)) && frozenCampaignWireBytes > 0 && frozenVariant.valid;
    if (resumeSlot) *resumeSlot = startupResumeSlot;
    if (ok) *out = frozenVariant;
    else *out = {};
    ReleaseSRWLockShared(&gate);
    return ok;
}
void platformParsed(bool isHeartbeat,bool success,const void* blob,const void* target) noexcept {
    // Parsing alone is deliberately not roster application or native settings
    // consumption. Those require consumer/readback evidence.
    uintptr_t gsg{};unsigned char id[16]{};readSession(&gsg,id);
    AcquireSRWLockExclusive(&gate);
    __try {
        const auto* bytes=static_cast<const unsigned char*>(blob);
        auto* data=*reinterpret_cast<const void* const*>(bytes+16);
        auto length=*reinterpret_cast<const uint32_t*>(bytes+24);
        if(success&&connected&&gsg==active.gsg&&!memcmp(id,active.gameId,16)&&
            length==(isHeartbeat?active.heartbeatBytes:active.settingsBytes)&&
            !memcmp(data,isHeartbeat?heartbeat:settings,length)){
            if(isHeartbeat){Roster parsed{};if(!readRoster(target,&parsed)||!matchesIntent(parsed)){log("platform-roster-intent mismatch");__leave;}expectedRoster=parsed;}
            InterlockedOr(&parsedFlags,isHeartbeat?2:4);
        }
    } __except(EXCEPTION_EXECUTE_HANDLER){log("platform parse correlation failed");}
    ReleaseSRWLockExclusive(&gate);
}
void platformRosterConsumed(uintptr_t gsg) noexcept {
    AcquireSRWLockExclusive(&gate);
    Roster actual{};
    if(connected&&gsg==active.gsg&&expectedRoster.count&&readRoster(reinterpret_cast<void*>(gsg+0x48),&actual)&&
        sameRoster(actual,expectedRoster)&&matchesIntent(actual)){
        appliedRosterRevision=active.revision;
        if(!(InterlockedOr(&parsedFlags,8)&8))log("platform-roster-readback gsg=%p rev=%llu members=%llu equal=1",reinterpret_cast<void*>(gsg),active.revision,actual.count);
        if(settingsReadback&&(InterlockedCompareExchange(&parsedFlags,0,0)&2))InterlockedOr(&parsedFlags,16);
    }
    ReleaseSRWLockExclusive(&gate);
}
void platformSettingsConsumed(uintptr_t gsg) noexcept {
    AcquireSRWLockExclusive(&gate);
    __try {
        const auto* copy=reinterpret_cast<const unsigned char*>(gsg+120);
        Roster roster{};
        memcpy(roster.match,expected.match,16);
        // MatchSettings roster is at +5072; readRoster also reads a MatchId at
        // +24, so replace that irrelevant synthetic header field afterwards.
        bool ok=readRoster(copy+5072,&roster);memcpy(roster.match,expected.match,16);
        const auto* match=*reinterpret_cast<const void* const*>(copy+5104);
        const bool starterMatches=*reinterpret_cast<const uint64_t*>(copy+5184)==expected.starter;
        const bool mapMatches=*reinterpret_cast<const uint32_t*>(copy+568+4432)==expected.mapId;
        const bool scenarioMatches=!strncmp(reinterpret_cast<const char*>(copy+568+4168),expected.scenario,260);
        // The parser already correlates the Bond body. Read back the session fields the consumer applied.
        const bool equal=connected&&gsg==active.gsg&&(InterlockedCompareExchange(&parsedFlags,0,0)&6)==6&&
            ok&&matchesIntent(roster)&&match&&!memcmp(match,expected.match,16)&&
            !memcmp(reinterpret_cast<void*>(gsg+5496),expected.match,16)&&
            *reinterpret_cast<const uint32_t*>(copy+5064)==expected.interval&&
            *reinterpret_cast<const uint32_t*>(copy+5176)==expected.activity&&starterMatches&&mapMatches&&scenarioMatches;
        if(equal){settingsReadback=true;if(InterlockedCompareExchange(&parsedFlags,0,0)&8)InterlockedOr(&parsedFlags,16);
            log("platform-settings-readback gsg=%p roster=%u equal=1 hasVariant=%d difficulty=%u skullMask=0x%04x",
                reinterpret_cast<void*>(gsg),expected.count,frozenVariant.hasOptions?1:0,frozenVariant.difficulty,frozenVariant.skullMask);}
        else log("platform-settings-readback gsg=%p equal=0 flags=%ld roster=%d intent=%d match=%d storedMatch=%d interval=%u activity=%u starterEqual=%d mapEqual=%d scenarioEqual=%d",reinterpret_cast<void*>(gsg),
            InterlockedCompareExchange(&parsedFlags,0,0),ok,matchesIntent(roster),match&&!memcmp(match,expected.match,16),
            !memcmp(reinterpret_cast<void*>(gsg+5496),expected.match,16),*reinterpret_cast<const uint32_t*>(copy+5064),
            *reinterpret_cast<const uint32_t*>(copy+5176),starterMatches,mapMatches,scenarioMatches);
    } __except(EXCEPTION_EXECUTE_HANDLER){log("platform-settings-readback fault");}
    ReleaseSRWLockExclusive(&gate);
}
}

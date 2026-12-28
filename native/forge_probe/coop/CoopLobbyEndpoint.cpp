#include "CoopLobbyEndpoint.h"
#include "ForgeImageProfile.h"
#include <array>
#include <cstring>

// The Dispatcher hooks land here once their ABI is closed (FP CURRENT §3.5).
// Until then the endpoint only observes: it installs nothing, calls no native
// function and leaves Forge's lobby traffic untouched.

namespace {
constexpr uint32_t ManagerRva=0x641b310;
constexpr uint32_t ManagerGetterRva=0x2081060;
constexpr uint32_t CoreLobbyVtableRva=0x390e020;
constexpr uint32_t OfflineLobbyVtableRva=0x3912db0;
constexpr uint32_t PartyGateSiteRva=0x227b964;   // cmp byte ptr [rip+disp32],0
constexpr uint32_t ManagerLifecycle=0x04;
constexpr uint32_t ManagerProvider=0x20;
constexpr uint32_t Manager336=0x150;

struct Image {
    unsigned char* base{};
    const unsigned char* partyGate{};
};
Image image{};
bool resolved{};
DWORD resolveFailure{};

SRWLOCK gate=SRWLOCK_INIT;
CoopLobbyCoreSample published{};
std::array<CoopLobbyEndpointEvent,64> ring{};
uint64_t sequence{},samples{};
DWORD serviceThread{};
DWORD lastError{};

DWORD Resolve() noexcept {
    if(resolved)return ERROR_SUCCESS;
    if(resolveFailure)return resolveFailure;
    auto* b=reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    if(!b)return resolveFailure=ERROR_MOD_NOT_FOUND;
    if(!asar::VerifyForgePeHeaders(b))
        return resolveFailure=ERROR_REVISION_MISMATCH;
    // lea rax,[manager]; ret -- the accessor must return the static object read below.
    constexpr unsigned char getter[]={0x48,0x8d,0x05,0xa9,0xa2,0x39,0x04,0xc3};
    if(memcmp(b+ManagerGetterRva,getter,sizeof(getter)))return resolveFailure=ERROR_REVISION_MISMATCH;
    if(*reinterpret_cast<const uintptr_t*>(b+CoreLobbyVtableRva)!=reinterpret_cast<uintptr_t>(b+0x25c42d0)||
        *reinterpret_cast<const uintptr_t*>(b+OfflineLobbyVtableRva)!=reinterpret_cast<uintptr_t>(b+0x25e2410))
        return resolveFailure=ERROR_REVISION_MISMATCH;
    const auto* site=b+PartyGateSiteRva;
    if(site[0]!=0x80||site[1]!=0x3d||site[6]!=0x00)return resolveFailure=ERROR_REVISION_MISMATCH;
    int32_t displacement{};memcpy(&displacement,site+2,sizeof(displacement));
    image={b,site+7+displacement};
    resolved=true;return ERROR_SUCCESS;
}

template <typename T> T Field(const unsigned char* object,uint32_t offset) noexcept {
    T value{};memcpy(&value,object+offset,sizeof(value));return value;
}

// Plain reads of fields owned by Forge's update thread, which is the thread
// calling this. Guarded so a torn provider pointer reports instead of faulting.
DWORD Sample(CoopLobbyCoreSample& out) noexcept {
    __try {
        const auto* manager=image.base+ManagerRva;
        out.managerLifecycle=Field<int32_t>(manager,ManagerLifecycle);
        out.manager336=Field<uint8_t>(manager,Manager336);
        out.partyCreationGate=*image.partyGate;
        const auto* lobby=Field<const unsigned char*>(manager,ManagerProvider);
        if(!lobby){out.providerKind=CoopLobbyProviderNone;return ERROR_SUCCESS;}
        const auto vtable=Field<uintptr_t>(lobby,0);
        if(vtable==reinterpret_cast<uintptr_t>(image.base+OfflineLobbyVtableRva)){out.providerKind=CoopLobbyProviderOffline;return ERROR_SUCCESS;}
        if(vtable!=reinterpret_cast<uintptr_t>(image.base+CoreLobbyVtableRva)){out.providerKind=CoopLobbyProviderUnknown;return ERROR_SUCCESS;}
        out.providerKind=CoopLobbyProviderCore;
        out.lobby=reinterpret_cast<uintptr_t>(lobby);
        out.connecting=Field<uint8_t>(lobby,0x20);
        out.connectedMirror=Field<uint8_t>(lobby,0x21);
        out.generation=Field<uint32_t>(lobby,0x24);
        memcpy(out.lobbyGuid,lobby+0x1d4,sizeof(out.lobbyGuid));
        out.nonce=Field<uint32_t>(lobby,0x1e4);
        out.recovery=Field<uint8_t>(lobby,0x1e8);
        out.requested=Field<uint8_t>(lobby,0x26d);
        out.connected=Field<uint8_t>(lobby,0x26e);
        out.mode=Field<uint8_t>(lobby,0x26f);
        out.joinPending=Field<uint8_t>(lobby,0x2e0);
        out.attempts=Field<uint32_t>(lobby,0x300);
        out.gate1208=Field<uint64_t>(lobby,0x4b8);
        return ERROR_SUCCESS;
    }__except(EXCEPTION_EXECUTE_HANDLER){
        return GetExceptionCode();
    }
}

bool SameState(const CoopLobbyCoreSample& a,const CoopLobbyCoreSample& b) noexcept {
    // Tick always advances; identity and every native field decide a new event.
    return memcmp(reinterpret_cast<const unsigned char*>(&a)+sizeof(a.tick),
        reinterpret_cast<const unsigned char*>(&b)+sizeof(b.tick),sizeof(a)-sizeof(a.tick))==0;
}
}

bool ServiceCoopLobbyEndpoint(uint64_t xuid,uint64_t identityRevision,bool current) noexcept {
    if(!current){
        // E-C15: Never allow a stale published sample from a prior identity to resurrect as ready.
        AcquireSRWLockExclusive(&gate);
        serviceThread=GetCurrentThreadId();
        published={};
        published.tick=GetTickCount64();
        published.identityRevision=identityRevision;
        published.providerKind=CoopLobbyProviderNone;
        ReleaseSRWLockExclusive(&gate);
        return false;
    }
    const auto resolveError=Resolve();
    CoopLobbyCoreSample next{};
    next.tick=GetTickCount64();next.xuid=xuid;next.identityRevision=identityRevision;
    next.readError=resolveError?resolveError:Sample(next);
    AcquireSRWLockExclusive(&gate);
    serviceThread=GetCurrentThreadId();lastError=resolveError;++samples;
    if(!sequence||!SameState(next,published)){
        ++sequence;ring[(sequence-1)%ring.size()]={sequence,next};
    }
    published=next;
    ReleaseSRWLockExclusive(&gate);
    return next.readError == ERROR_SUCCESS && next.providerKind != CoopLobbyProviderCore;
}

DWORD CoopLobbyEndpointRequest(ProbeFrame& frame) noexcept {
    if(frame.requested!=sizeof(CoopLobbyEndpointCommand))return ERROR_INVALID_PARAMETER;
    CoopLobbyEndpointCommand command{};memcpy(&command,frame.bytes,sizeof(command));
    if(command.size!=sizeof(command)||command.version!=1||command.action!=CoopLobbyEndpointObserveAction||command.reserved)
        return ERROR_INVALID_PARAMETER;
    static_assert(sizeof(CoopLobbyEndpointObservation)<=sizeof(frame.bytes));
    auto* out=reinterpret_cast<CoopLobbyEndpointObservation*>(frame.bytes);
    memset(out,0,sizeof(*out));
    out->size=sizeof(*out);out->version=1;
    AcquireSRWLockShared(&gate);
    out->error=lastError;out->threadId=serviceThread;out->sequence=sequence;out->samples=samples;
    out->current=published;
    if(command.afterSequence<sequence){
        const uint64_t oldest=sequence>ring.size()?sequence-ring.size()+1:1;
        uint64_t first=command.afterSequence+1;
        if(first<oldest){out->truncated=1;first=oldest;}
        for(auto n=first;n<=sequence&&out->eventCount<CoopLobbyEndpointMaxEvents;++n)
            out->events[out->eventCount++]=ring[(n-1)%ring.size()];
    }
    ReleaseSRWLockShared(&gate);
    frame.returned=sizeof(*out);
    return ERROR_SUCCESS;
}

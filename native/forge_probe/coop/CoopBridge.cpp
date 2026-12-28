#include "CoopBridge.h"
#include "CoopBridgeQueue.h"
#include "CoopCoreLobbyLan.h"
#include "ForgeImageProfile.h"
#include "CoopGameSessionGrant.h"
#include "CoopIdentityState.h"
#include "CoopJoinHandleGrant.h"
#include "CoopLanJoin.h"
#include "CoopLobbyEndpoint.h"
#include "CoopLobbyGrant.h"
#include "CoopLobbyHooks.h"
#include "CoopLobbyRequestMailbox.h"
#include "CoopSessionDocumentBoundary.h"
#include <array>
#include <cstring>
#include <limits>

namespace {
SRWLOCK gate=SRWLOCK_INIT;
volatile LONG updating{};
CoopBridgeQueue commands;
CoopBridgeObservation publishedObservation{};
CoopIdentityState identityState{};
CoopBridgeEndpointOwner owner{};
bool owned{}, previousEnabled{};
volatile LONG activeEndpointOwned{};
char previousHost[256]{},previousAddress[256]{};
constexpr uint32_t kGetActiveCoreLobbyRva=0x2079780;
constexpr uint32_t kRootConfigGetterRva=0x2078ea0;
constexpr uint32_t kSetRootLanAddressRva=0x21e32e0;
constexpr uint32_t kFormatTransportAddrRva=0x22776b0;
constexpr uint32_t kStdWStringAssignRva=0x62a520;
constexpr uint32_t kFreeUntrackedIatRva=0x32837d0;
constexpr uint32_t kCoreLobbyManagerRva=0x641b310;
constexpr uint32_t kCoreLobbyVtableRva=0x390e020;

struct SharedPtrCoreLobby {
    unsigned char* lobby;
    volatile LONG* refBase;
};

struct ForgeStdWString {
    union {
        wchar_t buf[8];
        wchar_t* ptr;
    };
    uint64_t size;
    uint64_t capacity;
};
static_assert(sizeof(ForgeStdWString)==32,"MSVC std::wstring layout mismatch");

struct TransportAddr24 {
    unsigned char bytes[18];
    uint16_t type;
    uint32_t reserved;
};
static_assert(sizeof(TransportAddr24)==24,"TransportAddr24 layout mismatch");

bool executableAddress(const void* address) noexcept {
    MEMORY_BASIC_INFORMATION memory{};
    return address&&VirtualQuery(address,&memory,sizeof(memory))&&
        memory.State==MEM_COMMIT&&!(memory.Protect&(PAGE_GUARD|PAGE_NOACCESS))&&
        (memory.Protect&(PAGE_EXECUTE|PAGE_EXECUTE_READ|PAGE_EXECUTE_READWRITE|PAGE_EXECUTE_WRITECOPY));
}

void releaseCoreLobbyRef(volatile LONG* refBase) noexcept {
    if(!refBase)return;
    if(InterlockedDecrement(refBase+2)==0){
        const auto* vtable=*reinterpret_cast<void(__fastcall* const**)(volatile LONG*)>(
            const_cast<LONG*>(refBase));
        vtable[0](refBase);
        if(InterlockedDecrement(refBase+3)==0)vtable[1](refBase);
    }
}

bool parseIpv4Transport(const char* text,TransportAddr24& addr24,wchar_t (&wide)[16],size_t& wideLength) noexcept {
    addr24={};wide[0]=0;wideLength=0;
    unsigned octets=0,value=0,digits=0;
    for(const char* p=text;;++p){
        const auto c=*p;
        if(wideLength>=15&&c!=0)return false;
        if(c!=0)wide[wideLength++]=static_cast<wchar_t>(static_cast<unsigned char>(c));
        if(c>='0'&&c<='9'){
            if(++digits>3||(digits>1&&value==0))return false;
            value=value*10+static_cast<unsigned>(c-'0');
            if(value>255)return false;
        }else if(c=='.'||c==0){
            if(!digits||octets>=4)return false;
            addr24.bytes[octets++]=static_cast<unsigned char>(value);
            if(!c)break;
            value=digits=0;
        }else return false;
    }
    wide[wideLength]=0;
    if(octets!=4||strcmp(text,"0.0.0.0")==0)return false;
    addr24.type=4;
    return true;
}

bool validActiveCoreLobby(unsigned char* b,const SharedPtrCoreLobby& active) noexcept {
    const auto* managerLobby=*reinterpret_cast<unsigned char* const*>(b+kCoreLobbyManagerRva+0x20);
    return active.lobby&&active.lobby==managerLobby&&
        *reinterpret_cast<const uintptr_t*>(active.lobby)==reinterpret_cast<uintptr_t>(b+kCoreLobbyVtableRva);
}

DWORD armCoreLobbyLan(unsigned char* b,const char* address) noexcept {
    TransportAddr24 addr24{};wchar_t wide[16]{};size_t wideLen{};
    if(!parseIpv4Transport(address,addr24,wide,wideLen))return ERROR_INVALID_PARAMETER;
    SharedPtrCoreLobby active{};
    ForgeStdWString serverName{};serverName.capacity=7;
    DWORD result=ERROR_SUCCESS;
    __try {
        reinterpret_cast<void(__fastcall*)(SharedPtrCoreLobby*)>(b+kGetActiveCoreLobbyRva)(&active);
        if(!validActiveCoreLobby(b,active)){
            result=ERROR_NOT_READY;
        }else{
            char configBuf[256]{};
            reinterpret_cast<void(__fastcall*)(const TransportAddr24*,char*,int,uint8_t)>(
                b+kFormatTransportAddrRva)(&addr24,configBuf,sizeof(configBuf),0);
            auto* configRoot=reinterpret_cast<void*(__fastcall*)()>(b+kRootConfigGetterRva)();
            reinterpret_cast<void(__fastcall*)(void*,const char*)>(b+kSetRootLanAddressRva)(configRoot,configBuf);
            reinterpret_cast<void(__fastcall*)(ForgeStdWString*,const wchar_t*,uint64_t)>(
                b+kStdWStringAssignRva)(&serverName,wide,static_cast<uint64_t>(wideLen));
            const auto* table=reinterpret_cast<const uintptr_t*>(b+kCoreLobbyVtableRva);
            reinterpret_cast<void(__fastcall*)(void*,uint8_t)>(table[0x168/8])(active.lobby,1);
            reinterpret_cast<void(__fastcall*)(void*,const ForgeStdWString*)>(table[0x178/8])(active.lobby,&serverName);
            reinterpret_cast<void(__fastcall*)(void*,const TransportAddr24*)>(table[0x188/8])(active.lobby,&addr24);
            const auto isLan=reinterpret_cast<uint8_t(__fastcall*)(void*)>(table[0x160/8])(active.lobby);
            if(!isLan)result=ERROR_INVALID_DATA;
        }
    } __finally {
        if(serverName.capacity>=8&&serverName.ptr){
            const auto freeUntracked=*reinterpret_cast<void(**)(void*)>(b+kFreeUntrackedIatRva);
            if(executableAddress(reinterpret_cast<const void*>(freeUntracked)))freeUntracked(serverName.ptr);
        }
        releaseCoreLobbyRef(active.refBase);
    }
    return result;
}
bool hasValidCoreLobby(unsigned char* b) noexcept {
    SharedPtrCoreLobby active{};
    bool ok=false;
    __try {
        reinterpret_cast<void(__fastcall*)(SharedPtrCoreLobby*)>(b+kGetActiveCoreLobbyRva)(&active);
        ok=validActiveCoreLobby(b,active);
    } __finally {
        releaseCoreLobbyRef(active.refBase);
    }
    return ok;
}
bool activeCoreLobbyIsLan(unsigned char* b) noexcept {
    SharedPtrCoreLobby active{};
    bool isLan=false;
    __try {
        reinterpret_cast<void(__fastcall*)(SharedPtrCoreLobby*)>(b+kGetActiveCoreLobbyRva)(&active);
        if(validActiveCoreLobby(b,active)){
            const auto* table=reinterpret_cast<const uintptr_t*>(b+kCoreLobbyVtableRva);
            isLan=reinterpret_cast<uint8_t(__fastcall*)(void*)>(table[0x160/8])(active.lobby)!=0;
        }
    } __finally {
        releaseCoreLobbyRef(active.refBase);
    }
    return isLan;
}

DWORD disarmCoreLobbyLan(unsigned char* b) noexcept {
    SharedPtrCoreLobby active{};
    DWORD result = ERROR_NOT_READY;
    __try {
        reinterpret_cast<void(__fastcall*)(SharedPtrCoreLobby*)>(b+kGetActiveCoreLobbyRva)(&active);
        auto* lobby = validActiveCoreLobby(b, active) ? active.lobby : nullptr;
        const auto* table = reinterpret_cast<const uintptr_t*>(b + kCoreLobbyVtableRva);
        result = ClearCoreLobbyLan(lobby,
            reinterpret_cast<uint8_t(__fastcall*)(void*)>(table[0x160/8]),
            reinterpret_cast<void(__fastcall*)(void*,uint8_t)>(table[0x168/8]));
    } __finally {
        releaseCoreLobbyRef(active.refBase);
    }
    return result;
}
unsigned char* image(){return reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));}
uint32_t processId(){return GetCurrentProcessId();}
uint64_t processCreationFileTime(){
    FILETIME creation{},exit{},kernel{},user{};GetProcessTimes(GetCurrentProcess(),&creation,&exit,&kernel,&user);
    return (static_cast<uint64_t>(creation.dwHighDateTime)<<32)|creation.dwLowDateTime;
}
bool ipv4(const char* text){
    if(!memchr(text,0,16))return false;unsigned octets=0,value=0,digits=0;
    for(const char* p=text;;++p){const auto c=*p;
        if(c>='0'&&c<='9'){if(++digits>3||(digits>1&&value==0))return false;value=value*10+static_cast<unsigned>(c-'0');if(value>255)return false;}
        else if(c=='.'||c==0){if(!digits||++octets>4)return false;if(!c)break;value=digits=0;}
        else return false;
    }return octets==4&&strcmp(text,"0.0.0.0")!=0;
}
bool endpointGateTargetMatches(unsigned char* b,uint32_t rva){
    // cmp byte ptr [rip+disp32],0
    constexpr unsigned char prefix[]={0x80,0x3d};
    if(memcmp(b+rva,prefix,sizeof(prefix))||b[rva+6]!=0)return false;
    int32_t displacement{};memcpy(&displacement,b+rva+2,sizeof(displacement));
    const auto next=reinterpret_cast<uintptr_t>(b)+rva+7;
    const auto target=next+static_cast<intptr_t>(displacement);
    return target==reinterpret_cast<uintptr_t>(b)+0x50b48c4;
}
DWORD profile(){
    auto* b=image();if(!asar::VerifyForgePeHeaders(b))return ERROR_REVISION_MISMATCH;
    constexpr unsigned char command[]={0x40,0x57,0x48,0x83,0xec,0x20};
    constexpr unsigned char enable[]={0x88,0x91,0x4c,0x1a,0,0,0xc3};
    constexpr unsigned char address[]={0x40,0x53,0x48,0x83,0xec,0x50,0x48,0xc7,0x44,0x24,0x20,0xfe,0xff,0xff,0xff};
    constexpr unsigned char host[]={0x48,0x89,0x5c,0x24,0x08,0x57,0x48,0x83,0xec,0x30,0x48,0x89,0x54,0x24,0x28};
    constexpr unsigned char getLobby[]={0x40,0x53,0x48,0x83,0xec,0x30,0x80,0x3d,0x03,0xf7,0x39,0x04,0x00,0x48,0x8b,0xd9,0xc7,0x44,0x24,0x20,0x00,0x00,0x00,0x00};
    constexpr unsigned char assignWstr[]={0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x74,0x24,0x10,0x57,0x48,0x83,0xec,0x20,0x49,0x8b,0xf8,0x48,0x8b,0xf2,0x48,0x8b,0xd9};
    constexpr unsigned char formatAddr[]={0x44,0x88,0x4c,0x24,0x20,0x48,0x89,0x54,0x24,0x10,0x48,0x89,0x4c,0x24,0x08,0x53,0x56,0x57,0x41,0x55};
    constexpr unsigned char rootGetter[]={0x48,0x8d,0x05,0xf1,0xff,0x39,0x04,0xc3};
    constexpr unsigned char rootLanAddr[]={0x40,0x57,0x48,0x83,0xec,0x50,0x48,0xc7,0x44,0x24,0x20,0xfe,0xff,0xff,0xff,0x48,0x89,0x5c,0x24,0x70};
    constexpr unsigned char isLan[]={0x0f,0xb6,0x81,0xc9,0x04,0x00,0x00,0xc3};
    constexpr unsigned char setIsLan[]={0x40,0x53,0x48,0x83,0xec,0x20,0x88,0x91,0xc9,0x04,0x00,0x00,0x48,0x8b,0xd9};
    constexpr unsigned char setServerName[]={0x48,0x81,0xc1,0xd0,0x04,0x00,0x00,0x48,0x3b,0xca};
    constexpr unsigned char setLocalAddr[]={0x0f,0x10,0x02,0x0f,0x11,0x81,0xf0,0x04,0x00,0x00,0xf2,0x0f,0x10,0x4a,0x10,0xf2,0x0f,0x11,0x89,0x00,0x05,0x00,0x00,0xc3};
    if(memcmp(b+0x2215920,command,sizeof(command))||memcmp(b+0x21e2e10,enable,sizeof(enable))||
        memcmp(b+0x21e2e20,address,sizeof(address))||memcmp(b+0x21e3470,host,sizeof(host))||
        memcmp(b+kGetActiveCoreLobbyRva,getLobby,sizeof(getLobby))||
        memcmp(b+kStdWStringAssignRva,assignWstr,sizeof(assignWstr))||
        memcmp(b+kFormatTransportAddrRva,formatAddr,sizeof(formatAddr))||
        memcmp(b+kRootConfigGetterRva,rootGetter,sizeof(rootGetter))||
        memcmp(b+kSetRootLanAddressRva,rootLanAddr,sizeof(rootLanAddr))||
        !endpointGateTargetMatches(b,0x2215926)||!endpointGateTargetMatches(b,0x2215670))
        return ERROR_REVISION_MISMATCH;
    const auto freeUntracked=*reinterpret_cast<void* const*>(b+kFreeUntrackedIatRva);
    if(!executableAddress(freeUntracked))return ERROR_REVISION_MISMATCH;
    const auto* table=reinterpret_cast<const uintptr_t*>(b+kCoreLobbyVtableRva);
    const auto base=reinterpret_cast<uintptr_t>(b);
    if(table[0x160/8]!=base+0x25c1c50||table[0x168/8]!=base+0x25c4280||
        table[0x178/8]!=base+0x25c44f0||table[0x188/8]!=base+0x25c44d0||
        memcmp(b+0x25c1c50,isLan,sizeof(isLan))||memcmp(b+0x25c4280,setIsLan,sizeof(setIsLan))||
        memcmp(b+0x25c44f0,setServerName,sizeof(setServerName))||memcmp(b+0x25c44d0,setLocalAddr,sizeof(setLocalAddr)))
        return ERROR_REVISION_MISMATCH;
    return ERROR_SUCCESS;
}
void captureEndpointState(CoopBridgeEvent& event){
    auto* root=image()+0x6418e98;event.enabled=root[0x1a4c];memcpy(event.address,root+0x1ab8,sizeof(event.address));event.address[255]=0;
}
bool addressMatches(unsigned char* root,const char* expected){
    auto* nativeAddress=root+748;const auto length=*reinterpret_cast<uint64_t*>(nativeAddress+16),capacity=*reinterpret_cast<uint64_t*>(nativeAddress+24);
    if(length!=strlen(expected)||length>=256||length>capacity)return false;
    auto* value=capacity>=16?*reinterpret_cast<char**>(nativeAddress):reinterpret_cast<char*>(nativeAddress);
    return value&&memcmp(value,expected,static_cast<size_t>(length)+1)==0;
}
DWORD acquireEndpoint(const CoopBridgeEndpointOwner& claim, const char* address) noexcept;
DWORD releaseEndpoint(const CoopBridgeEndpointOwner& claim) noexcept;

DWORD endpoint(const CoopBridgeCommand& command){
    // Cleanup remains available after logout; acquisition always checks the
    // identity observed by this update thread before touching native state.
    if(command.action==2&&!identityState.permits(command.expectedXuid,command.identityRevision))return ERROR_REVISION_MISMATCH;
    // A lost IPC response may repeat the last confirmed release. This never
    // calls a native setter or undoes a newer owner.
    CoopBridgeEndpointOwner claim{command.instanceGeneration,command.generation,command.activationNonce,CoopBridgeEndpointSource};
    if (command.action == 2) return acquireEndpoint(claim, command.address);
    return releaseEndpoint(claim);
}
DWORD boundLocalUser(HMODULE wrapper,FARPROC getFacade,uint64_t expectedXuid){
    // R2881: the engaged UserManager account and active UserFacade slot are
    // separate. Lobby consumers use slot 0 through +E8 and +70. Read through
    // the same native methods; a numeric XUID alone cannot establish binding.
    auto* b=reinterpret_cast<unsigned char*>(wrapper);
    if (!asar::profiles::MatchesAmd64Pe(wrapper, asar::profiles::kForgeXboxWrapperDll))
        return ERROR_REVISION_MISMATCH;
    constexpr unsigned char getter[]={0x48,0x8d,0x05,0x19,0xa8,0x21,0x00,0xc3};
    if(reinterpret_cast<unsigned char*>(getFacade)!=b+0x69bb0||memcmp(getFacade,getter,sizeof(getter)))return ERROR_REVISION_MISMATCH;
    auto* user=reinterpret_cast<void*(*)()>(getFacade)();
    if(user!=b+0x2843d0)return ERROR_REVISION_MISMATCH;
    const auto* table=*reinterpret_cast<uintptr_t* const*>(user);
    if(table!=reinterpret_cast<const uintptr_t*>(b+0x2758d8)||table[0x70/8]!=reinterpret_cast<uintptr_t>(b+0x6b0a0)||
        table[0xd0/8]!=reinterpret_cast<uintptr_t>(b+0x6b330)||table[0xe0/8]!=reinterpret_cast<uintptr_t>(b+0x6a3f0)||
        table[0xe8/8]!=reinterpret_cast<uintptr_t>(b+0x69f50))return ERROR_REVISION_MISMATCH;
    const auto ready=reinterpret_cast<bool(*)(void*)>(table[0xd0/8]);
    const auto users=reinterpret_cast<uint32_t(*)(void*)>(table[0xe0/8]);
    const auto index=reinterpret_cast<uint32_t(*)(void*,uint32_t)>(table[0xe8/8]);
    const auto xuid=reinterpret_cast<uint64_t(*)(void*,uint32_t)>(table[0x70/8]);
    if(!ready(user))return ERROR_NOT_READY;
    const auto userCount=users(user);if(!userCount||userCount>2)return ERROR_NOT_READY;
    const auto engaged=index(user,0);
    if(engaged==UINT32_MAX)return ERROR_NO_SUCH_LOGON_SESSION;
    // Native offline fallback 0x1E0F3 is not a platform user. +70 resolves
    // an actual user and returns zero when no matching object exists.
    const auto current=xuid(user,0);
    if(!current||current!=expectedXuid)return ERROR_NO_SUCH_LOGON_SESSION;
    return ready(user)&&users(user)==userCount&&index(user,0)==engaged&&xuid(user,0)==current?ERROR_SUCCESS:ERROR_RETRY;
}
struct IdentityExports {
    HMODULE wrapper{};
    FARPROC has{};
    FARPROC get{};
    FARPROC facade{};
    FARPROC engine{};
    FARPROC ready{};
};
IdentityExports cachedIdentityExports{};

void identity(CoopBridgeObservation& observation){
    auto wrapper=GetModuleHandleW(L"XboxLiveServicesWrapperLib_Release_UWP.dll");
    observation.xuid=0;observation.signedIn=0;observation.storageReady=0;observation.identityError=ERROR_PROC_NOT_FOUND;
    if(!wrapper)return;
    if(cachedIdentityExports.wrapper!=wrapper||!cachedIdentityExports.has||!cachedIdentityExports.get||
       !cachedIdentityExports.facade||!cachedIdentityExports.engine||!cachedIdentityExports.ready){
        cachedIdentityExports={
            wrapper,
            GetProcAddress(wrapper,"?UserManager_HasSignedInUser@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SA_NXZ"),
            GetProcAddress(wrapper,"?UserManager_GetCurrentXuid@XboxLiveServicesEngineInterfaceInternal@details@XboxLiveServicesWrapper@i343@@SA_KXZ"),
            GetProcAddress(wrapper,"?Get@UserFacade@XboxLiveServicesWrapper@i343@@SAAEAV123@XZ"),
            GetProcAddress(wrapper,"?Get@XboxLiveServicesEngineInterface@XboxLiveServicesWrapper@i343@@SAPEAV123@XZ"),
            GetProcAddress(wrapper,"?ConnectedStorageManager_IsReadyForXuid@XboxLiveServicesEngineInterface@XboxLiveServicesWrapper@i343@@QEAA_N_K@Z"),
        };
    }
    auto has=cachedIdentityExports.has;
    auto get=cachedIdentityExports.get;
    auto facade=cachedIdentityExports.facade;
    auto engine=cachedIdentityExports.engine;
    auto ready=cachedIdentityExports.ready;
    if(!has||!get||!facade||!engine||!ready)return;
    observation.signedIn=reinterpret_cast<bool(*)()>(has)()?1u:0u;
    if(observation.signedIn){observation.xuid=reinterpret_cast<uint64_t(*)()>(get)();
        if(const auto error=boundLocalUser(wrapper,facade,observation.xuid)){
            observation.xuid=0;observation.signedIn=0;observation.identityError=error;return;
        }
        if(!reinterpret_cast<bool(*)()>(has)()||reinterpret_cast<uint64_t(*)()>(get)()!=observation.xuid){
            observation.xuid=0;observation.signedIn=0;observation.identityError=ERROR_RETRY;return;
        }
        auto* e=reinterpret_cast<void*(*)()>(engine)();
        if(e)observation.storageReady=reinterpret_cast<bool(*)(void*,uint64_t)>(ready)(e,observation.xuid)?1u:0u;}
    observation.identityError=ERROR_SUCCESS;
}
void refreshIdentity(CoopBridgeObservation& observation) noexcept {
    __try {identity(observation);}
    __except(EXCEPTION_EXECUTE_HANDLER){
        observation.xuid=0;observation.signedIn=0;observation.storageReady=0;observation.identityError=GetExceptionCode();
    }
    observation.identityRevision=identityState.observe(observation.xuid,observation.signedIn,observation.identityError);
}
DWORD acquireEndpoint(const CoopBridgeEndpointOwner& claim, const char* address) noexcept {
    if(!claim.instanceGeneration||!claim.generation||
        claim.source!=CoopBridgeEndpointSource||!address||!ipv4(address))
        return ERROR_INVALID_PARAMETER;
    if(const auto error=profile())return error;
    auto* b=image();auto* root=b+0x6418e98;
    // Preserve both native gates. No cheat flag, lifecycle state or session is
    // patched; a nonzero byte at 0x50B48C4 means the client is already initializing.
    if(!b[0x6418e90]||b[0x50b48c4]||*reinterpret_cast<uint32_t*>(root+0x1a44)>1)return ERROR_NOT_READY;
    if(owned){
        const bool coreOk = activeCoreLobbyIsLan(b);
        return owner.instanceGeneration==claim.instanceGeneration&&owner.generation==claim.generation&&
            owner.activationNonce==claim.activationNonce&&owner.source==claim.source&&root[0x1a4c]&&
            coreOk&&addressMatches(root,address)&&strcmp(reinterpret_cast<char*>(root+0x1ab8),address)==0?ERROR_SUCCESS:ERROR_BUSY;
    }
    auto* nativeAddress=root+748;const auto length=*reinterpret_cast<uint64_t*>(nativeAddress+16),capacity=*reinterpret_cast<uint64_t*>(nativeAddress+24);
    auto* previous=capacity>=16?*reinterpret_cast<char**>(nativeAddress):reinterpret_cast<char*>(nativeAddress);
    if(length>=sizeof(previousAddress)||length>capacity||(length&&!previous)||!memchr(root+0x1ab8,0,sizeof(previousHost)))return ERROR_INVALID_DATA;
    if(!hasValidCoreLobby(b))return ERROR_NOT_READY;
    memcpy(previousAddress,previous,static_cast<size_t>(length));previousAddress[length]=0;
    memcpy(previousHost,root+0x1ab8,sizeof(previousHost));previousEnabled=root[0x1a4c]!=0;
    const auto restoreRoot = [&]() noexcept {
        using StringSetter = void(*)(void*, const char*);
        using EnableSetter = void(*)(void*, uint8_t);
        reinterpret_cast<StringSetter>(b + 0x21e2e20)(root, previousAddress);
        reinterpret_cast<StringSetter>(b + 0x21e3470)(root, previousHost);
        reinterpret_cast<EnableSetter>(b + 0x21e2e10)(root, previousEnabled ? 1 : 0);
    };
    return ExecuteCoopEndpointAcquire(
        owner,
        owned,
        claim,
        [&]() noexcept { reinterpret_cast<void(*)(const char*)>(b + 0x2215920)(address); },
        [&]() noexcept { return armCoreLobbyLan(b, address); },
        [&]() noexcept {
            const bool enabled = root[0x1a4c] != 0;
            return enabled && addressMatches(root, address) &&
                strcmp(reinterpret_cast<char*>(root + 0x1ab8), address) == 0;
        },
        restoreRoot,
        [&]() noexcept { return disarmCoreLobbyLan(b); },
        [](bool active) noexcept { InterlockedExchange(&activeEndpointOwned, active ? 1 : 0); });
}
DWORD releaseEndpoint(const CoopBridgeEndpointOwner& claim) noexcept {
    if(!claim.instanceGeneration||!claim.generation||
        claim.source!=CoopBridgeEndpointSource)
        return ERROR_INVALID_PARAMETER;
    const bool sameOwner=owner.instanceGeneration==claim.instanceGeneration&&owner.generation==claim.generation&&
        owner.activationNonce==claim.activationNonce&&owner.source==claim.source;
    if(!owned)return sameOwner?ERROR_SUCCESS:ERROR_REVISION_MISMATCH;
    if(!sameOwner)return ERROR_REVISION_MISMATCH;
    if(const auto error=profile())return error;
    auto* b=image();auto* root=b+0x6418e98;
    if(!b[0x6418e90]||b[0x50b48c4]||*reinterpret_cast<uint32_t*>(root+0x1a44)>1)return ERROR_NOT_READY;
    using StringSetter=void(*)(void*,const char*);using EnableSetter=void(*)(void*,uint8_t);
    // IDA R2862: restore through the same native owners on this update thread.
    reinterpret_cast<StringSetter>(b+0x21e2e20)(root,previousAddress);
    reinterpret_cast<StringSetter>(b+0x21e3470)(root,previousHost);
    reinterpret_cast<EnableSetter>(b+0x21e2e10)(root,previousEnabled?1:0);
    if((root[0x1a4c]!=0)!=previousEnabled||!addressMatches(root,previousAddress)||strcmp(reinterpret_cast<char*>(root+0x1ab8),previousHost)!=0)
        return ERROR_INVALID_DATA;
    if (const auto error = disarmCoreLobbyLan(b)) return error;
    owned=false;InterlockedExchange(&activeEndpointOwned,0);return ERROR_SUCCESS;
}
} // namespace

DWORD DisarmCoopCoreLobbyLan() noexcept {
    if (const auto error = profile()) return error;
    __try {
        return disarmCoreLobbyLan(image());
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return GetExceptionCode();
    }
}

void ServiceCoopBridge() noexcept {
    // Native calls can synchronously publish callbacks or reenter Probe IPC.
    // Keep their working state on this update, and publish only under gate.
    // The nonblocking guard also prevents a recursive/concurrent native update.
    if(InterlockedCompareExchange(&updating,1,0)!=0)return;
    if(profile()!=ERROR_SUCCESS){InterlockedExchange(&updating,0);return;}
    if(!TryAcquireSRWLockExclusive(&gate)){InterlockedExchange(&updating,0);return;}
    auto next=publishedObservation;
    ReleaseSRWLockExclusive(&gate);
    CoopBridgeCommand command{};
    bool hasCommand=false;
    CoopBridgeEvent event{};
    __try {
        next.threadId=GetCurrentThreadId();next.tick=GetTickCount64();refreshIdentity(next);
        ServiceCoopLobbyGrant(next.xuid,next.identityRevision,
            next.signedIn&&next.storageReady&&next.identityError==ERROR_SUCCESS);
        ServiceCoopGameSessionGrant(next.xuid,next.identityRevision,
            next.signedIn&&next.storageReady&&next.identityError==ERROR_SUCCESS);
        if (ServiceCoopLobbyEndpoint(next.xuid,next.identityRevision,next.signedIn&&next.identityError==ERROR_SUCCESS))
            RetireLocalStandbyCoopLobbyGrant();
        ServiceCoopLobbyHooks();
        ServiceCoopLanJoin(next.xuid,next.identityRevision,
            next.signedIn&&next.storageReady&&next.identityError==ERROR_SUCCESS);
        ServiceCoopSessionDocumentBoundary();
        // Bounded work per native frame, without an additional Hook.
        if(TryAcquireSRWLockExclusive(&gate)){
            hasCommand=commands.take(command);
            ReleaseSRWLockExclusive(&gate);
        }
        if(hasCommand){
            if(command.action==2)refreshIdentity(next);
            event.error=endpoint(command);
            if (command.action != 3 || (event.error != ERROR_NOT_READY && event.error != ERROR_RETRY))
                captureEndpointState(event);
        }
    }__except(EXCEPTION_EXECUTE_HANDLER){
        const auto error=GetExceptionCode();
        next.xuid=0;next.signedIn=0;next.storageReady=0;next.identityError=error;
        next.identityRevision=identityState.observe(0,0,error);
        ServiceCoopLobbyGrant(0,next.identityRevision,false);
        ServiceCoopGameSessionGrant(0,next.identityRevision,false);
        ServiceCoopLobbyEndpoint(0,next.identityRevision,false);
        ServiceCoopLanJoin(0,next.identityRevision,false);
        event={};
        event.error=command.action==3?ERROR_RETRY:error;
    }
    AcquireSRWLockExclusive(&gate);
    publishedObservation=next;
    if(hasCommand)commands.complete(command,event);
    ReleaseSRWLockExclusive(&gate);
    InterlockedExchange(&updating,0);
}
bool CoopBridgeHasActiveEndpoint() noexcept {
    if(InterlockedCompareExchange(&activeEndpointOwned,0,0)==0)return false;
    AcquireSRWLockShared(&gate);
    const auto observation=publishedObservation;
    ReleaseSRWLockShared(&gate);
    return observation.signedIn==1&&observation.identityError==0&&
        observation.xuid!=0&&observation.identityRevision!=0;
}
DWORD CoopBridgeRequest(ProbeFrame& frame) noexcept {
    if(frame.requested>=12){
        uint32_t header[3]{};memcpy(header,frame.bytes,sizeof(header));
        if(header[2]==CoopLobbyGrantAction){
            if(const auto error=profile())return error;
            return CoopLobbyGrantRequest(frame);
        }
        // FP C1. Both carry {size,version,action,flags}; action 35/36 is never
        // a valid action of any other op39 command family.
        if(header[2]==CoopJoinHandleGrantAction){
            if(const auto error=profile())return error;
            return CoopJoinHandleGrantRequest(frame);
        }
        if(header[2]==CoopLanJoinAction){
            if(const auto error=profile())return error;
            return CoopLanJoinRequest(frame);
        }
        if(header[2]==CoopGameSessionGrantAction){
            if(const auto error=profile())return error;
            return CoopGameSessionGrantRequest(frame);
        }
        if(header[2]==CoopSessionDocumentBoundaryAction){
            if(const auto error=profile())return error;
            return CoopSessionDocumentBoundaryRequest(frame);
        }
    }
    if(frame.requested==sizeof(CoopLobbyEndpointCommand)){
        uint32_t header[3]{};memcpy(header,frame.bytes,sizeof(header));
        if(header[0]==24&&header[1]==1&&header[2]==asar::lobby_requests::Action){
            if(const auto error=profile())return error;
            return asar::lobby_requests::Request(frame);
        }
        if(header[0]==sizeof(CoopLobbyEndpointCommand)&&header[1]==1&&header[2]==CoopLobbyEndpointObserveAction){
            if(const auto error=profile())return error;
            return CoopLobbyEndpointRequest(frame);
        }
        if(header[0]==sizeof(CoopLobbyEndpointCommand)&&header[1]==CoopLobbyHookVersion&&
            (header[2]==CoopLobbyHookMailboxAction||header[2]==CoopLobbyHookControlAction)){
            if(const auto error=profile())return error;
            return CoopLobbyHookRequest(frame);
        }
    }
    if(frame.requested!=sizeof(CoopBridgeCommand))return ERROR_INVALID_PARAMETER;
    CoopBridgeCommand command{};memcpy(&command,frame.bytes,sizeof(command));
    if(command.size!=sizeof(command)||command.version!=2||command.reserved||command.action<1||command.action>4)return ERROR_INVALID_PARAMETER;
    if(const auto error=profile())return error;
    if(command.action!=1&&(!command.instanceGeneration||!command.generation||!command.activationNonce||
        (command.action==2&&(command.port!=1343||!ipv4(command.address)||!command.expectedXuid||!command.identityRevision))))return ERROR_INVALID_PARAMETER;
    AcquireSRWLockExclusive(&gate);DWORD error=ERROR_SUCCESS;
    if(command.action==1){
        publishedObservation.size=sizeof(publishedObservation);publishedObservation.version=2;publishedObservation.pid=processId();
        publishedObservation.creationFileTime=processCreationFileTime();
        error=commands.observe(frame.offset,publishedObservation);
        memcpy(frame.bytes,&publishedObservation,sizeof(publishedObservation));frame.returned=sizeof(publishedObservation);
    } else error = commands.submit(command);
    ReleaseSRWLockExclusive(&gate);return error;
}

#include <windows.h>
#include <cstring>
#include "CampaignDialogueBanks.h"

namespace asar {
namespace {
SRWLOCK lock=SRWLOCK_INIT;
DialogueBankRequests requests;
DialogueBankProgress progress;
bool configured{}, started{};
unsigned char* image{};
uint64_t lastTick{};
template<class T> bool read(uintptr_t address,T& value) noexcept {
    SIZE_T bytes{}; return ReadProcessMemory(GetCurrentProcess(),reinterpret_cast<void*>(address),&value,sizeof(value),&bytes) && bytes==sizeof(value);
}
template<class T> bool read(const void* address,T& value) noexcept { return read(reinterpret_cast<uintptr_t>(address),value); }
bool compatible() noexcept {
    // Supported Forge image plus the exact queue ABI and datum iterator.
    constexpr unsigned char enqueue[]{0x4c,0x89,0x44,0x24,0x18,0x53,0x56,0x57,0x48,0x83,0xec,0x30};
    constexpr unsigned char iterator[]{0x48,0x89,0x5c,0x24,0x08,0x57,0x48,0x83,0xec,0x20};
    constexpr unsigned char request[]{0x40,0x57,0x48,0x83,0xec,0x50,0x80,0x3d};
    return !memcmp(image+0xa3c280,enqueue,sizeof(enqueue)) && !memcmp(image+0x655360,iterator,sizeof(iterator)) &&
        !memcmp(image+0xa3a670,request,sizeof(request));
}
bool nativeReady() noexcept {
    unsigned char disabled{},initialized{};
    return read(image+0x5a756aa,disabled) && !disabled && read(image+0x50b48c1,initialized) && initialized;
}
DialogueBankStatus observe(uint32_t bank) noexcept {
    if (!nativeReady()) return DialogueBankStatus::Unavailable;
    uintptr_t pool{},stride{}; uint32_t capacity{};
    if (!read(image+0x5a3c0d8,pool) || !pool || !read(pool+32,stride) || stride!=96 ||
        !read(pool+48,capacity) || capacity>65536) return DialogueBankStatus::Unavailable;
    struct Iterator { uintptr_t pool; int32_t handle=-1,index=-1; } iterator{pool};
    using Next=uintptr_t(__fastcall*)(Iterator*);
    for (uint32_t count=0;count<=capacity;++count) {
        const auto row=reinterpret_cast<Next>(image+0x655360)(&iterator);
        if (!row) return DialogueBankStatus::Missing;
        uint32_t id{},state{},result{};
        if (!read(row+8,id) || !read(row+36,state) || !read(row+40,result)) return DialogueBankStatus::Unavailable;
        if (id!=bank) continue;
        if (state==3 && result==1) return DialogueBankStatus::Ready;
        if (state==7) return DialogueBankStatus::Failed;
        return DialogueBankStatus::Loading;
    }
    return DialogueBankStatus::Unavailable;
}
bool enqueue(uint32_t bank) noexcept {
    if (!nativeReady()) return false;
    uintptr_t storage{}; uint32_t capacity{};
    if (!read(image+0x5a3c0e8,storage) || !storage || !read(image+0x5a3c0f8,capacity) || !capacity || capacity>65536) return false;
    auto head=reinterpret_cast<volatile LONG64*>(image+0x5a3c0f0);
    auto current=InterlockedCompareExchange64(head,0,0);
    for (unsigned attempt=0;attempt<64;++attempt) {
        const auto index=static_cast<uint32_t>(current);
        if (index==UINT32_MAX || index>=capacity) return false;
        const auto row=storage+48ull*index; uint32_t next{};
        if (!read(row,next) || (next!=UINT32_MAX && next>=capacity)) return false;
        const auto replacement=static_cast<LONG64>((static_cast<uint64_t>(static_cast<uint32_t>(static_cast<uint64_t>(current)>>32)+1)<<32)|next);
        const auto previous=InterlockedCompareExchange64(head,replacement,current);
        if (previous!=current) { current=previous; continue; }
        // Same 28-byte payload as A3A670: tick, logical bank identity,
        // language-selected bank ID, priority, native memory pool, mode, zero.
        // Mode 3 is Forge's resident dialogue request (A896C0); it excludes
        // these banks from opportunistic eviction while the campaign runs.
        const uint32_t request[]{static_cast<uint32_t>(GetTickCount64()),bank,bank,0,0,3,0};
        using Enqueue=void(__fastcall*)(void*,const void*,void*);
        reinterpret_cast<Enqueue>(image+0xa3c280)(image+0x5a3c0e0,request,reinterpret_cast<void*>(row));
        return true;
    }
    return false;
}
void service() {
    const auto now=GetTickCount64();
    if (!started || now-lastTick<250 || progress.fault) return;
    lastTick=now;
    unsigned char disabled{};
    if (read(image+0x5a756aa,disabled) && disabled) { progress.fault=ERROR_INVALID_STATE; return; }
    progress=requests.Tick(now,observe,enqueue);
}
void guardedService() noexcept {
    __try { service(); } __except(EXCEPTION_EXECUTE_HANDLER) { progress.fault=GetExceptionCode(); }
}
}
bool ConfigureCampaignDialogueBanks(const std::vector<uint32_t>& ids) noexcept {
    AcquireSRWLockExclusive(&lock); bool result=false;
    try {
        image=reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
        if (!configured && ids.size()<=128 && compatible()) {
            requests.Configure(ids); progress.required=static_cast<uint32_t>(ids.size()); configured=true; result=true;
        }
    } catch (...) {}
    ReleaseSRWLockExclusive(&lock); return result;
}
void StartCampaignDialogueBanks() noexcept {
    AcquireSRWLockExclusive(&lock); started=configured; ReleaseSRWLockExclusive(&lock);
}
void ServiceCampaignDialogueBanks() noexcept {
    if (!TryAcquireSRWLockExclusive(&lock)) return;
    guardedService(); ReleaseSRWLockExclusive(&lock);
}
DialogueBankProgress ObserveCampaignDialogueBanks() noexcept {
    AcquireSRWLockShared(&lock); const auto result=progress; ReleaseSRWLockShared(&lock); return result;
}
}

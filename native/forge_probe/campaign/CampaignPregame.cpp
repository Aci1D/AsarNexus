#include "CampaignPregame.h"
#include <cstring>
namespace {
unsigned char* image{};
constexpr uint32_t State = 0x641ac70, Vtable = 0x38601b0, Manager = 0x6418e98, Online = 0x50b48c4;
struct Site { uint32_t rva; unsigned char after[6]; size_t size; };
constexpr Site sites[] = {{asar::PregameStatusCallRva,{0x84,0xc0,0x75},3},
    {asar::PregameStartCallRva,{0x45,0x0f,0xb6,0xff,0x84,0xc0},6}};
int32_t relative(uint32_t from, uint32_t to) { return static_cast<int32_t>(to) - static_cast<int32_t>(from + 5); }
bool __fastcall campaign() {
    if (reinterpret_cast<bool(*)()>(image + asar::PregameCheckRva)()) return true;
    if (*reinterpret_cast<volatile unsigned char*>(image + Online)) return false;
    auto state = image + State;
    if (*reinterpret_cast<volatile uintptr_t*>(state) != reinterpret_cast<uintptr_t>(image + Vtable) ||
        *reinterpret_cast<volatile uintptr_t*>(state + 0x30) != reinterpret_cast<uintptr_t>(image + Manager)) return false;
    auto activity = *reinterpret_cast<volatile int32_t*>(state + 0x48);
    return activity == 3 || activity == 6;
}
bool match(unsigned char* base, const Site& site, uint32_t target) {
    auto code = base + site.rva; int32_t displacement{}; memcpy(&displacement, code + 1, 4);
    return code[0] == 0xe8 && displacement == relative(site.rva, target) && !memcmp(code + 5, site.after, site.size);
}
}
DWORD asar::PrepareCampaignPregame(unsigned char* base, PregamePatch& p) noexcept {
    if (!base) return ERROR_INVALID_ADDRESS;
    p.image = base; p.jump.fill(0xcc); p.jump[0] = 0x48; p.jump[1] = 0xb8;
    const auto target = reinterpret_cast<uintptr_t>(&campaign); memcpy(p.jump.data() + 2, &target, 8);
    p.jump[10] = 0xff; p.jump[11] = 0xe0;
    const bool installed = image == base && !memcmp(base + PregameStubRva, p.jump.data(), p.jump.size());
    for (const auto& site : sites) if (!match(base, site, installed ? PregameStubRva : PregameCheckRva)) return ERROR_REVISION_MISMATCH;
    if (*reinterpret_cast<uintptr_t*>(base + State) != reinterpret_cast<uintptr_t>(base + Vtable)) return ERROR_REVISION_MISMATCH;
    memcpy(p.before.data(), base + PregameStubRva, p.before.size());
    if (!installed) for (const auto byte : p.before) if (byte != 0xcc) return ERROR_REVISION_MISMATCH;
    p.installed = installed; return ERROR_SUCCESS;
}
bool asar::CampaignPregameUnchanged(const PregamePatch& p) noexcept {
    if (memcmp(p.image + PregameStubRva, p.before.data(), p.before.size())) return false;
    for (const auto& site : sites) if (!match(p.image, site, p.installed ? PregameStubRva : PregameCheckRva)) return false;
    return true;
}
void asar::CommitCampaignPregame(PregamePatch& p) noexcept {
    if (p.installed) return;
    image = p.image; memcpy(image + PregameStubRva, p.jump.data(), p.jump.size());
    for (const auto& site : sites) {
        auto displacement = relative(site.rva, PregameStubRva); memcpy(image + site.rva + 1, &displacement, 4);
        FlushInstructionCache(GetCurrentProcess(), image + site.rva, 5);
    }
    FlushInstructionCache(GetCurrentProcess(), image + PregameStubRva, p.jump.size()); p.installed = true;
}
DWORD asar::RollbackCampaignPregame(PregamePatch& p) noexcept {
    if (!p.image) return ERROR_INVALID_STATE;
    if (!p.installed) return ERROR_SUCCESS;
    memcpy(p.image + PregameStubRva, p.before.data(), p.before.size());
    for (const auto& site : sites) {
        auto displacement = relative(site.rva, PregameCheckRva);
        memcpy(p.image + site.rva + 1, &displacement, 4);
        FlushInstructionCache(GetCurrentProcess(), p.image + site.rva, 5);
    }
    FlushInstructionCache(GetCurrentProcess(), p.image + PregameStubRva, p.before.size());
    p.installed = false;
    return ERROR_SUCCESS;
}
bool asar::CampaignPregamePatchContains(uintptr_t base, uintptr_t rip) noexcept {
    for (const auto& site : sites) if (rip >= base + site.rva && rip < base + site.rva + 5) return true;
    return rip >= base + PregameStubRva && rip < base + PregameStubRva + 16;
}

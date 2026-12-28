#include "CoopUpdateService.h"
#include "ForgeImageProfile.h"
#include "CoopBridge.h"
#include "CampaignBootstrap.h"
#include "NativePatchSet.h"
#include "TmsClientBridge.h"
#include <atomic>
#include <cstring>
#include <memory>

namespace {
constexpr uint32_t CallRva = 0x8730B0, OriginalRva = 0x869460;
// R12: the aligned qword includes the CALL and the unchanged first three
// bytes of the next CMP. No function prologue is relocated.
constexpr unsigned char Expected[] = {0xe8,0xab,0x63,0xff,0xff,0x44,0x38,0x3d};
constexpr unsigned char OriginalEntry[] = {0x41,0x56,0x48,0x83,0xec,0x40,0x48,0x89,0x5c,0x24,0x58};
SRWLOCK updateGate = SRWLOCK_INIT;
unsigned char* updateImage{}; // immutable after the first install
uint64_t replaced{};
uint32_t updateMode{};
std::unique_ptr<asar::NativePatchSet> thunk;
std::atomic<uint32_t> updateThread{};
std::atomic<uint64_t> updateHits{}, updateTick{};

void __fastcall CoopOnlyUpdate() {
    const auto saved = GetLastError();
    ServiceCoopBridge();
    asar::storage::ServiceTmsClientMainThread();
    updateThread.store(GetCurrentThreadId()); ++updateHits; updateTick.store(GetTickCount64());
    SetLastError(saved);
    reinterpret_cast<void(__fastcall*)()>(updateImage + OriginalRva)();
}

bool Read(const void* source, void* target, size_t bytes) noexcept {
    SIZE_T used{};
    return ReadProcessMemory(GetCurrentProcess(),source,target,bytes,&used) && used == bytes;
}

DWORD UpdateProfile(unsigned char*& image) noexcept {
    image = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
    IMAGE_DOS_HEADER dos{}; IMAGE_NT_HEADERS64 nt{};
    if (!Read(image,&dos,sizeof(dos)) || dos.e_magic != IMAGE_DOS_SIGNATURE ||
        dos.e_lfanew <= 0 || dos.e_lfanew > 4096 || !Read(image+dos.e_lfanew,&nt,sizeof(nt)) ||
        nt.Signature != IMAGE_NT_SIGNATURE || nt.FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 ||
        nt.OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return ERROR_BAD_EXE_FORMAT;
    if (!asar::MatchesForgePeNtHeaders(&nt) ||
        memcmp(image+OriginalRva,OriginalEntry,sizeof(OriginalEntry))) return ERROR_REVISION_MISMATCH;
    return ERROR_SUCCESS;
}

bool CampaignOwns(unsigned char* image) noexcept {
    unsigned char call[8]{}; if (!Read(image+CallRva,call,sizeof(call)) || call[0] != 0xe8 ||
        memcmp(call+5,Expected+5,3)) return false;
    int32_t delta{}; memcpy(&delta,call+1,4);
    const auto* destination = image+CallRva+5+delta;
    unsigned char stub[12]{}; if (!Read(destination,stub,sizeof(stub)) ||
        stub[0] != 0x48 || stub[1] != 0xb8 || stub[10] != 0xff || stub[11] != 0xe0) return false;
    uintptr_t target{}; memcpy(&target,stub+2,8);
    return target == reinterpret_cast<uintptr_t>(&CampaignUpdateUi);
}

DWORD InstallUpdate() {
    unsigned char* image{}; if (const auto error = UpdateProfile(image)) return error;
    if (updateImage && updateImage != image) return ERROR_REVISION_MISMATCH;
    updateImage = image;
    if (updateMode == 1) {
        uint64_t actual{}; memcpy(&actual,image+CallRva,8);
        return actual == replaced ? ERROR_SUCCESS : ERROR_REVISION_MISMATCH;
    }
    if (CampaignOwns(image)) { updateMode = 2; return ERROR_SUCCESS; }
    if (memcmp(image+CallRva,Expected,sizeof(Expected))) return ERROR_REVISION_MISMATCH;
    if (!thunk) {
        auto prepared = std::make_unique<asar::NativePatchSet>();
        if (const auto error = prepared->AllocateNear(image)) return error;
        if (const auto error = prepared->Redirect(image+CallRva,Expected,
                reinterpret_cast<const void*>(&CoopOnlyUpdate),true)) return error;
        memcpy(prepared->sites[0].after.data()+5,Expected+5,3);
        if (const auto error = prepared->Seal()) return error;
        if (const auto error = asar::NativePatchSet::PinModuleFor(reinterpret_cast<const void*>(&CoopOnlyUpdate))) return error;
        memcpy(&replaced,prepared->sites[0].after.data(),8);
        // Keep executable stubs even when an installation attempt fails: an
        // exchange may have become visible before a protection/flush failure.
        prepared->Retain(); thunk = std::move(prepared);
    }
    uint64_t before{}; memcpy(&before,Expected,8);
    const auto error = asar::NativePatchSet::ExchangeInstruction(image+CallRva,8,before,replaced);
    uint64_t actual{}; memcpy(&actual,image+CallRva,8);
    if (actual == replaced) updateMode = 1;
    return error;
}

DWORD ReleaseUpdate() noexcept {
    if (updateMode == 0) return ERROR_SUCCESS;
    if (updateMode == 2) { updateMode = 0; return ERROR_SUCCESS; }
    uint64_t before{}; memcpy(&before,Expected,8);
    const auto error = asar::NativePatchSet::ExchangeInstruction(updateImage+CallRva,8,replaced,before);
    uint64_t actual{}; memcpy(&actual,updateImage+CallRva,8);
    if (actual == before) updateMode = 0;
    return error;
}
}

DWORD CoopUpdateRequest(ProbeFrame& frame) noexcept {
    if (frame.requested != sizeof(CoopUpdateCommand)) return ERROR_INVALID_PARAMETER;
    CoopUpdateCommand command{}; memcpy(&command,frame.bytes,sizeof(command));
    if (command.size != sizeof(command) || command.version != 1 || command.action != CoopUpdateAction ||
        command.reserved || command.control > 2) return ERROR_INVALID_PARAMETER;
    AcquireSRWLockExclusive(&updateGate);
    DWORD error{};
    try {
        if (command.control == 1) error = InstallUpdate();
        if (command.control == 2) error = ReleaseUpdate();
    } catch (...) { error = ERROR_NOT_ENOUGH_MEMORY; }
    const CoopUpdateObservation out{sizeof(out),1,error,updateThread.load(),updateMode,0,updateHits.load(),updateTick.load()};
    ReleaseSRWLockExclusive(&updateGate);
    memcpy(frame.bytes,&out,sizeof(out)); frame.returned = sizeof(out);
    return ERROR_SUCCESS;
}

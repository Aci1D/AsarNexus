// Local URI configuration for the native allocation bootstrap. This replaces
// only the four DS-L OnlineUriDirectory session URI providers, not allocation.
// The engine still validates the URI, creates its own LAN GameId and advances
// lifecycle. No GSG or allocation fields are written here.
#include "DsProbe.h"
#include <cstdio>

namespace dsprobe {
namespace {
constexpr uintptr_t kEntry = 0x20C7A20, kTask = 0x2513CB0;
constexpr uintptr_t kHeartbeat = 0x20C61A0, kInfo = 0x20C6440, kState = 0x20C66E0;
uintptr_t slBase{};
constexpr unsigned char kEntryBytes[] = {0x40,0x55,0x56,0x57,0x41,0x54,0x41,0x55,0x41,0x56,0x41,0x57};
constexpr unsigned char kTaskBytes[] = {0x40,0x55,0x53,0x56,0x57,0x41,0x56,0x48,0x8d,0xac,0x24,0xc0,0xfe,0xff,0xff};
using Unary = void* (*)(void*);
using TextSetter = void (*)(void*,const char*);
using IntSetter = void (*)(void*,int);
using TaskFromUri = void* (*)(void*,void*,void*);

void* localUri(void* result, const void* gameId, const char* suffix, bool serviceLinkTask, int method,bool detailsTask=false) {
    alignas(16) unsigned char uri[384]{}, options[256]{};
    char id[40]{}, path[128]{};
    reinterpret_cast<void (*)(const void*,char*,int)>(exeBase+0x3294C80)(gameId,id,37);
    _snprintf_s(path,sizeof(path),_TRUNCATE,"/h5localds/gamesessions/%s/%s",id,suffix);
    reinterpret_cast<Unary>(exeBase+0x2B31F20)(uri); // native Uri constructor
    reinterpret_cast<TextSetter>(exeBase+0x2B31F44)(uri,"127.0.0.1");
    reinterpret_cast<IntSetter>(exeBase+0x2B31F56)(uri,0); // HTTP
    reinterpret_cast<IntSetter>(exeBase+0x2B31F5C)(uri,80);
    reinterpret_cast<TextSetter>(exeBase+0x2B31F62)(uri,path);
    reinterpret_cast<IntSetter>(exeBase+0x2B31F68)(uri,0); // no remote credentials
    reinterpret_cast<IntSetter>(exeBase+0x2B31FCE)(uri,method);
    if(detailsTask){
        // SessionDetails' EXE task stores Uri at task+192. Heartbeat's
        // task_from_result<Uri> (+0x2513CB0) is a different instantiation
        // (event-backed) and cannot be substituted. Construct/complete through
        // the exact native task implementation used by +0x209C390.
        // Preserve the native ambient execution context (owner[2], ultimately
        // task+144). A zero owner constructs a task whose continuation cannot
        // be scheduled. The wrapper consumes the copied owner triple.
        uint64_t schedulerOwner[3]{},task[2]{};
        reinterpret_cast<Unary>(exeBase+0xB5E1E0)(options);
        reinterpret_cast<void*(*)(void*,void*)>(exeBase+0xB1FFB0)(options,schedulerOwner);
        reinterpret_cast<void*(*)(void*,uint64_t,void*)>(exeBase+0x20DC5F0)(task,2,schedulerOwner);
        reinterpret_cast<void(*)(void*,void*)>(exeBase+0x20DF430)(reinterpret_cast<void*>(task[0]),uri);
        memcpy(result,task,sizeof(task)); // transfer the owned native pair
        reinterpret_cast<Unary>(exeBase+0xB1FEB0)(options);
        log("bootstrap-uri source=local path=%s task=EXE-SessionDetails",path);
        return result;
    }
    // These native task_from_result<Uri> instantiations both consume the URI.
    // State/info callers expect SL's task; details/heartbeat use EXE's bridge.
    // Each uses its own options, event, task implementation and destructors.
    const uintptr_t base = serviceLinkTask ? slBase : exeBase;
    reinterpret_cast<Unary>(base+(serviceLinkTask ? 0x16FC0 : 0xB5E1E0))(options);
    reinterpret_cast<TaskFromUri>(base+(serviceLinkTask ? 0xD58F0 : kTask))(result,uri,options);
    reinterpret_cast<Unary>(base+(serviceLinkTask ? 0x16E60 : 0xB1FEB0))(options);
    log("bootstrap-uri source=local path=%s task=%s",path,serviceLinkTask ? "ServiceLink" : "EXE");
    return result;
}

void* bootstrap(void*, void* out, const void* id) { return localUri(out,id,"gamehostsessiondetails",false,0,true); }
void* heartbeat(void*, void* out, const void* id) { return localUri(out,id,"gamehostheartbeat",false,2); }
void* information(void*, void* out, const void* id) { return localUri(out,id,"gamehostinfo",true,2); }
void* state(void*, void* out, const void* id) { return localUri(out,id,"gamehoststate",true,2); }

LONG CALLBACK breakpoint(EXCEPTION_POINTERS* e) {
    if(e->ExceptionRecord->ExceptionCode!=EXCEPTION_BREAKPOINT) return EXCEPTION_CONTINUE_SEARCH;
    const uintptr_t rva=reinterpret_cast<uintptr_t>(e->ExceptionRecord->ExceptionAddress)-exeBase;
    if(rva==kEntry) e->ContextRecord->Rip=reinterpret_cast<DWORD64>(&bootstrap);
    else if(rva==kHeartbeat) e->ContextRecord->Rip=reinterpret_cast<DWORD64>(&heartbeat);
    else if(rva==kInfo) e->ContextRecord->Rip=reinterpret_cast<DWORD64>(&information);
    else if(rva==kState) e->ContextRecord->Rip=reinterpret_cast<DWORD64>(&state);
    else return EXCEPTION_CONTINUE_SEARCH;
    return EXCEPTION_CONTINUE_EXECUTION;
}
}

bool installBootstrap() noexcept {
    slBase=reinterpret_cast<uintptr_t>(GetModuleHandleW(L"ServiceLink_release.dll"));
    const unsigned char opts[]={0x40,0x53,0x48,0x83,0xec,0x30,0x48,0x8b};
    const unsigned char freeOpts[]={0x40,0x57,0x48,0x83,0xec,0x30,0x48,0xc7};
    const unsigned char guid[]={0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x6c};
    const unsigned char slTask[]={0x48,0x89,0x54,0x24,0x10,0x48,0x89,0x4c,0x24,0x08,0x55,0x53,0x56,0x57,0x41,0x56};
    const unsigned char slOpts[]={0x40,0x57,0x48,0x83,0xec,0x40,0x48,0xc7};
    const unsigned char slFree[]={0x40,0x57,0x48,0x83,0xec,0x30,0x48,0xc7};
    const unsigned char detailsCreate[]={0x48,0x8b,0xc4,0x4c,0x89,0x40,0x18,0x56,0x57,0x41,0x56,0x48,0x83,0xec,0x60,0x48};
    const unsigned char detailsComplete[]={0x40,0x57,0x48,0x83,0xec,0x40,0x48,0xc7,0x44,0x24,0x20,0xfe,0xff,0xff,0xff,0x48};
    if(!slBase || !stampMatches(slBase,asar::profiles::kLocalDsServiceLink) ||
       !bytesMatch(kEntry,kEntryBytes,sizeof(kEntryBytes)) || !bytesMatch(kTask,kTaskBytes,sizeof(kTaskBytes)) ||
       !bytesMatch(kHeartbeat,kEntryBytes,sizeof(kEntryBytes)) ||
       !bytesMatch(kInfo,kEntryBytes,sizeof(kEntryBytes)) || !bytesMatch(kState,kEntryBytes,sizeof(kEntryBytes)) ||
       memcmp(reinterpret_cast<void*>(slBase+0xD58F0),slTask,sizeof(slTask)) ||
       memcmp(reinterpret_cast<void*>(slBase+0x16FC0),slOpts,sizeof(slOpts)) ||
       memcmp(reinterpret_cast<void*>(slBase+0x16E60),slFree,sizeof(slFree)) ||
       !bytesMatch(0xB5E1E0,opts,sizeof(opts)) || !bytesMatch(0xB1FEB0,freeOpts,sizeof(freeOpts)) ||
       !bytesMatch(0x3294C80,guid,sizeof(guid))) {
        log("bootstrap refused: native build/entry mismatch"); return false;
    }
    const unsigned char ownerCopy[]={0x40,0x57,0x48,0x83,0xec,0x30,0x48,0xc7};
    if(!bytesMatch(0x20DC5F0,detailsCreate,sizeof(detailsCreate))||
        !bytesMatch(0xB1FFB0,ownerCopy,sizeof(ownerCopy))||
        !bytesMatch(0x20DF430,detailsComplete,sizeof(detailsComplete)))return false;
    // Verify the exact import thunks used for native URI construction/setters.
    struct Thunk { uintptr_t rva; unsigned char bytes[6]; };
    const Thunk thunks[]={
        {0x2B31F20,{0xff,0x25,0x52,0xec,0xbb,0x00}},
        {0x2B31F44,{0xff,0x25,0xfe,0xeb,0xbb,0x00}},
        {0x2B31F56,{0xff,0x25,0xcc,0xeb,0xbb,0x00}},
        {0x2B31F5C,{0xff,0x25,0xbe,0xeb,0xbb,0x00}},
        {0x2B31F62,{0xff,0x25,0xb0,0xeb,0xbb,0x00}},
        {0x2B31F68,{0xff,0x25,0xa2,0xeb,0xbb,0x00}},
        {0x2B31FCE,{0xff,0x25,0xbc,0xea,0xbb,0x00}}};
    for(const auto& t:thunks) if(!bytesMatch(t.rva,t.bytes,sizeof(t.bytes))) return false;
    if(!AddVectoredExceptionHandler(1,breakpoint)) return false;
    return writeCodeByte(exeBase+kEntry,0xCC) && writeCodeByte(exeBase+kHeartbeat,0xCC) &&
        writeCodeByte(exeBase+kInfo,0xCC) && writeCodeByte(exeBase+kState,0xCC);
}
}

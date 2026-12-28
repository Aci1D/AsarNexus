#include "CoopLobbyOutboundInternal.h"

#include <cstring>
#include <stdexcept>

namespace asar::lobby_outbound {
namespace {

using detail::BodyFn;
using detail::ExecuteFn;
using detail::Message;
using detail::Root;
using detail::SharedPair;
using detail::TextFn;
using detail::kBodyIndex;
using detail::kContentTypeIndex;
using detail::kExecuteIndex;
using detail::kNoLobbyRequest;
using detail::kTypeNameIndex;
using detail::kVtableWords;

SRWLOCK statsGate = SRWLOCK_INIT;
Status published{};

void SetError(Root* root, DWORD error) noexcept {
    AcquireSRWLockExclusive(&root->gate);
    if (!root->error) root->error = error;
    ReleaseSRWLockExclusive(&root->gate);
}

void Count(uint64_t Status::*field) noexcept {
    AcquireSRWLockExclusive(&statsGate);
    ++(published.*field);
    ReleaseSRWLockExclusive(&statsGate);
}

void CountError(uint64_t Status::*field, DWORD error) noexcept {
    AcquireSRWLockExclusive(&statsGate);
    ++(published.*field);
    published.lastError = error;
    published.lastThread = GetCurrentThreadId();
    ReleaseSRWLockExclusive(&statsGate);
}

void AddActive(int delta) noexcept {
    AcquireSRWLockExclusive(&statsGate);
    if (delta > 0) ++published.active;
    else if (published.active) --published.active;
    ReleaseSRWLockExclusive(&statsGate);
}

Root* RootFromControl(void* control) noexcept {
    return CONTAINING_RECORD(control, Root, control);
}

void DestroyOwned(void* control) noexcept {
    auto* root = RootFromControl(control);
    DWORD fault{};
    if (detail::ReleaseNative(root->nativePair, fault)) {
        if (fault) CountError(&Status::released, fault);
        else Count(&Status::released);
    }
    AddActive(-1);
}

void DeleteOwned(void* control) noexcept {
    auto* root = RootFromControl(control);
    HeapFree(GetProcessHeap(), 0, root);
}

void* controlVtable[]{
    reinterpret_cast<void*>(&DestroyOwned),
    reinterpret_cast<void*>(&DeleteOwned),
};

void* __fastcall HookExecute(void*, void*);
void __fastcall HookBody(void*, const void*);
void __fastcall HookContentType(void*, const char*);
void __fastcall HookTypeName(void*, const char*);

extern "C" {
void CoopLobbyOutboundForward00();
void CoopLobbyOutboundForward01();
void CoopLobbyOutboundForward02();
void CoopLobbyOutboundForward04();
void CoopLobbyOutboundForward05();
void CoopLobbyOutboundForward06();
void CoopLobbyOutboundForward07();
void CoopLobbyOutboundForward08();
void CoopLobbyOutboundForward09();
void CoopLobbyOutboundForward10();
void CoopLobbyOutboundForward12();
void CoopLobbyOutboundForward13();
void CoopLobbyOutboundForward14();
void CoopLobbyOutboundForward15();
void CoopLobbyOutboundForward18();

// CFG checks indirect calls against compiler-generated function metadata. MASM
// cannot emit that metadata, so expose compiler-instrumented tail-jump shims.
#pragma optimize("g", on)
__declspec(noreturn) void CoopLobbyOutboundCfgForward00() {
    CoopLobbyOutboundForward00();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward01() {
    CoopLobbyOutboundForward01();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward02() {
    CoopLobbyOutboundForward02();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward04() {
    CoopLobbyOutboundForward04();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward05() {
    CoopLobbyOutboundForward05();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward06() {
    CoopLobbyOutboundForward06();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward07() {
    CoopLobbyOutboundForward07();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward08() {
    CoopLobbyOutboundForward08();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward09() {
    CoopLobbyOutboundForward09();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward10() {
    CoopLobbyOutboundForward10();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward12() {
    CoopLobbyOutboundForward12();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward13() {
    CoopLobbyOutboundForward13();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward14() {
    CoopLobbyOutboundForward14();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward15() {
    CoopLobbyOutboundForward15();
}
__declspec(noreturn) void CoopLobbyOutboundCfgForward18() {
    CoopLobbyOutboundForward18();
}
#pragma optimize("", on)
}

void* MessageVtable[kVtableWords]{
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward00),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward01),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward02),
    reinterpret_cast<void*>(&HookExecute),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward04),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward05),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward06),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward07),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward08),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward09),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward10),
    reinterpret_cast<void*>(&HookBody),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward12),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward13),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward14),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward15),
    reinterpret_cast<void*>(&HookContentType),
    reinterpret_cast<void*>(&HookTypeName),
    reinterpret_cast<void*>(&CoopLobbyOutboundCfgForward18),
};

void __fastcall HookBody(void* self, const void* blob) {
    auto* root = static_cast<Message*>(self)->root;
    const auto incomingError = GetLastError();
    uint32_t bytes{};
    const auto error = detail::CopyBlob(blob, root->body, sizeof(root->body), bytes);
    AcquireSRWLockExclusive(&root->gate);
    root->bodyBytes = bytes;
    root->sawBody = 1;
    root->copyError = error;
    if (error && !root->error) root->error = error;
    ReleaseSRWLockExclusive(&root->gate);
    SetLastError(incomingError);
    try {
        root->nativeBody(root->nativePair.raw, blob);
    } catch (...) {
        SetError(root, ERROR_UNHANDLED_EXCEPTION);
        SetLastError(incomingError);
        throw;
    }
}

void __fastcall HookContentType(void* self, const char* contentType) {
    auto* root = static_cast<Message*>(self)->root;
    const auto incomingError = GetLastError();
    char copied[64]{};
    const auto error = detail::CopyStringExact(contentType, copied, sizeof(copied),
        BondContentType);
    AcquireSRWLockExclusive(&root->gate);
    root->sawContentType = 1;
    root->contentTypeMatches = error == ERROR_SUCCESS ? 1u : 0u;
    if (error && !root->error) root->error = error;
    ReleaseSRWLockExclusive(&root->gate);

    SetLastError(incomingError);
    try {
        root->nativeContentType(root->nativePair.raw, contentType);
    } catch (...) {
        SetError(root, ERROR_UNHANDLED_EXCEPTION);
        SetLastError(incomingError);
        throw;
    }
}

void __fastcall HookTypeName(void* self, const char* typeName) {
    auto* root = static_cast<Message*>(self)->root;
    const auto incomingError = GetLastError();
    char copied[128]{};
    const auto error = detail::CopyString(typeName, copied, sizeof(copied));
    AcquireSRWLockExclusive(&root->gate);
    if (!error) memcpy(root->typeName, copied, sizeof(root->typeName));
    root->sawTypeName = 1;
    if (error && !root->error) root->error = error;
    ReleaseSRWLockExclusive(&root->gate);

    SetLastError(incomingError);
    try {
        root->nativeTypeName(root->nativePair.raw, typeName);
    } catch (...) {
        SetError(root, ERROR_UNHANDLED_EXCEPTION);
        SetLastError(incomingError);
        throw;
    }
}

bool RequestComplete(Root* root) noexcept {
    AcquireSRWLockShared(&root->gate);
    const bool complete = root->copyError == 0 && root->sawBody && root->sawContentType &&
        root->contentTypeMatches && root->sawTypeName && root->bodyBytes &&
        root->path[0] && root->typeName[0];
    ReleaseSRWLockShared(&root->gate);
    return complete;
}

uint32_t RequestKind(const char* typeName) noexcept {
    if (!typeName) return 0;
    __try {
        if (IsLobbyJoinTypeName(typeName)) return 1;
        if (IsLobbyCommandTypeName(typeName)) return 2;
        return 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return 0;
    }
}

void PublishRequest(Root* root) noexcept {
    if (!RequestComplete(root)) return;
    const auto kind = RequestKind(root->typeName);
    if (!kind) return;
    const auto error = lobby_requests::Record(kind, root->method, root->path,
        root->typeName, root->body, root->bodyBytes);
    if (error) {
        SetError(root, error);
        CountError(&Status::mailboxErrors, error);
    } else {
        Count(&Status::published);
    }
}

bool IsAuthorized(Root* root) noexcept {
    if (!root->authorizer) return true;
    try {
        return root->authorizer(root->authorization);
    } catch (...) {
        return false;
    }
}

void* __fastcall HookExecute(void* self, void* taskOutput) {
    auto* root = static_cast<Message*>(self)->root;
    const auto incomingError = GetLastError();
    bool locallyAnswered = false;
    bool suppressNative = false;
    void* nativeResult = taskOutput;
    const bool authorizedBeforeExecute = IsAuthorized(root);
    bool publishAllowed = authorizedBeforeExecute;
    const bool hardAuthoritative = root->hasAuthorization &&
        (root->authorization.flags & AuthorizationBlockNativeFallback) != 0 &&
        IsLobbyControlUri(root->path, root->host, root->method);
    const auto failAuthoritative = [&](const char* reason) {
        SetError(root, ERROR_INVALID_STATE);
        throw std::runtime_error(reason);
    };
    const Request request{root->path, root->host, root->typeName, root->body,
        root->bodyBytes, root->method, root->authorization, root->query};
    // An authoritative request must receive a task even when its lease became
    // stale before Execute. The responder can create the local 503 response;
    // it must not use current authority to revive an old request.
    if (root->responder && (authorizedBeforeExecute || hardAuthoritative) &&
        (RequestComplete(root) || hardAuthoritative)) {
        uintptr_t originalTask{};
        const auto snapshotError = detail::ReadTaskValue(taskOutput, originalTask);
        if (snapshotError) {
            CountError(&Status::invalidTask, snapshotError);
            if (hardAuthoritative) {
                failAuthoritative("invalid-task-snapshot");
            }
        } else {
            bool answered = false;
            bool faulted = false;
            try {
                answered = root->responder(root->responderContext, request, taskOutput);
            } catch (...) {
                faulted = true;
                Count(&Status::responderFaulted);
            }
            if (answered) {
                uintptr_t task{};
                const auto taskError = detail::ReadTaskWord(taskOutput, task);
                if (!taskError) {
                    locallyAnswered = true;
                } else {
                    CountError(&Status::invalidTask, taskError);
                    if (hardAuthoritative) failAuthoritative("responder-invalid-task");
                }
            } else {
                if (!faulted) {
                    Count(&Status::responderRejected);
                }
                uintptr_t resultingTask{};
                const auto resultError = detail::ReadTaskValue(taskOutput, resultingTask);
                if (hardAuthoritative && resultError) {
                    failAuthoritative("task-check-failed");
                } else if (resultError || resultingTask != originalTask) {
                    Count(&Status::responderPollutedTask);
                    suppressNative = true;
                    publishAllowed = false;
                    DWORD restoreError{};
                    if (!detail::RestoreTaskValue(taskOutput, originalTask, restoreError)) {
                        CountError(&Status::taskRestoreFailures, restoreError);
                        SetError(root, restoreError);
                    } else {
                        SetError(root, ERROR_INVALID_STATE);
                    }
                    if (hardAuthoritative) {
                        failAuthoritative(faulted ? "responder-faulted-polluted" : "responder-rejected-polluted");
                    }
                } else if (hardAuthoritative) {
                    failAuthoritative(faulted ? "responder-faulted" : "responder-rejected");
                }
            }
        }
    }

    DWORD resultingError = incomingError;
    if (!locallyAnswered && !suppressNative && !hardAuthoritative) {
        SetLastError(incomingError);
        try {
            nativeResult =
                root->nativeExecute(root->nativePair.raw, taskOutput);
        } catch (...) {
            SetError(root, ERROR_UNHANDLED_EXCEPTION);
            SetLastError(incomingError);
            throw;
        }
        resultingError = GetLastError();
        Count(&Status::nativeExecuted);
    } else {
        if (locallyAnswered) Count(&Status::locallyAnswered);
    }

    if (root->hasAuthorization && root->authorization.leaseId == 0 && !locallyAnswered)
        publishAllowed = false;
    if (publishAllowed) {
        const bool authorizedAfterExecute = IsAuthorized(root);
        if (!authorizedAfterExecute) publishAllowed = false;
    }
    if (publishAllowed) {
        uintptr_t task{};
        const auto taskError = detail::ReadTaskWord(taskOutput, task);
        if (taskError) {
            CountError(&Status::invalidTask, taskError);
            SetError(root, taskError);
        } else {
            PublishRequest(root);
        }
    }
    SetLastError(resultingError);
    return nativeResult;
}

} // namespace

extern "C" void CoopLobbyOutboundResolveForward(void* self, uint32_t slot,
    void** nativeObject, void** nativeTarget) noexcept {
    if (nativeObject) *nativeObject = nullptr;
    if (nativeTarget) *nativeTarget = nullptr;
    if (!self || slot >= kVtableWords || !nativeObject || !nativeTarget)
        return;
    __try {
        auto* root = static_cast<Message*>(self)->root;
        if (!root) return;
        *nativeObject = root->nativePair.raw;
        *nativeTarget = root->nativeVtable[slot];
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *nativeObject = nullptr;
        *nativeTarget = nullptr;
    }
}

DWORD WrapSend(void* sendOutput, const char* path, const char* host,
    uint32_t method, const void* serviceLinkBase, size_t serviceLinkSize,
    Responder responder, void* context,
    const Authorization* authorization, Authorizer authorizer,
    const char* query) noexcept {
    const auto incomingError = GetLastError();
    if (!sendOutput || !serviceLinkBase || !serviceLinkSize ||
        !IsLobbyControlUri(path, host, method)) {
        SetLastError(incomingError);
        return kNoLobbyRequest;
    }

    SharedPair native{};
    auto error = detail::ReadSharedPair(sendOutput, native);
    if (error) {
        SetLastError(incomingError);
        return error;
    }
    void* nativeVtable[kVtableWords]{};
    error = detail::ResolveNative(native, serviceLinkBase, serviceLinkSize, nativeVtable);
    if (error) {
        SetLastError(incomingError);
        return error;
    }
    Authorization authorizationCopy{};
    error = detail::ReadAuthorization(authorization, authorizationCopy);
    if (error) {
        SetLastError(incomingError);
        return error;
    }

    auto* root = static_cast<Root*>(HeapAlloc(GetProcessHeap(),
        HEAP_ZERO_MEMORY, sizeof(Root)));
    if (!root) {
        SetLastError(incomingError);
        return ERROR_NOT_ENOUGH_MEMORY;
    }
    error = detail::CopyPathWithoutQuery(path, root->path, sizeof(root->path));
    if (!error) error = detail::CopyString(host, root->host, sizeof(root->host));
    if (!error) error = detail::CopyOptionalString(query, root->query, sizeof(root->query));
    if (error) {
        HeapFree(GetProcessHeap(), 0, root);
        SetLastError(incomingError);
        return error;
    }

    root->control.vtable = controlVtable;
    root->control.strong = 1;
    root->control.weak = 1;
    root->message.vtable = MessageVtable;
    root->message.root = root;
    InitializeSRWLock(&root->gate);
    root->nativePair = native;
    memcpy(root->nativeVtable, nativeVtable, sizeof(root->nativeVtable));
    root->nativeBody = reinterpret_cast<BodyFn>(nativeVtable[kBodyIndex]);
    root->nativeContentType =
        reinterpret_cast<TextFn>(nativeVtable[kContentTypeIndex]);
    root->nativeTypeName =
        reinterpret_cast<TextFn>(nativeVtable[kTypeNameIndex]);
    root->nativeExecute =
        reinterpret_cast<ExecuteFn>(nativeVtable[kExecuteIndex]);
    root->responder = responder;
    root->responderContext = context;
    root->authorization = authorizationCopy;
    root->authorizer = authorizer;
    root->hasAuthorization = authorization != nullptr ? 1u : 0u;
    root->method = method;
    SharedPair replacement{&root->message, &root->control};
    bool rollbackSucceeded{};
    error = detail::CommitSharedPair(sendOutput, replacement, native, rollbackSucceeded);
    if (error) {
        CountError(&Status::commitFailures, error);
        if (rollbackSucceeded) {
            // Before the successful commit the native pair is still owned by
            // the caller. Free only our unlinked allocation.
            HeapFree(GetProcessHeap(), 0, root);
        } else {
            // The caller's pair may still reach our message. Keep the root
            // alive rather than freeing memory that output can reference.
            CountError(&Status::rollbackFailures, error);
            AddActive(1);
        }
        SetLastError(incomingError);
        return error;
    }
    Count(&Status::wrapped);
    AddActive(1);
    SetLastError(incomingError);
    return ERROR_SUCCESS;
}

Status Snapshot() noexcept {
    Status copy{};
    AcquireSRWLockShared(&statsGate);
    copy = published;
    ReleaseSRWLockShared(&statsGate);
    return copy;
}

} // namespace asar::lobby_outbound

#include "ImageProfiles.h"
#include "CoopLocalPushMessage.h"
#include "CoopNativeTaskOptions.h"

#include <cstring>

namespace asar::coop_local {
namespace {

constexpr uintptr_t kServiceLinkSizeTaskFactoryRva = 0x227E0;
constexpr uintptr_t kServiceLinkSharedOwnerResetRva = 0x72BD0;
constexpr uint64_t kControlMagic = 0x41534B504D534731ull;

struct Root;

struct alignas(8) Message {
    void** vtable;
    Root* root;
    uint64_t bodyBytes;
    unsigned char reserved[0x28]{};
};

struct alignas(8) Control {
    void** vtable;
    volatile LONG strong;
    volatile LONG weak;
    uint64_t magic;
};

struct alignas(8) Root {
    Control control;
    Message message;
};

static_assert(offsetof(Control, strong) == 0x08);
static_assert(offsetof(Control, weak) == 0x0C);
static_assert(offsetof(Root, message) == 0x18);
static_assert(sizeof(Message) == 0x40);
static_assert(sizeof(Root) == 0x58);

using TaskFactory = void* (__fastcall*)(
    void* outTask, uint64_t value, const void* taskOptions);
using TaskRelease = void (__fastcall*)(
    TransportMessage* task, void* object, void* controlBlock);

void* __fastcall Unsupported(void*, void*, void*, size_t) noexcept {
    return nullptr;
}

size_t __fastcall GetBodyLength(Message* message) noexcept;
void* __fastcall ReadBody(Message* message, void* outTask,
                          void* destination, size_t count) noexcept;

void* messageVtable[kCoopLocalPushMessageVtableSlots]{
    reinterpret_cast<void*>(&Unsupported),       // +0x00
    reinterpret_cast<void*>(&Unsupported),       // +0x08
    reinterpret_cast<void*>(&Unsupported),       // +0x10
    reinterpret_cast<void*>(&Unsupported),       // +0x18
    reinterpret_cast<void*>(&Unsupported),       // +0x20
    reinterpret_cast<void*>(&GetBodyLength),     // +0x28
    reinterpret_cast<void*>(&Unsupported),       // +0x30
    reinterpret_cast<void*>(&ReadBody),          // +0x38
};

Root* RootFromControl(void* control) noexcept {
    return CONTAINING_RECORD(
        control, Root, control);
}

void DestroyOwned(void* control) noexcept {
    auto* root = RootFromControl(control);
    root->message.vtable = nullptr;
    root->message.root = nullptr;
    root->message.bodyBytes = 0;
}

void DeleteOwned(void* control) noexcept {
    auto* root = RootFromControl(control);
    HeapFree(GetProcessHeap(), 0, root);
}

void* controlVtable[]{
    reinterpret_cast<void*>(&DestroyOwned),
    reinterpret_cast<void*>(&DeleteOwned),
};

bool ValidMessage(const Message* message) noexcept {
    if (!message || !message->root ||
        message->vtable != messageVtable ||
        message->bodyBytes > CoopLobbyGrantMaxSnapshotBytes)
        return false;
    const auto* root = message->root;
    return root->control.magic == kControlMagic &&
        root->control.vtable == controlVtable &&
        &root->message == message;
}

unsigned char* Body(Message* message) noexcept {
    return reinterpret_cast<unsigned char*>(message->root) +
        sizeof(Root);
}

size_t __fastcall GetBodyLength(Message* message) noexcept {
    if (!ValidMessage(message)) return 0;
    return static_cast<size_t>(message->bodyBytes);
}


bool ResolveSizeTaskFactory(TaskFactory& factory) noexcept {
    factory = nullptr;

    __try {
        auto* base = reinterpret_cast<unsigned char*>(
            GetModuleHandleW(L"ServiceLink_Release_UWP.dll"));
        if (!base) return false;
        constexpr unsigned char factoryBytes[]{
            0x40, 0x55, 0x56, 0x57, 0x48, 0x8D, 0x6C, 0x24,
            0xB9, 0x48, 0x81, 0xEC, 0xC0, 0x00, 0x00, 0x00};
        if (!asar::profiles::MatchesAmd64Pe(base, asar::profiles::kForgeServiceLinkDll) ||
            kServiceLinkSizeTaskFactoryRva >= asar::profiles::kForgeServiceLinkDll.sizeOfImage ||
            memcmp(base + kServiceLinkSizeTaskFactoryRva,
                factoryBytes, sizeof(factoryBytes)) != 0)
            return false;
        factory = reinterpret_cast<TaskFactory>(
            base + kServiceLinkSizeTaskFactoryRva);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        factory = nullptr;
        return false;
    }
}

bool ResolveSharedOwnerReset(TaskRelease& release) noexcept {
    release = nullptr;
    __try {
        auto* base = reinterpret_cast<unsigned char*>(
            GetModuleHandleW(L"ServiceLink_Release_UWP.dll"));
        if (!base) return false;
        if (!asar::profiles::MatchesAmd64Pe(base, asar::profiles::kForgeServiceLinkDll) ||
            kServiceLinkSharedOwnerResetRva >= asar::profiles::kForgeServiceLinkDll.sizeOfImage)
            return false;
        release = reinterpret_cast<TaskRelease>(
            base + kServiceLinkSharedOwnerResetRva);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        release = nullptr;
        return false;
    }
}

bool CopyBody(void* destination, const void* source,
              size_t count) noexcept {
    if ((!destination || !source) && count) return false;
    if (!count) return true;
    __try {
        memcpy(destination, source, count);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void* CallSizeTaskFactory(TaskFactory factory, void* outTask,
                          uint64_t value,
                          const void* taskOptions) noexcept {
    if (!factory || !outTask || !taskOptions) return nullptr;
    __try {
        return factory(outTask, value, taskOptions);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return nullptr;
    }
}

void ReleaseStagingTask(TransportMessage& task) noexcept {
    if (!task.object && !task.controlBlock) return;
    TaskRelease release{};
    if (!ResolveSharedOwnerReset(release)) return;
    __try {
        release(&task, nullptr, nullptr);
        return;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    // The staging pair came from the verified factory. Do not retry a release
    // that faulted; the local copy is discarded without touching either owner.
}

void* CompleteReadTask(TransportMessage& staging,
                       void* outTask) noexcept {
    if (!staging.object || !staging.controlBlock) {
        ReleaseStagingTask(staging);
        return nullptr;
    }
    memcpy(outTask, &staging, sizeof(staging));
    return outTask;
}

void* __fastcall ReadBody(Message* message, void* outTask,
                          void* destination, size_t count) noexcept {
    const auto incomingError = GetLastError();
    void* factoryResult{};
    if (outTask && ValidMessage(message)) {
        const auto available = static_cast<size_t>(message->bodyBytes);
        const auto copied = count < available ? count : available;
        if (CopyBody(destination, Body(message), copied)) {
            TaskFactory factory{};
            if (!ResolveSizeTaskFactory(factory)) {
                SetLastError(incomingError);
                return nullptr;
            }
            TransportMessage staging{};
            {
                CoopNativeTaskOptions options;
                if (!options.Initialize()) {
                    factoryResult = CallSizeTaskFactory(
                        factory, &staging, copied, options.Data());
                }
            }
            if (factoryResult != &staging) {
                ReleaseStagingTask(staging);
                factoryResult = nullptr;
            } else {
                factoryResult = CompleteReadTask(staging, outTask);
            }
        }
    }
    SetLastError(incomingError);
    return factoryResult;
}

bool Build(void*, const CoopLobbyGrantOwned& current,
           TransportMessage& message) noexcept {
    return CreateCoopLocalPushMessage(current, message);
}

void Release(void*, TransportMessage& message) noexcept {
    ReleaseCoopLocalPushMessage(message);
}

} // namespace

bool CreateCoopLocalPushMessageFromBytes(const void* data, size_t size,
                                         TransportMessage& message) noexcept {
    if (message.object || message.controlBlock ||
        !data || !size ||
        size > CoopLobbyGrantMaxSnapshotBytes)
        return false;

    TaskFactory taskFactory{};
    if (!ResolveSizeTaskFactory(taskFactory))
        return false;

    const auto allocationBytes = sizeof(Root) + size;
    auto* root = static_cast<Root*>(
        HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, allocationBytes));
    if (!root) return false;

    root->control.vtable = controlVtable;
    root->control.strong = 1;
    root->control.weak = 1;
    root->control.magic = kControlMagic;
    root->message.vtable = messageVtable;
    root->message.root = root;
    root->message.bodyBytes = static_cast<uint64_t>(size);
    if (!CopyBody(
            reinterpret_cast<unsigned char*>(root) + sizeof(Root),
            data, size)) {
        HeapFree(GetProcessHeap(), 0, root);
        return false;
    }

    TransportMessage staging{
        &root->message, &root->control};
    message = staging;
    return true;
}

bool CreateCoopLocalPushMessage(const CoopLobbyGrantOwned& current,
                                TransportMessage& message) noexcept {
    return CreateCoopLocalPushMessageFromBytes(
        current.snapshot, current.snapshotBytes, message);
}

void ReleaseCoopLocalPushMessage(TransportMessage& message) noexcept {
    const auto pair = message;
    message = {};
    if (!pair.object || !pair.controlBlock) return;

    __try {
        auto* control = static_cast<Control*>(pair.controlBlock);
        if (control->magic != kControlMagic ||
            control->vtable != controlVtable ||
            control->strong <= 0 ||
            control->weak <= 0 ||
            pair.object != &RootFromControl(control)->message)
            return;

        if (InterlockedDecrement(&control->strong) == 0) {
            reinterpret_cast<void(__fastcall*)(void*)>(
                control->vtable[0])(control);
            if (InterlockedDecrement(&control->weak) == 0) {
                reinterpret_cast<void(__fastcall*)(void*)>(
                    control->vtable[1])(control);
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

MessageFactory CoopLocalPushMessageFactory() noexcept {
    return MessageFactory{nullptr, &Build, &Release};
}

bool CoopLocalPushMessageReady() noexcept {
    TaskFactory factory{};
    return ResolveSizeTaskFactory(factory);
}


} // namespace asar::coop_local

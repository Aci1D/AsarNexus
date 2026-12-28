#include "ImageProfiles.h"
#include "CoopLocalResponse.h"
#include "ForgeImageProfile.h"
#include "CoopNativeTaskOptions.h"

#include <algorithm>
#include <array>
#include <cstring>
#include <memory>
#include <new>
#include <string>
#include <utility>
#include <type_traits>
#include <vector>

namespace {

constexpr uintptr_t ForgeTaskFactoryRva = 0x741260;
constexpr uintptr_t ForgeCreateEventRva = 0x741100;
// 741260 copies callers' const task_options into a local 0x58-byte copy via
// 664AC0 (scheduler_ptr, +0x00..+0x17) and 664A90 (cancellation impl, +0x18),
// zeroing +0x20..+0x4F and preserving flags +0x50..+0x51 before 740FB0.
constexpr uintptr_t ForgeCopySchedulerRva = 0x664AC0;
constexpr uintptr_t ForgeCopyCancellationRva = 0x664A90;
constexpr uintptr_t ForgePendingTaskFactoryRva = 0x740FB0;
constexpr uintptr_t ForgeCompleteEventRva = 0x744E20;
constexpr uintptr_t ServiceLinkSizeTaskFactoryRva = 0x227E0;
// ServiceLinkException(this, requestState, httpStatus, format, ...); the native
// response +0x10 (ServiceLink+0x91650) calls it with the format below.
constexpr uintptr_t ServiceLinkExceptionCtorRva = 0x23DB0;
constexpr char ServiceLinkExceptionFormat[] = "Request Failed -- status: %ws : %s";

struct SharedPtrPair {
    void* object;
    void* control;
};

static_assert(sizeof(void*) == 8);
static_assert(sizeof(std::shared_ptr<void>) == sizeof(SharedPtrPair));
static_assert(sizeof(CoopPendingResponseEvent) == sizeof(SharedPtrPair));

using TaskFactory = void* (__fastcall*)(void*, void*, const void*);
using SizeTaskFactory =
    void* (__fastcall*)(void*, uint64_t, const void*);
using ExceptionCtor =
    void* (*)(void*, int32_t, int32_t, const char*, ...);
using CreateEventFactory = void* (__fastcall*)(void*);
using CopyTaskSchedulerFn = void* (__fastcall*)(const void*, void*);
using CopyTaskCancellationFn = void* (__fastcall*)(const void*, void*);
using PendingTaskFactory = void* (__fastcall*)(void*, void*, void*);
using CompleteEventFn = bool (__fastcall*)(void*, void*);
using DestroyControlFn = void (__fastcall*)(void*);

struct PendingTaskApi {
    CreateEventFactory createEvent{};
    CopyTaskSchedulerFn copyScheduler{};
    CopyTaskCancellationFn copyCancellation{};
    PendingTaskFactory createTask{};
    CompleteEventFn completeEvent{};
};

void ReleaseNativeSharedPair(SharedPtrPair& pair) noexcept {
    if (!pair.control) {
        pair = {};
        return;
    }
    __try {
        auto* count = static_cast<volatile LONG*>(pair.control);
        auto** table = *static_cast<void***>(pair.control);
        if (InterlockedDecrement(count + 2) == 0) {
            reinterpret_cast<DestroyControlFn>(table[0])(pair.control);
            if (InterlockedDecrement(count + 3) == 0)
                reinterpret_cast<DestroyControlFn>(table[1])(pair.control);
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    pair = {};
}

template <typename T>
void CopyShared(const std::shared_ptr<T>& source, void* output) noexcept {
    if (!output) return;
    SharedPtrPair pair{};
    memcpy(&pair, &source, sizeof(pair));
    memcpy(output, &pair, sizeof(pair));
    if (pair.control) {
        auto* counter = static_cast<volatile LONG*>(pair.control);
        InterlockedIncrement(counter + 2);
    }
}

// ServiceLink+0x1CF160 is a contiguous 17-slot table. The base declares no
// virtual destructor, so concrete deletion always uses the shared_ptr control
// block's known concrete type rather than invoking a native vptr slot.
class CoopInboundResponseAbi {
public:
    virtual bool Success() noexcept = 0;                         // +0x00
    virtual bool Error() noexcept = 0;                           // +0x08
    virtual void* StatusMessage(void* output) = 0;               // +0x10
    virtual void* CompositeA(void* output) = 0;                  // +0x18
    virtual void* CompositeB(void* output) = 0;                  // +0x20
    virtual int32_t RequestState() noexcept = 0;                 // +0x28
    virtual uint16_t HttpStatus() noexcept = 0;                  // +0x30
    virtual const wchar_t* StatusText() noexcept = 0;            // +0x38
    virtual void* HeaderLookup(void* output,
        const char* header) = 0;                                // +0x40
    virtual void* ContentType(void* output) = 0;                 // +0x48
    virtual void* CopyTimeInfo(void* output) noexcept = 0;      // +0x50
    virtual size_t BodySize() noexcept = 0;                     // +0x58
    virtual void* CopyBody(void* output) noexcept = 0;          // +0x60
    virtual void* CompositeCallback(void* output) = 0;          // +0x68
    virtual size_t StreamSize() noexcept = 0;                   // +0x70
    virtual void* CopyStream(void* output) noexcept = 0;        // +0x78
    virtual void* CompositeOperation(void* output) = 0;         // +0x80

protected:
    ~CoopInboundResponseAbi() = default;
};

static_assert(!std::has_virtual_destructor_v<CoopInboundResponseAbi>);
static_assert(sizeof(CoopInboundResponseAbi) == sizeof(void*));

// Only +0xA0 is consumed by this seam. The preceding declarations preserve
// the native stream-vtable offset; shared_ptr deletion uses the concrete type
// in the control block and therefore does not need a virtual destructor here.
class CoopResponseStreamAbi {
public:
    virtual void* Reserve00() noexcept { return nullptr; }
    virtual void* Reserve08() noexcept { return nullptr; }
    virtual void* Reserve10() noexcept { return nullptr; }
    virtual void* Reserve18() noexcept { return nullptr; }
    virtual void* Reserve20() noexcept { return nullptr; }
    virtual void* Reserve28() noexcept { return nullptr; }
    virtual void* Reserve30() noexcept { return nullptr; }
    virtual void* Reserve38() noexcept { return nullptr; }
    virtual void* Reserve40() noexcept { return nullptr; }
    virtual void* Reserve48() noexcept { return nullptr; }
    virtual void* Reserve50() noexcept { return nullptr; }
    virtual void* Reserve58() noexcept { return nullptr; }
    virtual void* Reserve60() noexcept { return nullptr; }
    virtual void* Reserve68() noexcept { return nullptr; }
    virtual void* Reserve70() noexcept { return nullptr; }
    virtual void* Reserve78() noexcept { return nullptr; }
    virtual void* Reserve80() noexcept { return nullptr; }
    virtual void* Reserve88() noexcept { return nullptr; }
    virtual void* Reserve90() noexcept { return nullptr; }
    virtual void* Reserve98() noexcept { return nullptr; }
    virtual void* ReadAsync(
        void* outTask, void* destination, size_t count) = 0;     // +0xA0

protected:
    ~CoopResponseStreamAbi() = default;
};

static_assert(!std::has_virtual_destructor_v<CoopResponseStreamAbi>);
static_assert(sizeof(CoopResponseStreamAbi) == sizeof(void*));


bool ServiceLinkImageMatches(const unsigned char* base) noexcept {
    return asar::profiles::MatchesAmd64Pe(base, asar::profiles::kForgeServiceLinkDll);
}

DWORD ResolveExceptionCtor(ExceptionCtor& ctor) noexcept {

    __try {
        auto* base = reinterpret_cast<unsigned char*>(
            GetModuleHandleW(L"ServiceLink_Release_UWP.dll"));
        if (!base) return ERROR_MOD_NOT_FOUND;
        constexpr unsigned char ctorBytes[]{
            0x4C, 0x89, 0x4C, 0x24, 0x20, 0x53, 0x55, 0x56,
            0x57, 0x48, 0x81, 0xEC, 0x68, 0x04, 0x00, 0x00};
        if (!ServiceLinkImageMatches(base) ||
            memcmp(base + ServiceLinkExceptionCtorRva, ctorBytes,
                sizeof(ctorBytes)))
            return ERROR_REVISION_MISMATCH;
        ctor = reinterpret_cast<ExceptionCtor>(
            base + ServiceLinkExceptionCtorRva);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        ctor = nullptr;
        return GetExceptionCode();
    }
}

std::string_view StatusTextAscii(uint16_t status) noexcept {
    switch (status) {
    case 200: return "OK";
    case 201: return "Created";
    case 202: return "Accepted";
    case 203: return "Non-Authoritative Information";
    case 204: return "No Content";
    case 205: return "Reset Content";
    case 206: return "Partial Content";
    case 500: return "Internal Server Error";
    case 503: return "Service Unavailable";
    default: return "Unknown HTTP Status";
    }
}

std::wstring_view StatusTextWide(uint16_t status) noexcept {
    switch (status) {
    case 200: return L"OK";
    case 201: return L"Created";
    case 202: return L"Accepted";
    case 203: return L"Non-Authoritative Information";
    case 204: return L"No Content";
    case 205: return L"Reset Content";
    case 206: return L"Partial Content";
    case 500: return L"Internal Server Error";
    case 503: return L"Service Unavailable";
    default: return L"Unknown HTTP Status";
    }
}

int32_t RequestStateFor(uint16_t status) noexcept {
    return status >= 200 && status <= 206 ? 0 : 2;
}

DWORD ResolveSizeTaskFactory(SizeTaskFactory& factory) noexcept {

    __try {
        auto* base = reinterpret_cast<unsigned char*>(
            GetModuleHandleW(L"ServiceLink_Release_UWP.dll"));
        if (!base) return ERROR_MOD_NOT_FOUND;
        constexpr unsigned char factoryBytes[]{
            0x40, 0x55, 0x56, 0x57, 0x48, 0x8D, 0x6C, 0x24,
            0xB9, 0x48, 0x81, 0xEC, 0xC0, 0x00, 0x00, 0x00};
        if (!ServiceLinkImageMatches(base) ||
            memcmp(base + ServiceLinkSizeTaskFactoryRva, factoryBytes,
                sizeof(factoryBytes)))
            return ERROR_REVISION_MISMATCH;
        factory = reinterpret_cast<SizeTaskFactory>(
            base + ServiceLinkSizeTaskFactoryRva);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        factory = nullptr;
        return GetExceptionCode();
    }
}

DWORD CallSizeTaskFactory(SizeTaskFactory factory, void* outTask,
    uint64_t value, const void* taskOptions, void*& result) noexcept {
    __try {
        result = factory(outTask, value, taskOptions);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        result = nullptr;
        return GetExceptionCode();
    }
}

class CoopResponseStream final : public CoopResponseStreamAbi {
public:
    explicit CoopResponseStream(std::span<const std::byte> source) {
        if (!source.empty())
            bytes_.assign(source.begin(), source.end());
    }

    size_t Size() const noexcept {
        return bytes_.size();
    }

    void* ReadAsync(
        void* outTask, void* destination, size_t count) override {
        if (!outTask)
            return nullptr;

        size_t available = 0;
        if (destination && count) {
            AcquireSRWLockExclusive(&readLock_);
            const auto begin = position_;
            const auto remaining = begin < bytes_.size()
                ? bytes_.size() - begin : 0;
            available = std::min(remaining, count);
            if (available)
                memcpy(destination, bytes_.data() + begin, available);
            position_ += available;
            ReleaseSRWLockExclusive(&readLock_);
        }

        SizeTaskFactory factory{};
        if (ResolveSizeTaskFactory(factory))
            return nullptr;


        CoopNativeTaskOptions options;
        if (options.Initialize())
            return nullptr;
        void* result{};
        return CallSizeTaskFactory(
            factory, outTask, available, options.Data(), result)
            ? nullptr : result;
    }

private:
    std::vector<std::byte> bytes_;
    size_t position_{};
    SRWLOCK readLock_ = SRWLOCK_INIT;
};

void* __fastcall CoopResponseBodyAbiAnchor(void*) noexcept {
    return nullptr;
}

void* responseBodyVtable[]{
    reinterpret_cast<void*>(&CoopResponseBodyAbiAnchor)};

// Forge reads this object as:
//   +0x00  self-owned virtual object
//   +0x08  shared_ptr<streambuf>.object
//   +0x10  shared_ptr<streambuf>.control
struct alignas(8) CoopResponseBody final {
public:
    explicit CoopResponseBody(std::shared_ptr<CoopResponseStream> stream)
        : vtable(responseBodyVtable) {
        static_assert(sizeof(stream_) == sizeof(stream));
        memcpy(&stream_, &stream, sizeof(stream_));
        SecureZeroMemory(&stream, sizeof(stream));
    }

    ~CoopResponseBody() noexcept {
        std::shared_ptr<CoopResponseStream> owner;
        memcpy(&owner, &stream_, sizeof(owner));
        SecureZeroMemory(&stream_, sizeof(stream_));
    }

    size_t Size() const noexcept {
        return static_cast<const CoopResponseStream*>(stream_.object)->Size();
    }

    void* vtable;
    SharedPtrPair stream_{};
};

static_assert(sizeof(void*) == 8);
static_assert(offsetof(CoopResponseBody, vtable) == 0x00);
static_assert(offsetof(CoopResponseBody, stream_) == 0x08);
static_assert(sizeof(CoopResponseBody::stream_) == 0x10);

class CoopInboundResponse final : public CoopInboundResponseAbi {
public:
    CoopInboundResponse(std::shared_ptr<CoopResponseBody> body,
        std::string_view contentType, uint16_t httpStatus,
        std::span<const CoopLocalResponseHeader> sourceHeaders,
        const CoopLocalResponseTimeInfo& timeInfo)
        : body_(std::move(body)),
          contentType_(contentType),
          statusText_(StatusTextWide(httpStatus)),
          httpStatus_(httpStatus), timeInfo_(timeInfo) {
        headers_.reserve(sourceHeaders.size());
        for (const auto& header : sourceHeaders)
            headers_.emplace_back(header.name, header.value);
    }

    bool Success() noexcept override {
        return httpStatus_ >= 200 && httpStatus_ <= 206;
    }

    bool Error() noexcept override {
        return !Success();
    }

    // Forge throws this output as ServiceLinkException (see the header). A
    // std::string here left +0x20..+0x3F as stack garbage and every non-2xx
    // local response ended Forge with 0xC0000409.
    void* StatusMessage(void* output) override {
        if (!output) return nullptr;
        if (const DWORD error =
            CoopLocalResponseBuildServiceLinkException(output, httpStatus_)) {
            // No valid exception object can be produced; returning anything
            // would be thrown and destroyed by Forge as garbage.
            EXCEPTION_RECORD record{};
            record.ExceptionCode = 0xE0435345; // 'CSE': ServiceLinkException unavailable
            record.NumberParameters = 1;
            record.ExceptionInformation[0] = error;
            RaiseFailFastException(&record, nullptr, 0);
        }
        return output;
    }

    void* CompositeA(void*) override {
        return nullptr;
    }

    void* CompositeB(void*) override {
        return nullptr;
    }

    int32_t RequestState() noexcept override {
        return RequestStateFor(httpStatus_);
    }

    uint16_t HttpStatus() noexcept override {
        return httpStatus_;
    }

    const wchar_t* StatusText() noexcept override {
        return statusText_.c_str();
    }

    void* HeaderLookup(void* output, const char* header) override {
        if (!output) return nullptr;
        std::string value;
        if (header) {
            const std::string_view key(header);
            for (const auto& [name, stored] : headers_) {
                if (EqualAsciiNoCase(name, key)) {
                    value = stored;
                    break;
                }
            }
        }
        return ::new (output) std::string(std::move(value));
    }

    void* ContentType(void* output) override {
        if (!output) return nullptr;
        return ::new (output) std::string(contentType_);
    }

    void* CopyTimeInfo(void* output) noexcept override {
        if (output) memcpy(output, &timeInfo_, sizeof(timeInfo_));
        return output;
    }

    size_t BodySize() noexcept override {
        return body_->Size();
    }

    void* CopyBody(void* output) noexcept override {
        CopyShared(body_, output);
        return output;
    }

    void* CompositeCallback(void*) override {
        return nullptr;
    }

    size_t StreamSize() noexcept override {
        return BodySize();
    }

    void* CopyStream(void* output) noexcept override {
        return CopyBody(output);
    }

    void* CompositeOperation(void*) override {
        return nullptr;
    }

private:
    static bool EqualAsciiNoCase(
        std::string_view left, std::string_view right) noexcept {
        if (left.size() != right.size()) return false;
        for (size_t i = 0; i < left.size(); ++i) {
            auto fold = [](unsigned char value) constexpr -> unsigned char {
                if (value >= 'A' && value <= 'Z')
                    return static_cast<unsigned char>(value - 'A' + 'a');
                return value;
            };
            if (fold(static_cast<unsigned char>(left[i])) !=
                fold(static_cast<unsigned char>(right[i])))
                return false;
        }
        return true;
    }

    std::shared_ptr<CoopResponseBody> body_;
    std::string contentType_;
    std::wstring statusText_;
    uint16_t httpStatus_;
    std::vector<std::pair<std::string, std::string>> headers_;
    CoopLocalResponseTimeInfo timeInfo_{};
};

DWORD ResolveTaskFactory(TaskFactory& factory) noexcept {

    __try {
        auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
        if (!base) return ERROR_MOD_NOT_FOUND;
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 ||
            dos->e_lfanew > 4096)
            return ERROR_BAD_EXE_FORMAT;
        const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(
            base + dos->e_lfanew);
        constexpr unsigned char forgeTaskFactoryBytes[]{
            0x48, 0x8B, 0xC4, 0x48, 0x89, 0x50, 0x10, 0x55,
            0x57, 0x41, 0x56, 0x48, 0x8D, 0x68, 0xA1, 0x48};
        if (!asar::MatchesForgePeNtHeaders(nt) ||
            nt->FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 ||
            nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
            ForgeTaskFactoryRva >= asar::kForgeImageSize ||
            memcmp(base + ForgeTaskFactoryRva, forgeTaskFactoryBytes,
                sizeof(forgeTaskFactoryBytes)))
            return ERROR_REVISION_MISMATCH;
        factory = reinterpret_cast<TaskFactory>(base + ForgeTaskFactoryRva);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        factory = nullptr;
        return GetExceptionCode();
    }
}

DWORD CallTaskFactory(TaskFactory factory, void* outTask,
    void* responsePair, const void* taskOptions, void*& result) noexcept {
    __try {
        result = factory(outTask, responsePair, taskOptions);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        result = nullptr;
        return GetExceptionCode();
    }
}

DWORD ResolvePendingTaskApi(PendingTaskApi& api) noexcept {

    __try {
        auto* base = reinterpret_cast<unsigned char*>(GetModuleHandleW(nullptr));
        if (!base) return ERROR_MOD_NOT_FOUND;
        const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 ||
            dos->e_lfanew > 4096)
            return ERROR_BAD_EXE_FORMAT;
        const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(
            base + dos->e_lfanew);
        constexpr unsigned char createEventBytes[]{
            0x48, 0x89, 0x4C, 0x24, 0x08, 0x53, 0x48, 0x83,
            0xEC, 0x30, 0x48, 0xC7, 0x44, 0x24, 0x28, 0xFE};
        constexpr unsigned char copySchedulerBytes[]{
            0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83,
            0xEC, 0x30, 0x33, 0xC0, 0x48, 0x8B, 0xDA, 0x48};
        constexpr unsigned char copyCancellationBytes[]{
            0x48, 0x83, 0xEC, 0x18, 0x4C, 0x8B, 0x41, 0x18,
            0xC7, 0x04, 0x24, 0x00, 0x00, 0x00, 0x00, 0x4D};
        constexpr unsigned char pendingTaskBytes[]{
            0x48, 0x8B, 0xC4, 0x4C, 0x89, 0x40, 0x18, 0x48,
            0x89, 0x50, 0x10, 0x55, 0x56, 0x57, 0x48, 0x83};
        constexpr unsigned char completeEventBytes[]{
            0x48, 0x8B, 0xC4, 0x48, 0x89, 0x50, 0x10, 0x56,
            0x57, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57, 0x48};
        if (!asar::MatchesForgePeNtHeaders(nt) ||
            nt->FileHeader.Machine != IMAGE_FILE_MACHINE_AMD64 ||
            nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
            memcmp(base + ForgeCreateEventRva, createEventBytes,
                sizeof(createEventBytes)) ||
            memcmp(base + ForgeCopySchedulerRva, copySchedulerBytes,
                sizeof(copySchedulerBytes)) ||
            memcmp(base + ForgeCopyCancellationRva, copyCancellationBytes,
                sizeof(copyCancellationBytes)) ||
            memcmp(base + ForgePendingTaskFactoryRva, pendingTaskBytes,
                sizeof(pendingTaskBytes)) ||
            memcmp(base + ForgeCompleteEventRva, completeEventBytes,
                sizeof(completeEventBytes)))
            return ERROR_REVISION_MISMATCH;
        api = {
            reinterpret_cast<CreateEventFactory>(base + ForgeCreateEventRva),
            reinterpret_cast<CopyTaskSchedulerFn>(base + ForgeCopySchedulerRva),
            reinterpret_cast<CopyTaskCancellationFn>(
                base + ForgeCopyCancellationRva),
            reinterpret_cast<PendingTaskFactory>(
                base + ForgePendingTaskFactoryRva),
            reinterpret_cast<CompleteEventFn>(base + ForgeCompleteEventRva),
        };
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        api = {};
        return GetExceptionCode();
    }
}

DWORD CallCreatePendingTask(const PendingTaskApi& api, void* outTask,
    SharedPtrPair& outEventPair, const void* taskOptions,
    void*& result) noexcept {
    __try {
        outEventPair = {};
        result = nullptr;
        const auto* created = api.createEvent(&outEventPair);
        if (created != &outEventPair || !outEventPair.object ||
            !outEventPair.control) {
            ReleaseNativeSharedPair(outEventPair);
            return ERROR_INVALID_DATA;
        }
        alignas(8) unsigned char optionsCopy[0x58]{};
        if (api.copyScheduler(taskOptions, optionsCopy) != optionsCopy) {
            ReleaseNativeSharedPair(outEventPair);
            return ERROR_INVALID_DATA;
        }
        if (api.copyCancellation(taskOptions, optionsCopy + 0x18) !=
            optionsCopy + 0x18) {
            SharedPtrPair copiedScheduler{};
            memcpy(&copiedScheduler, optionsCopy, sizeof(copiedScheduler));
            ReleaseNativeSharedPair(copiedScheduler);
            ReleaseNativeSharedPair(outEventPair);
            return ERROR_INVALID_DATA;
        }
        const auto* sourceBytes =
            static_cast<const unsigned char*>(taskOptions);
        optionsCopy[0x50] = sourceBytes[0x50];
        optionsCopy[0x51] = sourceBytes[0x51];
        // 740FB0 consumes the caller-supplied event copy and destroys
        // optionsCopy before returning. Retain one strong reference in
        // outEventPair for later completion on the update thread.
        SharedPtrPair eventCopy = outEventPair;
        InterlockedIncrement(
            static_cast<volatile LONG*>(eventCopy.control) + 2);
        result = api.createTask(outTask, &eventCopy, optionsCopy);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        ReleaseNativeSharedPair(outEventPair);
        result = nullptr;
        return GetExceptionCode();
    }
}

DWORD CallCompletePendingEvent(const PendingTaskApi& api,
    SharedPtrPair& eventPair, SharedPtrPair& responsePair) noexcept {
    __try {
        // 744E20 consumes responsePair (decrementing its strong count) while
        // leaving eventPair owned by the caller.
        (void)api.completeEvent(&eventPair, &responsePair);
        return ERROR_SUCCESS;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return GetExceptionCode();
    }
}

bool CompleteTaskPair(void* task) noexcept {
    if (!task) return false;
    __try {
        SharedPtrPair pair{};
        memcpy(&pair, task, sizeof(pair));
        return pair.object && pair.control;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool ValidInput(const CoopLocalResponseOwned& owned) noexcept {
    if (owned.contentType.data() == nullptr || owned.contentType.empty())
        return false;
    if (!owned.body.empty() && owned.body.data() == nullptr)
        return false;
    if (!owned.headers.empty() && owned.headers.data() == nullptr)
        return false;
    for (const auto& header : owned.headers) {
        if (header.name.data() == nullptr || header.name.empty())
            return false;
        if (!header.value.empty() && header.value.data() == nullptr)
            return false;
    }
    return true;
}

} // namespace

bool CoopLocalResponseClockTicks(int64_t& ticks) noexcept {
    ticks = 0;
    __try {
        const auto* base = reinterpret_cast<const unsigned char*>(
            GetModuleHandleW(L"ServiceLink_Release_UWP.dll"));
        if (!base) return false;
        if (!ServiceLinkImageMatches(base)) return false;
        const auto imported = *reinterpret_cast<const uintptr_t*>(base + 0x1BA2F8);
        const auto runtime = GetModuleHandleW(L"MSVCP140_APP.dll");
        const auto exported = runtime ? GetProcAddress(runtime, "_Xtime_get_ticks") : nullptr;
        if (!imported || imported != reinterpret_cast<uintptr_t>(exported)) return false;
        using Clock = int64_t(__cdecl*)();
        ticks = reinterpret_cast<Clock>(imported)();
        return ticks > 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

DWORD CoopLocalResponseBuildServiceLinkException(void* output, uint16_t httpStatus) {
    if (!output) return ERROR_INVALID_PARAMETER;
    ExceptionCtor ctor{};
    if (const DWORD error = ResolveExceptionCtor(ctor)) return error;
    // String literals: the views are null-terminated.
    ctor(output, RequestStateFor(httpStatus), httpStatus, ServiceLinkExceptionFormat,
        StatusTextWide(httpStatus).data(), StatusTextAscii(httpStatus).data());
    return ERROR_SUCCESS;
}

DWORD CreateCoopLocalResponseTask(
    void* outTask,
    const CoopLocalResponseOwned& owned,
    const void* taskOptions) noexcept {
    const auto incomingError = GetLastError();
    if (!outTask || !taskOptions || !ValidInput(owned)) {
        SetLastError(incomingError);
        return ERROR_INVALID_PARAMETER;
    }

    TaskFactory factory{};
    auto error = ResolveTaskFactory(factory);
    SizeTaskFactory sizeFactory{};
    if (!error) error = ResolveSizeTaskFactory(sizeFactory);
    if (error) {
        SetLastError(incomingError);
        return error;
    }

    try {
        auto stream = std::make_shared<CoopResponseStream>(owned.body);
        auto body = std::make_shared<CoopResponseBody>(std::move(stream));
        auto response = std::make_shared<CoopInboundResponse>(
            std::move(body), owned.contentType, owned.httpStatus,
            owned.headers, owned.timeInfo);

        SharedPtrPair responsePair{};
        memcpy(&responsePair, &response, sizeof(responsePair));

        // 741260 consumes the caller's pair, including while constructing its
        // completed state. Relinquish the local owner before entering the
        // native factory so a caught SEH cannot double-release that pair. If
        // the factory faults before taking the saved pair, the response leaks;
        // that bounded failure mode is safer than an invalid shared_ptr.
        SecureZeroMemory(&response, sizeof(response));
        void* result{};
        error = CallTaskFactory(factory, outTask, &responsePair,
            taskOptions, result);
        SecureZeroMemory(&responsePair, sizeof(responsePair));
        if (!error &&
            (result != outTask || !CompleteTaskPair(outTask)))
            error = ERROR_INVALID_DATA;
    } catch (const std::bad_alloc&) {
        error = ERROR_NOT_ENOUGH_MEMORY;
    } catch (...) {
        error = ERROR_UNHANDLED_EXCEPTION;
    }

    SetLastError(incomingError);
    return error;
}

DWORD CreateCoopPendingResponseTask(
    void* outTask,
    CoopPendingResponseEvent* outEvent,
    const void* taskOptions) noexcept {
    const auto incomingError = GetLastError();
    if (outEvent) *outEvent = {};
    if (!outTask || !outEvent || !taskOptions) {
        SetLastError(incomingError);
        return ERROR_INVALID_PARAMETER;
    }

    PendingTaskApi api{};
    auto error = ResolvePendingTaskApi(api);
    SizeTaskFactory sizeFactory{};
    if (!error) error = ResolveSizeTaskFactory(sizeFactory);
    if (error) {
        SetLastError(incomingError);
        return error;
    }

    SharedPtrPair eventPair{};
    void* result{};
    error = CallCreatePendingTask(
        api, outTask, eventPair, taskOptions, result);
    if (!error && (result != outTask || !CompleteTaskPair(outTask))) {
        ReleaseNativeSharedPair(eventPair);
        error = ERROR_INVALID_DATA;
    }
    if (!error) {
        outEvent->object = eventPair.object;
        outEvent->control = eventPair.control;
    }
    SetLastError(incomingError);
    return error;
}

DWORD CompleteCoopPendingResponseTask(
    CoopPendingResponseEvent* event,
    const CoopLocalResponseOwned& owned) noexcept {
    const auto incomingError = GetLastError();
    if (!event || !event->object || !event->control || !ValidInput(owned)) {
        if (event) ReleaseCoopPendingResponseEvent(event);
        SetLastError(incomingError);
        return ERROR_INVALID_PARAMETER;
    }

    SharedPtrPair eventPair{event->object, event->control};
    *event = {};

    PendingTaskApi api{};
    auto error = ResolvePendingTaskApi(api);
    SizeTaskFactory sizeFactory{};
    if (!error) error = ResolveSizeTaskFactory(sizeFactory);
    if (error) {
        ReleaseNativeSharedPair(eventPair);
        SetLastError(incomingError);
        return error;
    }

    try {
        auto stream = std::make_shared<CoopResponseStream>(owned.body);
        auto body = std::make_shared<CoopResponseBody>(std::move(stream));
        auto response = std::make_shared<CoopInboundResponse>(
            std::move(body), owned.contentType, owned.httpStatus,
            owned.headers, owned.timeInfo);

        SharedPtrPair responsePair{};
        memcpy(&responsePair, &response, sizeof(responsePair));
        SecureZeroMemory(&response, sizeof(response));
        error = CallCompletePendingEvent(api, eventPair, responsePair);
        SecureZeroMemory(&responsePair, sizeof(responsePair));
    } catch (const std::bad_alloc&) {
        error = ERROR_NOT_ENOUGH_MEMORY;
    } catch (...) {
        error = ERROR_UNHANDLED_EXCEPTION;
    }

    ReleaseNativeSharedPair(eventPair);
    SetLastError(incomingError);
    return error;
}

void ReleaseCoopPendingResponseEvent(
    CoopPendingResponseEvent* event) noexcept {
    if (!event) return;
    const auto incomingError = GetLastError();
    SharedPtrPair pair{event->object, event->control};
    *event = {};
    ReleaseNativeSharedPair(pair);
    SetLastError(incomingError);
}

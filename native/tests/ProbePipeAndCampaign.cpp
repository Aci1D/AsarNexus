#include "NativeTests.h"

#include "AsyncTextureUpload.h"
#include "BankDependencyPreparation.h"
#include "RenderGate.h"
#include "BankPostDispatch.h"
#include "CampaignAutoAdvance.h"
#include "CampaignBootstrapInternal.h"
#include "CampaignEntryRoute.h"
#include "CampaignInputBindings.h"
#include "CampaignLocalReportData.h"
#include "CampaignRequestIdentity.h"
#include "CampaignSelectionPolicy.h"
#include "CampaignSpartanChoice.h"
#include "CoopBridgeQueue.h"
#include "CoopLanJoinQueue.h"
#include "ProbePipeSession.h"
#include "miniz.h"

#include <array>
#include <atomic>
#include <cstring>
#include <memory>
#include <thread>
#include <vector>

#define ASAR_TEST_MATERIAL_PIN_STREAMING
#include "MaterialPinStreaming.cpp"
#undef ASAR_TEST_MATERIAL_PIN_STREAMING

namespace {
CoopLanJoinQueue joinCommands;
DWORD (WINAPI* probeRequest)(ProbeFrame*) noexcept;

DWORD WINAPI dispatchFrame(ProbeFrame* frame) noexcept {
    if (frame->magic != kProbeFrameMagic || frame->version != kProbeFrameVersion)
        return ERROR_INVALID_PARAMETER;
    if (frame->operation == 39 && frame->requested == sizeof(CoopLanJoinCommand))
        return joinCommands.request(*frame);
    return probeRequest(frame);
}

bool transfer(HANDLE pipe, void* buffer, DWORD bytes, bool write) {
    TestHandle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    check(static_cast<bool>(event), "Test I/O event");
    auto* cursor = static_cast<unsigned char*>(buffer);
    while (bytes) {
        OVERLAPPED request{};
        request.hEvent = event;
        ResetEvent(event);
        DWORD completed{};
        const auto done = write ? WriteFile(pipe, cursor, bytes, &completed, &request)
                                : ReadFile(pipe, cursor, bytes, &completed, &request);
        if (!done) {
            if (GetLastError() != ERROR_IO_PENDING) return false;
            if (WaitForSingleObject(event, 1500) != WAIT_OBJECT_0) {
                CancelIoEx(pipe, &request);
                (void)GetOverlappedResult(pipe, &request, &completed, TRUE);
                return false;
            }
            if (!GetOverlappedResult(pipe, &request, &completed, FALSE)) return false;
        }
        if (!completed || completed > bytes) return false;
        bytes -= completed;
        cursor += completed;
    }
    return true;
}

void testProbePipe(const std::filesystem::path& products) {
    const auto image = products / L"injector" / ActiveBuildConfigDir() / L"AsarNexus.ForgeProbe.dll";
    const std::unique_ptr<std::remove_pointer_t<HMODULE>, decltype(&FreeLibrary)> module(
        LoadLibraryW(image.c_str()), FreeLibrary);
    check(static_cast<bool>(module), "Load actual ForgeProbe for frame dispatch");
    probeRequest = reinterpret_cast<decltype(probeRequest)>(GetProcAddress(module.get(), "AsarProbe"));
    check(probeRequest != nullptr, "Resolve the production probe dispatcher");
    const auto name = L"\\\\.\\pipe\\asarnexus-native-tests-" + std::to_wstring(GetCurrentProcessId());
    TestHandle server(CreateNamedPipeW(name.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_REJECT_REMOTE_CLIENTS, 1, 4096, 4096, 0, nullptr));
    TestHandle stop(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    TestHandle workerIo(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    check(server && stop && workerIo, "Persistent pipe fixture");
    const auto client = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0,
        nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
    check(client != INVALID_HANDLE_VALUE, "Open persistent pipe client");
    std::jthread worker([&](std::stop_token token) {
        TestHandle connection(client);
        std::stop_callback cancel(token, [&] { SetEvent(stop); });
        auto frame = std::make_unique<ProbePipeMessage>();
        ServeProbePipeFrames(connection, stop, workerIo, *frame, &dispatchFrame);
    });

    auto wire = std::make_unique<ProbePipeMessage>();
    uint64_t nextId{};
    const auto roundtrip = [&](const CoopLanJoinCommand* command, bool badFrame = false) {
        wire->header = {kProbePipeEnvelopeMagic, kProbePipeEnvelopeVersion, ++nextId};
        wire->frame = {};
        wire->frame.magic = badFrame ? 0 : kProbeFrameMagic;
        wire->frame.version = kProbeFrameVersion;
        wire->frame.operation = 39;
        if (command) {
            memcpy(wire->frame.bytes, command, sizeof(*command));
            wire->frame.requested = sizeof(*command);
        } else {
            CoopBridgeCommand sample{};
            sample.size = sizeof(sample);
            sample.version = 2;
            sample.action = 1;
            memcpy(wire->frame.bytes, &sample, sizeof(sample));
            wire->frame.requested = sizeof(sample);
        }
        check(transfer(server, wire.get(), sizeof(*wire), true) &&
            transfer(server, wire.get(), sizeof(*wire), false), "Persistent pipe replied without waiting on update thread");
        check(wire->header.requestId == nextId, "Echo request id");
        CoopLanJoinObservation observed{};
        if (wire->frame.returned == sizeof(observed)) memcpy(&observed, wire->frame.bytes, sizeof(observed));
        return observed;
    };

    CoopLanJoinCommand join{};
    join.size = sizeof(join);
    join.version = CoopLanJoinVersion;
    join.action = CoopLanJoinAction;
    join.xuid = 7;
    join.identityRevision = 2;
    join.leaseId = 3;
    join.lobbyGuid.Data1 = 42;
    join.handle[0] = 61;
    strcpy_s(join.address, "ignored");
    const auto accepted = roundtrip(&join);
    check(wire->frame.error == ERROR_IO_PENDING && accepted.attempts == 1 &&
        accepted.xuid == join.xuid && accepted.leaseId == join.leaseId, "Join pending with correlation");

    CoopLanJoinCommand claimed{};
    CoopLanJoinObservation completion{};
    check(joinCommands.claim(claimed, completion) && claimed.handle[0] == 61, "Update thread claims one command");
    const auto stalledAt = GetTickCount64();
    auto observe = CoopLanJoinCommand{sizeof(join), CoopLanJoinVersion, CoopLanJoinAction, CoopLanJoinFlagObserve};
    check(roundtrip(&observe).error == ERROR_IO_PENDING && wire->frame.error == ERROR_SUCCESS, "Observe in-flight join");
    check(roundtrip(&join).attempts == 0 && wire->frame.error == ERROR_BUSY, "Join slot cannot be overwritten");
    while (GetTickCount64() - stalledAt < 2000) Sleep(50);
    roundtrip(nullptr);
    check(wire->frame.error == ERROR_ACCESS_DENIED && roundtrip(&observe).attempts == 1,
        "Action 1 reaches the real package guard while an independent Action 36 is in flight");
    completion.error = ERROR_SUCCESS;
    completion.executedTick = GetTickCount64();
    joinCommands.complete(completion);
    const auto completed = roundtrip(&observe);
    check(completed.attempts == accepted.attempts && completed.error == ERROR_SUCCESS &&
        completed.executedTick != 0, "Main-thread completion replaces pending for the same attempt");
    check(roundtrip(&join).attempts == 2 && wire->frame.error == ERROR_IO_PENDING, "Completion frees join slot");
    roundtrip(nullptr, true);
    check(wire->frame.error == ERROR_INVALID_PARAMETER, "Malformed payload is refused");
    wire->header.magic = 0;
    check(transfer(server, wire.get(), sizeof(*wire), true), "Send malformed envelope");
    check(!transfer(server, wire.get(), sizeof(*wire), false), "Malformed envelope closes the pipe");
    worker.join();
}

void testRequestIdentity() {
    std::atomic<bool> ready{}, done{};
    std::jthread writer([&] {
        while (!ready.load()) YieldProcessor();
        for (uint32_t map = 1; map <= 10000; ++map) asar::BeginCampaignPresentation(map);
        done = true;
    });
    ready = true;
    bool consistent = true;
    do {
        asar::CampaignObservationIdentity read{};
        if (asar::TryObserveCampaignIdentity(read) && read.generation)
            consistent &= read.tick && read.mapId == read.generation;
    } while (!done.load());
    writer.join();
    check(consistent && asar::ObserveCampaignIdentity().generation == 10000, "Campaign identity is a coherent snapshot");
}

const asar::campaign_report::Guid kTestLanMatchGuid{0x1122334455667788ull, 0x99aabbccddeeff00ull};

const asar::campaign_report::Guid* __fastcall fakeLanMatchValid(uintptr_t) {
    return &kTestLanMatchGuid;
}

const asar::campaign_report::Guid* __fastcall fakeLanMatchBadPointer(uintptr_t) {
    return reinterpret_cast<const asar::campaign_report::Guid*>(static_cast<uintptr_t>(0x1234));
}

const asar::campaign_report::Guid* __fastcall fakeLanMatchFault(uintptr_t provider) {
    auto* nullTarget = reinterpret_cast<volatile int*>(provider - provider);
    *nullTarget = 1;
    return nullptr;
}

alignas(8) uintptr_t gTestValidLanVtable[32]{};
alignas(8) uintptr_t gTestBadPtrLanVtable[32]{};
alignas(8) uintptr_t gTestFaultLanVtable[32]{};
alignas(8) uintptr_t gTestOutOfRangeGetterVtable[32]{};

void testLanMatchResolutionSafety() {
    const auto moduleBase = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(moduleBase);
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(moduleBase + dos->e_lfanew);
    const size_t imageSize = nt->OptionalHeader.SizeOfImage;
    constexpr size_t kProviderOffset = 0xa678 + 0x198;
    constexpr size_t kGetterSlot = 0xa0 / sizeof(uintptr_t);

    std::vector<unsigned char> sessionContainer(kProviderOffset + sizeof(uintptr_t));
    const auto containerAddr = reinterpret_cast<uintptr_t>(sessionContainer.data());
    const auto setVtable = [&](uintptr_t vtable) {
        memcpy(sessionContainer.data() + kProviderOffset, &vtable, sizeof(vtable));
    };

    asar::campaign_report::Guid out{};
    check(!asar::campaign_report::TryResolveLanMatchId(0, moduleBase, imageSize, out) && out.empty(),
        "Null sessionContainer falls back safely");

    setVtable(0);
    check(!asar::campaign_report::TryResolveLanMatchId(containerAddr, moduleBase, imageSize, out) && out.empty(),
        "Null vtable falls back safely");

    uintptr_t stackVtable[32]{};
    stackVtable[kGetterSlot] = reinterpret_cast<uintptr_t>(&fakeLanMatchValid);
    setVtable(reinterpret_cast<uintptr_t>(stackVtable));
    check(!asar::campaign_report::TryResolveLanMatchId(containerAddr, moduleBase, imageSize, out) && out.empty(),
        "Out-of-image vtable is rejected without invoking getter");

    gTestOutOfRangeGetterVtable[kGetterSlot] = 0xdeadbeefull;
    setVtable(reinterpret_cast<uintptr_t>(gTestOutOfRangeGetterVtable));
    check(!asar::campaign_report::TryResolveLanMatchId(containerAddr, moduleBase, imageSize, out) && out.empty(),
        "Out-of-image getter pointer is rejected without calling it");

    gTestFaultLanVtable[kGetterSlot] = reinterpret_cast<uintptr_t>(&fakeLanMatchFault);
    setVtable(reinterpret_cast<uintptr_t>(gTestFaultLanVtable));
    check(!asar::campaign_report::TryResolveLanMatchId(containerAddr, moduleBase, imageSize, out) && out.empty(),
        "Faulting in-image getter is caught by SEH and falls back safely");

    gTestBadPtrLanVtable[kGetterSlot] = reinterpret_cast<uintptr_t>(&fakeLanMatchBadPointer);
    setVtable(reinterpret_cast<uintptr_t>(gTestBadPtrLanVtable));
    check(!asar::campaign_report::TryResolveLanMatchId(containerAddr, moduleBase, imageSize, out) && out.empty(),
        "Invalid pointer returned by getter is rejected safely");

    gTestValidLanVtable[kGetterSlot] = reinterpret_cast<uintptr_t>(&fakeLanMatchValid);
    setVtable(reinterpret_cast<uintptr_t>(gTestValidLanVtable));
    check(asar::campaign_report::TryResolveLanMatchId(containerAddr, moduleBase, imageSize, out) &&
        out == kTestLanMatchGuid,
        "Valid in-image vtable and getter resolve LAN match GUID");
}

void testInflate() {
    const std::array<unsigned char, 16> encoded{
        0x78, 0x9c, 0xcb, 0x48, 0xcd, 0xc9, 0xc9, 0x57, 0xc8, 0x40, 0x90, 0x00, 0x3a, 0x2e, 0x06, 0x7d};
    std::array<unsigned char, 18> decoded{};
    mz_ulong size = static_cast<mz_ulong>(decoded.size());
    check(mz_uncompress(decoded.data(), &size, encoded.data(), static_cast<mz_ulong>(encoded.size())) == MZ_OK &&
        size == 17 && !memcmp(decoded.data(), "hello hello hello", 17), "Decode an independent zlib block");
}

void testColdLoadPrePromotedShaderBanks() {
    using namespace asar;
    using Row = std::array<unsigned char, 88>;
    std::array<Row, 7> rows{};
    Row alternate{};
    std::array<unsigned char, 16> bankRoot{};
    std::array<std::array<unsigned char, 108>, 5> mats{};
    auto address = [](const auto& buffer) { return reinterpret_cast<uintptr_t>(buffer.data()); };
    auto put = [](auto& buffer, size_t offset, auto value) { memcpy(buffer.data() + offset, &value, sizeof(value)); };
    const std::array existing{address(mats[2])};
    const std::array materialList{address(existing), address(existing) + sizeof(existing)};
    const uintptr_t image = address(materialList) - 0x61b0318;
    const BankDependencyPool pool{address(rows), static_cast<uint32_t>(rows.size())};
    static uintptr_t rebindAddress{};
    static unsigned rebindReads{};
    const auto read = [](uintptr_t at, void* target, size_t count) {
        if (at == rebindAddress && count == sizeof(uint32_t) && ++rebindReads == 2) {
            const uint32_t otherBank = 99;
            memcpy(target, &otherBank, sizeof(otherBank));
            return true;
        }
        SIZE_T returned{};
        return ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(at), target, count, &returned) &&
            returned == count;
    };
    constexpr uint32_t bankHandle = 7;
    constexpr BankDependencyKey bankKey{0x1188232, 0x3456};
    put(rows[0], 0, bankHandle);
    put(rows[0], 8, address(alternate));
    put(rows[0], 40, address(bankRoot));
    put(rows[0], 80, uint16_t{0x8000});
    put(alternate, 0, bankHandle);
    put(alternate, 16, bankKey);
    put(alternate, 40, address(bankRoot));
    put(bankRoot, 0, image + 0x3624758);
    put(bankRoot, 12, bankHandle);

    PrePromotedShaderBank captured{};
    check(TryInspectPrePromotedShaderBank(image, pool, read, address(rows[0]), captured) &&
        captured.handle == bankHandle && captured.key == bankKey && captured.root == address(bankRoot),
        "Cold swap captures the verified replacement bank");
    const auto rooted = captured;
    put(alternate, 40, uintptr_t{});
    check(TryInspectPrePromotedShaderBank(image, pool, read, address(rows[0]), captured) && !captured.root,
        "Cold swap keeps a rootless replacement dependency using the base root for type validation");
    put(alternate, 80, uint16_t{0x8000});
    check(!TryInspectPrePromotedShaderBank(image, pool, read, address(alternate), captured) &&
        !TryInspectPrePromotedShaderBank(image, pool, read, address(rows[0]), captured),
        "Loom cancel cannot capture an alternate row or an unloading replacement");

    put(alternate, 80, uint16_t{});
    rows[0] = alternate; // Native swapIn copies the replacement identity and clears +8.
    check(IsCurrentPrePromotedShaderBank(image, pool, read, captured), "A current rootless cold bank keeps its dependency");
    put(rows[0], 40, address(bankRoot));
    check(IsCurrentPrePromotedShaderBank(image, pool, read, rooted) &&
        IsCurrentPrePromotedShaderBank(image, pool, read, captured), "The live bank root matches the promoted identity");
    put(rows[0], 8, address(alternate));
    check(!IsCurrentPrePromotedShaderBank(image, pool, read, rooted), "The native reload owns banks with a current alternate");
    put(rows[0], 8, uintptr_t{});
    put(rows[0], 16, BankDependencyKey{bankKey.asset, 0x4567});
    check(!IsCurrentPrePromotedShaderBank(image, pool, read, rooted), "A reused bank handle with a different key is not cold promoted");
    put(rows[0], 16, bankKey);
    put(rows[0], 80, uint16_t{0x8000});
    check(!IsCurrentPrePromotedShaderBank(image, pool, read, rooted), "An unloading bank is not cold promoted");
    put(rows[0], 80, uint16_t{});
    put(bankRoot, 12, uint32_t{99});
    check(!IsCurrentPrePromotedShaderBank(image, pool, read, rooted) &&
        !IsCurrentPrePromotedShaderBank(image, pool, read, captured), "A live root must still name the captured bank");
    put(bankRoot, 12, bankHandle);
    for (uint32_t i = 0; i < mats.size(); ++i) {
        put(mats[i], 0, image + 0x3623a20);
        put(mats[i], 104, i == 4 ? uint32_t{99} : bankHandle);
        put(rows[i + 1], 0, ((i + 1) << 15) | 1);
        put(rows[i + 1], 40, address(mats[i]));
    }
    put(rows[4], 80, uint16_t{0x8000});
    put(rows[6], 0, (6u << 15) | 1);
    put(rows[6], 40, address(mats[0]));
    const auto snapshot = rows;
    std::vector<uintptr_t> added;
    const auto collect = [&] {
        return CollectPersistentMaterialsForPromotedBanks(image, pool, snapshot.front().data(), sizeof(snapshot),
            read, &rooted, 1, added) == ERROR_SUCCESS;
    };
    check(collect() && added == std::vector{address(mats[0]), address(mats[1])},
        "Promoted-bank scan enqueues only missing persistent materials and removes duplicate roots");
    put(rows[2], 80, uint16_t{0x8000});
    check(collect() && added == std::vector{address(mats[0])}, "A live unload overrides the persistent material snapshot");
    put(rows[2], 80, uint16_t{});
    rebindAddress = address(mats[1]) + 104;
    rebindReads = 0;
    check(collect() && added == std::vector{address(mats[0])}, "A material rebound between reads is not enqueued");
    rebindAddress = 0;
}

using namespace asar::pinstreaming;

struct MaterialPinTestImage {
    enum Tag : size_t {
        ScriptMaterial, Scenery, Biped, Bitmap, Model, RenderModel,
        SharedMaterial, VariantZeroMaterial, VariantOneMaterial, BurstBegin,
        TagCount = BurstBegin + 300
    };
    enum Group : size_t { Object, Unit, BipedGroup, SceneryGroup, Material, BitmapGroup, ModelGroup, RenderModelGroup, GroupCount };

    static constexpr uint32_t ImageBytes = 0x0751A000;
    static constexpr unsigned char InstanceCall[] = {0xe8, 0xc2, 0xf2, 0x0f, 0x00};
    static constexpr uint32_t handle(size_t index) noexcept { return static_cast<uint32_t>(index << 15) | 1u; }

    struct FreeImage {
        void operator()(unsigned char* address) const noexcept { VirtualFree(address, 0, MEM_RELEASE); }
    };
    std::unique_ptr<unsigned char, FreeImage> image{
        static_cast<unsigned char*>(VirtualAlloc(nullptr, ImageBytes, MEM_RESERVE, PAGE_NOACCESS))};
    std::array<unsigned char, 0x60> pool{};
    std::array<std::array<unsigned char, TagGroupStride>, GroupCount> groups{};
    std::array<std::array<unsigned char, RowBytes>, TagCount> rows{};
    std::array<std::array<unsigned char, 0xc0>, TagCount> roots{};
    std::array<uintptr_t, TagCount> fastTable{};

    template<class T> static void put(void* buffer, size_t offset, T value) noexcept {
        memcpy(static_cast<unsigned char*>(buffer) + offset, &value, sizeof(value));
    }
    uintptr_t address() const noexcept { return reinterpret_cast<uintptr_t>(image.get()); }
    uintptr_t groupsEnd() const noexcept { return reinterpret_cast<uintptr_t>(groups.data()) + sizeof(groups); }

    void commit(uint32_t rva, size_t size) {
        check(image && VirtualAlloc(image.get() + rva, size, MEM_COMMIT, PAGE_READWRITE),
            "Commit synthetic Forge PE region");
    }

    MaterialPinTestImage() {
        commit(0, 0x1000);
        auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(image.get());
        dos->e_magic = IMAGE_DOS_SIGNATURE;
        dos->e_lfanew = 0x80;
        auto* nt = reinterpret_cast<IMAGE_NT_HEADERS64*>(image.get() + dos->e_lfanew);
        nt->Signature = IMAGE_NT_SIGNATURE;
        nt->FileHeader.Machine = IMAGE_FILE_MACHINE_AMD64;
        nt->FileHeader.SizeOfOptionalHeader = sizeof(IMAGE_OPTIONAL_HEADER64);
        nt->OptionalHeader.Magic = IMAGE_NT_OPTIONAL_HDR64_MAGIC;
        nt->OptionalHeader.SizeOfImage = ImageBytes;

        commit(TagPoolRva, sizeof(uintptr_t));
        commit(FastTagTableRva, sizeof(uintptr_t));
        commit(TagGroupsBeginRva, sizeof(uintptr_t) * 2);
        put(image.get(), TagPoolRva, reinterpret_cast<uintptr_t>(pool.data()));
        publishFastTable(true);
        put(image.get(), TagGroupsBeginRva, reinterpret_cast<uintptr_t>(groups.data()));
        put(image.get(), TagGroupsEndRva, groupsEnd());
        put(pool.data(), 0x20, uint64_t{RowBytes});
        put(pool.data(), 0x4c, uint32_t{TagCount});
        put(pool.data(), 0x58, reinterpret_cast<uintptr_t>(rows.data()));

        const uint32_t types[GroupCount]{
            ObjectGroup, 0x756e6974u, 0x62697064u, 0x7363656eu, MaterialGroup, 0x6269746du, 0x686c6d74u, 0x6d6f6465u};
        const uint32_t parents[GroupCount]{
            UINT32_MAX, ObjectGroup, types[Unit], ObjectGroup, UINT32_MAX, UINT32_MAX, UINT32_MAX, UINT32_MAX};
        for (size_t i = 0; i < GroupCount; ++i) {
            put(groups[i].data(), 0x0c, types[i]);
            put(groups[i].data(), 0x10, parents[i]);
        }
        for (size_t i = 0; i < TagCount; ++i) {
            put(rows[i].data(), 0, handle(i));
            put(rows[i].data(), 0x20, reinterpret_cast<uintptr_t>(groups[Material].data()));
            put(rows[i].data(), 0x28, reinterpret_cast<uintptr_t>(roots[i].data()));
            put(rows[i].data(), 0x40, uint8_t{1});
            put(roots[i].data(), 0x0c, handle(i));
            fastTable[i] = reinterpret_cast<uintptr_t>(roots[i].data());
        }
        put(rows[Scenery].data(), 0x20, reinterpret_cast<uintptr_t>(groups[SceneryGroup].data()));
        put(rows[Biped].data(), 0x20, reinterpret_cast<uintptr_t>(groups[BipedGroup].data()));
        put(rows[Bitmap].data(), 0x20, reinterpret_cast<uintptr_t>(groups[BitmapGroup].data()));
        put(rows[Model].data(), 0x20, reinterpret_cast<uintptr_t>(groups[ModelGroup].data()));
        put(rows[RenderModel].data(), 0x20, reinterpret_cast<uintptr_t>(groups[RenderModelGroup].data()));
        put(roots[Biped].data(), 0xbc, handle(Model));
        put(roots[Scenery].data(), 0xbc, handle(Model));
        put(roots[Model].data(), 0x2c, handle(RenderModel));
    }

    void setGroup(Tag tag, Group group) noexcept {
        put(rows[tag].data(), 0x20, reinterpret_cast<uintptr_t>(groups[group].data()));
    }

    void publishFastTable(bool ready) {
        put(image.get(), FastTagTableRva, ready ? reinterpret_cast<uintptr_t>(fastTable.data()) : uintptr_t{});
    }

    void writeSignatures() {
        const auto write = [&](uint32_t at, const auto& bytes) {
            commit(at, sizeof(bytes));
            memcpy(image.get() + at, bytes, sizeof(bytes));
        };
        constexpr unsigned char walk[]{
            0x40, 0x57, 0x48, 0x83, 0xec, 0x40, 0x48, 0xc7, 0x44, 0x24, 0x20, 0xfe, 0xff, 0xff, 0xff, 0x48};
        constexpr unsigned char append[]{0x48, 0x83, 0xc1, 0x18, 0xe9, 0x67, 0x3b, 0x00, 0x00};
        constexpr unsigned char lock[]{
            0x40, 0x53, 0x48, 0x83, 0xec, 0x40, 0x33, 0xc0, 0x48, 0x89, 0x0a, 0x48, 0x8b, 0x09, 0x48, 0x8b};
        constexpr unsigned char unlock[]{
            0x48, 0x89, 0x5c, 0x24, 0x10, 0x48, 0x89, 0x6c, 0x24, 0x18, 0x57, 0x48, 0x83, 0xec, 0x50, 0x41};
        constexpr unsigned char enumerate[]{
            0x48, 0x8b, 0xc4, 0x4c, 0x89, 0x40, 0x18, 0x57, 0x48, 0x83, 0xec, 0x70, 0x48, 0xc7, 0x40, 0xa8};
        write(PinnedObjectsCallRva, InstanceCall);
        write(PinnedObjectsRva, walk);
        write(AddMaterialRva, append);
        write(LockSharedRva, lock);
        write(UnlockRva, unlock);
        write(EnumObjectVariantMaterialsRva, enumerate);
    }
};

struct VariantEnumerationFixture {
    size_t calls{}, copies{}, destroys{}, burst{};
    bool valid{true};
} variantFixture;

void __fastcall enumeratePinFixture(const void*, int32_t index, void* argument) {
    using Fixture = MaterialPinTestImage;
    ++variantFixture.calls;
    auto* holder = static_cast<uintptr_t*>(argument);
    const auto validHolder = reinterpret_cast<uintptr_t>(holder) % 16 == 0 &&
        holder[7] == reinterpret_cast<uintptr_t>(holder) && holder[1] != 0;
    variantFixture.valid &= validHolder;
    if (!validHolder) return;
    auto* callbacks = reinterpret_cast<const VariantCallbackVtable*>(holder[0]);
    alignas(16) VariantHolder copy;
    std::fill_n(copy, 8, UINTPTR_MAX);
    if (callbacks->copy(holder, copy) != copy) { variantFixture.valid = false; return; }
    ++variantFixture.copies;
    variantFixture.valid &= copy[0] == holder[0] && copy[1] == holder[1] &&
        std::all_of(copy + 2, copy + 8, [](uintptr_t value) { return value == 0; });
    copy[7] = reinterpret_cast<uintptr_t>(&copy);
    const auto emit = [&](uint32_t tag) { callbacks->invoke(copy, &tag); };
    if (index >= 0 && index < 2) {
        if (variantFixture.burst) {
            for (size_t i = 0; i < variantFixture.burst; ++i) emit(Fixture::handle(Fixture::BurstBegin + i));
        } else {
            emit(Fixture::handle(index == 0 ? Fixture::VariantZeroMaterial : Fixture::VariantOneMaterial));
            emit(Fixture::handle(Fixture::SharedMaterial));
        }
    }
    callbacks->destroy(copy, 0);
    copy[7] = 0;
    callbacks->destroy(holder, 0);
    holder[7] = 0;
    variantFixture.destroys += 2;
}

void testMaterialPinFilter() {
    using Fixture = MaterialPinTestImage;
    constexpr auto tag = Fixture::handle;
    Fixture fixture;
    const auto expand = [&](std::span<const PinnedDefinition> pins) {
        PinCandidates result{};
        expandPins(fixture.address(), pins, enumeratePinFixture, result);
        return result;
    };
    variantFixture = {};
    const PinnedDefinition direct[]{
        {tag(Fixture::ScriptMaterial), -1}, {tag(Fixture::Scenery), -1},
        {tag(Fixture::Biped), -1}, {tag(Fixture::Bitmap), 4},
        {tag(Fixture::Model), -1}, {tag(Fixture::RenderModel), 0}};
    const auto defaults = expand(direct);
    check(defaults.count == 3 && defaults.notMaterial == 2 && variantFixture.calls == 0 &&
        defaults.tags[0] == direct[0].tag && defaults.tags[1] == tag(Fixture::RenderModel) &&
        defaults.tags[2] == direct[3].tag,
        "Only direct material and bitmap pins pass through; default objects share the verified render-model key");

    const PinnedDefinition variants[]{
        {tag(Fixture::Biped), 0}, {tag(Fixture::Biped), 0}, {tag(Fixture::Biped), 1}};
    const uint32_t uniqueMaterials[]{
        tag(Fixture::VariantZeroMaterial), tag(Fixture::SharedMaterial), tag(Fixture::VariantOneMaterial)};
    const auto expanded = expand(variants);
    check(expanded.count == std::size(uniqueMaterials) && std::equal(std::begin(uniqueMaterials),
        std::end(uniqueMaterials), expanded.tags) && variantFixture.valid && variantFixture.calls == 2 &&
        variantFixture.copies == 2 && variantFixture.destroys == 4,
        "Distinct variants rebuild the consumed in-place holder and deduplicate shared materials");

    const uint32_t alreadyListed[]{tag(Fixture::SharedMaterial)};
    alignas(8) unsigned char frame[0x30]{};
    Fixture::put(frame, 0x18, reinterpret_cast<uintptr_t>(std::begin(alreadyListed)));
    Fixture::put(frame, 0x20, reinterpret_cast<uintptr_t>(std::end(alreadyListed)));
    Fixture::put(frame, 0x28, reinterpret_cast<uintptr_t>(std::end(alreadyListed)));
    FramePins native{};
    check(readFramePins(reinterpret_cast<uintptr_t>(frame), native), "Read the original prediction vector bounds");
    check(native.listed(tag(Fixture::SharedMaterial)) &&
        std::ranges::equal(std::span{expanded.tags}.first(expanded.count), uniqueMaterials),
        "Keep the native membership snapshot and expanded declaration order independent");

    const auto onePin = std::span{variants}.first(1);
    const auto beforeRejections = variantFixture.calls;
    const auto expectUnloaded = [&] {
        const auto result = expand(onePin);
        check(result.count == 0 && result.notLoaded == 1 && variantFixture.calls == beforeRejections,
            "Unpublished definitions and dependencies do not enter the native enumerator");
    };
    fixture.publishFastTable(false);
    expectUnloaded();
    fixture.publishFastTable(true);
    auto* objectRow = fixture.rows[Fixture::Biped].data();
    Fixture::put(objectRow, 0x08, reinterpret_cast<uintptr_t>(objectRow));
    expectUnloaded();
    Fixture::put(objectRow, 0x08, uintptr_t{});
    for (const auto flag : {0x8000u, 0x4000u, 0x0010u, 0x0008u}) {
        Fixture::put(objectRow, 0x50, static_cast<uint16_t>(flag));
        expectUnloaded();
    }
    Fixture::put(objectRow, 0x50, uint16_t{});
    for (const auto dependency : {Fixture::Model, Fixture::RenderModel}) {
        Fixture::put(fixture.rows[dependency].data(), 0x40, uint8_t{});
        expectUnloaded();
        Fixture::put(fixture.rows[dependency].data(), 0x40, uint8_t{1});
    }
    const auto fastRoot = fixture.fastTable[Fixture::Biped];
    fixture.fastTable[Fixture::Biped] = fixture.fastTable[Fixture::Scenery];
    expectUnloaded();
    fixture.fastTable[Fixture::Biped] = fastRoot;
    Fixture::put(fixture.roots[Fixture::Biped].data(), 0x0c, tag(Fixture::Scenery));
    expectUnloaded();
    Fixture::put(fixture.roots[Fixture::Biped].data(), 0x0c, tag(Fixture::Biped));
    Fixture::put(objectRow, 0x40, uint8_t{});
    expectUnloaded();
    Fixture::put(objectRow, 0x3c, int32_t{3});
    check(expand(onePin).count == 2, "Load state 3 also authorizes the published fast path");

    const PinnedDefinition negative[]{{tag(Fixture::Biped), -2}};
    const PinnedDefinition outOfRange[]{{tag(Fixture::Biped), 2}};
    auto before = variantFixture.calls;
    const auto rejectedNegative = expand(negative);
    check(rejectedNegative.count == 0 && rejectedNegative.notMaterial == 1 && variantFixture.calls == before,
        "A negative explicit variant is skipped before enumeration");
    check(expand(outOfRange).count == 0 && variantFixture.calls == before + 1,
        "An out-of-range variant never falls back to the whole object");
    before = variantFixture.calls;
    Fixture::put(fixture.roots[Fixture::Model].data(), 0x2c, UINT32_MAX);
    check(expand(onePin).count == 0 && variantFixture.calls == before, "A missing render model has no whole-object fallback");
    const auto defaultObject = std::span{direct}.subspan(1, 1);
    check(expand(defaultObject).count == 0 && variantFixture.calls == before, "An unresolved default without a render model is skipped");
    Fixture::put(fixture.roots[Fixture::Model].data(), 0x2c, tag(Fixture::RenderModel));
    fixture.setGroup(Fixture::RenderModel, Fixture::Material);
    check(expand(onePin).notMaterial == 1 && expand(defaultObject).count == 0 && variantFixture.calls == before,
        "A loaded dependency must still be of the expected group");
    fixture.setGroup(Fixture::RenderModel, Fixture::RenderModelGroup);

    const auto scriptGroup = reinterpret_cast<uintptr_t>(fixture.groups[Fixture::Material].data());
    Fixture::put(fixture.rows[Fixture::ScriptMaterial].data(), 0x20, scriptGroup + 1);
    const auto invalidGroup = expand(std::span{direct}.first(1));
    check(invalidGroup.count == 0 && invalidGroup.notMaterial == 1, "Reject group pointers outside exact table entries");
    fixture.setGroup(Fixture::ScriptMaterial, Fixture::Material);

    fixture.setGroup(Fixture::VariantZeroMaterial, Fixture::BitmapGroup);
    const auto wrongType = expand(onePin);
    check(wrongType.count == 1 && wrongType.tags[0] == tag(Fixture::SharedMaterial) && wrongType.notMaterial == 1,
        "The variant enumerator contributes only material keys");
    fixture.setGroup(Fixture::VariantZeroMaterial, Fixture::Material);
    fixture.fastTable[Fixture::VariantZeroMaterial] = 0;
    const auto partial = expand(onePin);
    check(partial.count == 1 && partial.tags[0] == tag(Fixture::SharedMaterial) && partial.notLoaded == 1,
        "The callback appends only published material keys");

    variantFixture.burst = 300;
    const auto burst = expand(onePin);
    check(burst.count == 300, "Collect every published material emitted by the native enumerator");
    PinCandidates bounded{};
    for (size_t i = 0; i <= MaxExpandedCandidates; ++i) bounded.add(static_cast<uint32_t>(i));
    check(bounded.count == MaxExpandedCandidates, "The expanded candidate buffer is bounded");
}

void testMaterialPinDeclaration() {
    using Fixture = MaterialPinTestImage;
    Fixture fixture;
    const PinnedDefinition definitions[]{
        {Fixture::handle(Fixture::Scenery), -1}, {Fixture::handle(Fixture::Biped), 0}};
    variantFixture = {};
    variantFixture.burst = 127;
    PinCandidates mixed{};
    expandPins(fixture.address(), definitions, enumeratePinFixture, mixed);
    check(mixed.count == 128 && mixed.tags[0] == Fixture::handle(Fixture::RenderModel) &&
        mixed.tags[1] == Fixture::handle(Fixture::BurstBegin),
        "Expand one render model with a burst of 127 published material keys");

    struct PredictionFrame {
        uintptr_t prefix[3]{}, begin{}, end{}, capacityEnd{};
        uint32_t appended[MaxExpandedCandidates]{};
        size_t count{};
        uint32_t faultTag{};
    } frame;
    static_assert(offsetof(PredictionFrame, begin) == 0x18 && offsetof(PredictionFrame, end) == 0x20 &&
        offsetof(PredictionFrame, capacityEnd) == 0x28);
    entry.add = [](uintptr_t address, const uint32_t* tag) {
        auto& target = *reinterpret_cast<PredictionFrame*>(address);
        if (*tag == target.faultTag) RaiseException(0xe0000001, 0, 0, nullptr);
        if (target.count < MaxExpandedCandidates) target.appended[target.count++] = *tag;
    };
    const auto predict = [&](const PinCandidates& pins) {
        frame.count = 0;
        const auto added = appendPins(reinterpret_cast<uintptr_t>(&frame), pins);
        check(added == frame.count, "Count only successful native appends");
        return std::span{frame.appended}.first(added);
    };

    const auto keys = std::span{mixed.tags}.first(mixed.count);
    check(std::ranges::equal(predict(mixed), keys), "The first prediction declares the complete mixed set");
    check(std::ranges::equal(predict(mixed), keys), "The next prediction repeats the complete mixed set");

    auto changed = mixed;
    changed.tags[changed.count - 1] = UINT32_MAX - 1;
    const auto changedKeys = std::span{changed.tags}.first(changed.count);
    check(std::ranges::equal(predict(changed), changedKeys),
        "A changed key at the same count is declared without losing the other requests");

    const auto overflows = asar::ObserveMaterialPinStreaming().overflows;
    frame.faultTag = changed.tags[35];
    check(std::ranges::equal(predict(changed), changedKeys.first(35)) &&
        asar::ObserveMaterialPinStreaming().overflows == overflows + 1,
        "An append fault stops the current prediction and records successful appends");
    frame.faultTag = 0;
    check(std::ranges::equal(predict(changed), changedKeys),
        "After an append fault the next fresh prediction declares every key");

    uint32_t native[]{UINT32_MAX, changed.tags[7], changed.tags[0]};
    frame.begin = reinterpret_cast<uintptr_t>(std::begin(native));
    frame.capacityEnd = frame.end = reinterpret_cast<uintptr_t>(std::end(native));
    const auto deduplicated = predict(changed);
    check(deduplicated.size() == changedKeys.size() - 2 && deduplicated.front() == changed.tags[1] &&
        std::ranges::none_of(deduplicated, [&](uint32_t tag) {
            return std::ranges::find(native, tag) != std::end(native);
        }) && native[0] == UINT32_MAX && native[2] == changed.tags[0],
        "A full allocation still uses native append and preserves native keys and candidate order");

    for (const auto end : {frame.begin - 4, frame.begin + 1,
                           frame.begin + (MaxNativeFramePinSnapshot + 1) * sizeof(uint32_t)}) {
        frame.capacityEnd = frame.end = end;
        check(predict(changed).empty(), "Reject reversed, partial and oversized native ranges");
    }
    frame.end = reinterpret_cast<uintptr_t>(std::end(native));
    for (const auto capacityEnd : {frame.end - 4, frame.end + 1}) {
        frame.capacityEnd = capacityEnd;
        check(predict(changed).empty(), "Reject an invalid native capacity end");
    }
    frame.begin = fixture.address() + 0x2000; // Reserved, uncommitted image page.
    frame.capacityEnd = frame.end = frame.begin + sizeof(uint32_t);
    check(predict(changed).empty(), "Unreadable native keys suppress this prediction's appends");

    uint32_t fullSnapshot[MaxNativeFramePinSnapshot]{};
    frame.begin = reinterpret_cast<uintptr_t>(std::begin(fullSnapshot));
    frame.capacityEnd = frame.end = reinterpret_cast<uintptr_t>(std::end(fullSnapshot));
    check(std::ranges::equal(predict(changed), changedKeys),
        "A valid native snapshot at the read bound still declares the full missing set");

    check(predict({}).empty(), "An empty set adds no keys");
    frame.begin = frame.end = frame.capacityEnd = 0;
    PinCandidates maximum{};
    for (uint32_t tag = 1; tag <= MaxExpandedCandidates; ++tag) maximum.add(tag);
    const auto maximumKeys = std::span{maximum.tags}.first(maximum.count);
    check(std::ranges::equal(predict(maximum), maximumKeys), "The maximum bounded set is declared on the first prediction");
    check(std::ranges::equal(predict(maximum), maximumKeys), "The maximum bounded set stays fully declared");
    asar::RollbackMaterialPinStreaming();
}

void testMaterialPinSnapshotBound() {
    using Fixture = MaterialPinTestImage;
    using Node = std::array<unsigned char, 0x28>;
    Node head{};
    Fixture::put(head.data(), 0x19, uint8_t{1});
    const auto sentinel = reinterpret_cast<uintptr_t>(head.data());
    std::vector<Node> chain(WalkLimit + 1);
    for (size_t i = 0; i < chain.size(); ++i) {
        const auto next = i + 1 < chain.size() ? reinterpret_cast<uintptr_t>(chain[i + 1].data()) : sentinel;
        auto* node = chain[i].data();
        Fixture::put(node, 0, sentinel);
        Fixture::put(node, 0x10, next);
        Fixture::put(node, 0x1c, PinnedDefinition{Fixture::handle(i), static_cast<int32_t>(i)});
        Fixture::put(node, 0x24, int32_t{1});
    }
    Fixture::put(head.data(), 8, reinterpret_cast<uintptr_t>(chain.front().data()));
    PinnedDefinition pins[MaxPinSnapshot]{};
    bool stopped = false;
    check(snapshotDefinitions(sentinel, pins, stopped) == 0 && stopped, "A walk beyond 4096 nodes drops the whole snapshot");

    Fixture::put(chain[MaxPinSnapshot].data(), 0x10, sentinel);
    stopped = false;
    check(snapshotDefinitions(sentinel, pins, stopped) == MaxPinSnapshot && !stopped &&
        pins[MaxPinSnapshot - 1] == PinnedDefinition{Fixture::handle(MaxPinSnapshot - 1), MaxPinSnapshot - 1},
        "Keep at most 512 source definitions");

    Fixture::put(chain[2].data(), 0x10, sentinel);
    Fixture::put(chain[1].data(), 0x24, int32_t{0});
    stopped = false;
    check(snapshotDefinitions(sentinel, pins, stopped) == 2 && !stopped &&
        pins[0] == PinnedDefinition{Fixture::handle(0), 0} && pins[1] == PinnedDefinition{Fixture::handle(2), 2},
        "Copy only positive-count nodes and preserve their signed variants");

    Fixture fixture;
    fixture.commit(PinLockRva, sizeof(uintptr_t) * 2);
    Fixture::put(fixture.image.get(), PinLockRva, uintptr_t{1});
    Fixture::put(fixture.image.get(), PinMapRva, sentinel);
    base = fixture.address();
    entry.lock = [](uintptr_t slot, void* storage) -> uintptr_t {
        static_cast<Guard*>(storage)->lock = slot;
        return 0;
    };
    entry.unlock = [](uintptr_t, uint32_t, uint32_t) {};
    const auto withoutLock = pinnedDefinitions(pins);
    asar::RollbackMaterialPinStreaming();
    check(withoutLock == 0, "A lock acquisition that does not set held skips the definition tree");
}

void testMaterialPinPatchValidation() {
    using Fixture = MaterialPinTestImage;
    Fixture fixture;
    fixture.writeSignatures();
    auto* const image = fixture.image.get();
    auto* const call = image + PinnedObjectsCallRva;
    asar::NativePatchSet patches;
    check(patches.AllocateNear(image) == ERROR_SUCCESS, "Allocate the synthetic Forge relay");
    check(asar::PrepareMaterialPinStreaming(image, patches) == ERROR_SUCCESS && patches.sites.size() == 1 &&
        patches.sites[0].address == call && !asar::ObserveMaterialPinStreaming().installed &&
        memcmp(call, Fixture::InstanceCall, sizeof(Fixture::InstanceCall)) == 0,
        "Valid signatures stage only the original instance-walk call site");
    check(patches.Seal() == ERROR_SUCCESS && patches.Commit() == ERROR_SUCCESS && call[0] == 0xe8 &&
        memcmp(call, Fixture::InstanceCall, sizeof(Fixture::InstanceCall)) != 0, "Commit the one rel32 call");
    asar::CommitMaterialPinStreaming();
    check(asar::ObserveMaterialPinStreaming().installed && entry.enumVariantMaterials ==
        reinterpret_cast<EnumVariantMaterials>(image + EnumObjectVariantMaterialsRva), "Publish the verified native enumerator");
    check(patches.Rollback() == ERROR_SUCCESS, "Roll back the synthetic call patch");
    asar::RollbackMaterialPinStreaming();
    check(!asar::ObserveMaterialPinStreaming().installed && !entry.enumVariantMaterials &&
        memcmp(call, Fixture::InstanceCall, sizeof(Fixture::InstanceCall)) == 0, "Restore call bytes and clear adapter state");

    const auto rejectsModifiedByte = [&](uint32_t rva) {
        image[rva] ^= 1u;
        asar::NativePatchSet rejected;
        const auto status = asar::PrepareMaterialPinStreaming(image, rejected);
        image[rva] ^= 1u;
        return status == ERROR_REVISION_MISMATCH && rejected.sites.empty();
    };
    check(rejectsModifiedByte(PinnedObjectsCallRva + 1), "Reject a mismatched instance-walk target");
    for (uint32_t offset = 0; offset < sizeof(EnumObjectVariantMaterialsPrologue); ++offset) {
        check(rejectsModifiedByte(EnumObjectVariantMaterialsRva + offset),
            "Reject every altered enumerator signature byte without staging a patch");
    }
    Fixture::put(image, TagGroupsEndRva, fixture.groupsEnd() - 1);
    asar::NativePatchSet invalidGroups;
    check(asar::PrepareMaterialPinStreaming(image, invalidGroups) == ERROR_INVALID_DATA && invalidGroups.sites.empty(),
        "Reject an indivisible tag-group table without staging a patch");
}

struct BankPostTestState {
    unsigned char view{};
    unsigned acquired{}, released{}, began{}, ended{};
    std::array<uint64_t, 16> arguments{};
};
BankPostTestState bankPosts;
void testBankPostAndFramePermit() {
    using namespace asar;
    check(DecideFramePermit({false, false, 3000, 3000}) == FramePermit::Permit &&
        DecideFramePermit({true, false, 2999, 3000}) == FramePermit::Deny &&
        DecideFramePermit({true, false, 3000, 3000}) == FramePermit::WaitExpired &&
        DecideFramePermit({true, true, 3000, 3000}) == FramePermit::Permit,
        "Only verified bank publication releases a pending frame; timeout is diagnostic");

    BankPostDispatch posts;
    bankPosts = {};
    const BankPostDispatch::Operations ops{
        [] { return false; }, [] { ++bankPosts.acquired; }, [] { ++bankPosts.released; },
        []() -> volatile unsigned char* { return &bankPosts.view; },
        [] { ++bankPosts.began; }, [] { ++bankPosts.ended; },
        [](uint64_t argument) -> uint64_t {
            check(bankPosts.view == 1 && bankPosts.acquired == 1 && bankPosts.released == 0,
                "Deferred post executes inside Frame 3 and the staged view");
            bankPosts.arguments[bankPosts.ended] = argument;
            return 0;
        }
    };
    for (uint64_t i = 0; i < bankPosts.arguments.size(); ++i)
        check(posts.enqueue(i + 1), "The bounded post queue admits its documented capacity");
    check(!posts.enqueue(17) && posts.fallback == 1 && posts.flushed == 0 && bankPosts.acquired == 0,
        "Enqueue is deferred and reports overflow");
    posts.flush(ops);
    posts.flush(ops);
    check(posts.queued() == 0 && posts.flushed == 16 && bankPosts.began == 16 && bankPosts.ended == 16 &&
        bankPosts.acquired == 1 && bankPosts.released == 1 && bankPosts.view == 0,
        "Deferred posts are consumed once and restore the staged view");
    for (uint64_t i = 0; i < bankPosts.arguments.size(); ++i)
        check(bankPosts.arguments[i] == i + 1, "Deferred posts preserve FIFO order");
}

void testCampaignScreenReadiness() {
    using asar::campaign::BootstrapScreenReady;
    std::vector<unsigned char> screen(488);
    const auto ptr = reinterpret_cast<uintptr_t>(screen.data());
    asar::campaign::BootstrapPut(screen, 480, ptr);
    check(!BootstrapScreenReady(0) && !BootstrapScreenReady(ptr), "A missing or loading screen cannot remount");
    asar::campaign::BootstrapPut(screen, 272, uint32_t{2});
    check(BootstrapScreenReady(ptr), "A loaded screen with a window can remount");
    asar::campaign::BootstrapPut(screen, 480, uintptr_t{});
    check(!BootstrapScreenReady(ptr), "A loaded screen still needs a window to remount");
}

void testAsyncTextureUploadPatch() {
    static_assert(ASAR_ASYNC_TEXTURE_UPLOAD != 0, "The non-waiting upload is enabled by default");
    using namespace asar::uploads;
    constexpr unsigned char waitingCall[]{0xe8, 0xd9, 0x75, 0xe8, 0x00};
    constexpr unsigned char notWaitingCall[]{0xe8, 0xa9, 0x75, 0xe8, 0x00};
    std::vector<unsigned char> image(WaitingRva + FlagOffset + 1);
    auto* const call = image.data() + CallRva;
    memcpy(call, waitingCall, sizeof(waitingCall));
    memcpy(image.data() + WaitingRva, Prologue, sizeof(Prologue));
    memcpy(image.data() + NotWaitingRva, Prologue, sizeof(Prologue));
    image[WaitingRva + FlagOffset] = 1;

    asar::NativePatchSet patches;
    check(asar::PrepareAsyncTextureUpload(image.data(), patches) == ERROR_SUCCESS && patches.sites.size() == 1 &&
        !asar::AsyncTextureUploadInstalled() && memcmp(call, waitingCall, sizeof(waitingCall)) == 0,
        "Prepare stages one upload call patch without changing the image or installed state");
    check(patches.Commit() == ERROR_SUCCESS && memcmp(call, notWaitingCall, sizeof(notWaitingCall)) == 0,
        "Commit redirects the E8 at 0x6D9592 to 0x1560B40");
    asar::CommitAsyncTextureUpload();
    check(asar::AsyncTextureUploadEvidence() == R"({"installed":1})", "Committed upload is reported as installed");
    check(patches.Rollback() == ERROR_SUCCESS, "Roll back the upload call patch");
    asar::RollbackAsyncTextureUpload();
    check(!asar::AsyncTextureUploadInstalled() && memcmp(call, waitingCall, sizeof(waitingCall)) == 0,
        "Rollback restores the original E8 bytes and clears installed state");

    for (const auto rva : {CallRva + 1, NotWaitingRva, NotWaitingRva + FlagOffset}) {
        const auto original = image[rva];
        const auto mutated = static_cast<unsigned char>(original ^ 1u);
        image[rva] = mutated;
        asar::NativePatchSet rejected;
        check(asar::PrepareAsyncTextureUpload(image.data(), rejected) == ERROR_REVISION_MISMATCH &&
            rejected.sites.empty() && image[rva] == mutated && !asar::AsyncTextureUploadInstalled(),
            "Mismatched rel32, wrapper prologue, or wait flag is rejected without staging a write");
        image[rva] = original;
    }
    std::swap(image[WaitingRva + FlagOffset], image[NotWaitingRva + FlagOffset]);
    asar::NativePatchSet reversed;
    check(asar::PrepareAsyncTextureUpload(image.data(), reversed) == ERROR_REVISION_MISMATCH && reversed.sites.empty(),
        "Reversed wait flags must not authorize the opposite upload path");
}

void testCampaignVoiceDeduplication() {
    std::array<std::atomic<uintptr_t>, 4> previousBySlot{};
    check(asar::ObserveCampaignVoiceUnit(previousBySlot, 0, 123) &&
        asar::ObserveCampaignVoiceUnit(previousBySlot, 1, 456) &&
        !asar::ObserveCampaignVoiceUnit(previousBySlot, 0, 123) &&
        !asar::ObserveCampaignVoiceUnit(previousBySlot, 1, 456) &&
        asar::ObserveCampaignVoiceUnit(previousBySlot, 0, 789) &&
        !asar::ObserveCampaignVoiceUnit(previousBySlot, 1, 456),
        "Alternating stable players share no voice event state, and a replacement unit emits once");
}
}

void TestProbePipeAndCampaign(const std::filesystem::path& products) {
    testProbePipe(products);
    testRequestIdentity();
    testInflate();
    testColdLoadPrePromotedShaderBanks();
    testMaterialPinFilter();
    testMaterialPinDeclaration();
    testMaterialPinSnapshotBound();
    testMaterialPinPatchValidation();
    testBankPostAndFramePermit();
    testAsyncTextureUploadPatch();
    testCampaignScreenReadiness();
    testCampaignVoiceDeduplication();
    for (uint32_t state = 0; state <= 9; ++state) {
        check(asar::CampaignSelectionVisible(state, false) == (state >= 3 && state <= 7) &&
            !asar::CampaignSelectionVisible(state, true) &&
            !asar::CampaignSelectionVisible(state, false, true),
            "Selection UI uses native states 3..7 and suppresses re-open when local player is already spawned (phase=4)");
    }
    check(asar::CampaignSelectionShowHostMatches(asar::kCampaignSelectionVisorHostTagId) &&
        !asar::CampaignSelectionShowHostMatches(asar::kCampaignSelectionStartHostTagId) &&
        !asar::CampaignSelectionShowHostMatches(0u),
        "Character selection show dispatches exclusively to ausar_visor_menus (0x5DA21966)");
    check(asar::ShouldSuppressNativeSelectionHide(1, true, false, true, true, true) &&
        !asar::ShouldSuppressNativeSelectionHide(0, true, false, true, true, true) &&
        !asar::ShouldSuppressNativeSelectionHide(1, false, false, true, true, true) &&
        !asar::ShouldSuppressNativeSelectionHide(1, true, true, true, true, true) &&
        !asar::ShouldSuppressNativeSelectionHide(1, true, false, false, true, true) &&
        !asar::ShouldSuppressNativeSelectionHide(1, true, false, true, false, true) &&
        !asar::ShouldSuppressNativeSelectionHide(1, true, false, true, true, false),
        "1P co-op hide suppression activates only for native hide calls during active co-op selection");
    const asar::SpartanChoiceOptions coopDefault{0x53505341, 2, 0, 255, 255, 2};
    const asar::SpartanChoiceOptions coopWithSoloOverride{0x53505341, 2, 1, 2, 255, 2};
    const asar::SpartanChoiceOptions soloInGame{0x53505341, 2, 0, 255, 255, 1};
    check(asar::ValidSpartanChoice(coopDefault) && !asar::SpartanWantsObservation(coopDefault) &&
        !asar::SpartanUsesInGameSelection(coopDefault), "Co-op UI mount without solo override stays cold");
    check(asar::ValidSpartanChoice(coopWithSoloOverride) && asar::SpartanWantsObservation(coopWithSoloOverride) &&
        !asar::SpartanUsesInGameSelection(coopWithSoloOverride),
        "Co-op UI mount (reserved=2) preserves solo launcher Spartan override observation");
    check(asar::ValidSpartanChoice(soloInGame) && asar::SpartanWantsObservation(soloInGame) &&
        asar::SpartanUsesInGameSelection(soloInGame), "In-game selector (reserved=1) owns solo slot");

    // 6-site 0x131D6D0 policy (Solo auto-advance vs X1-aligned Co-op PGCR) & LAN activity preservation.
    {
        using Site = asar::CampaignScoringPolicySite;
        check(dsprobe::kDsReportFlagCampaignWon == 0x0800u && sizeof(dsprobe::ReportFrame) == 508,
            "DS CampaignWon flag bit is 0x0800 and ReportFrame remains 508 bytes");
        asar::CampaignAutoAdvanceState solo{1, 0, 0, 158432, 5, true, true, true, true, false};
        bool overridden{};
        for (uint8_t i = 0; i < 6; ++i) {
            const bool res = asar::ResolveCampaignScoringPolicy(static_cast<Site>(i), solo, overridden);
            if (i <= 3) check(!res && overridden, "Solo Score Attack flips original 4 sites true -> false");
            else check(res && !overridden, "Solo Score Attack leaves sites 4..5 untouched");
        }
        asar::CampaignAutoAdvanceState soloNormal = solo;
        soloNormal.scoring = false;
        for (uint8_t i = 0; i < 6; ++i) {
            const bool res = asar::ResolveCampaignScoringPolicy(static_cast<Site>(i), soloNormal, overridden);
            check(!res && !overridden, "Solo campaignnormal stays native false across all sites");
        }
        asar::CampaignAutoAdvanceState coopNormal{1, 2, 0, 158432, 5, true, false, false, true, false};
        for (uint8_t i = 0; i < 6; ++i) {
            const bool res = asar::ResolveCampaignScoringPolicy(static_cast<Site>(i), coopNormal, overridden);
            check(!res && !overridden, "Co-op campaignnormal never forces PGCR on any site 0..5");
        }
        asar::CampaignAutoAdvanceState coopNormalEarlyQuit{1, 2, 0, 158432, 0, true, false, false, false, false};
        for (uint8_t i = 0; i < 6; ++i) {
            const bool res = asar::ResolveCampaignScoringPolicy(static_cast<Site>(i), coopNormalEarlyQuit, overridden);
            check(!res && !overridden, "Co-op campaignnormal early quit never forces PGCR on any site 0..5");
        }
        asar::CampaignAutoAdvanceState coopArcade = coopNormal;
        coopArcade.scoring = true;
        for (uint8_t i = 0; i < 6; ++i) {
            const bool res = asar::ResolveCampaignScoringPolicy(static_cast<Site>(i), coopArcade, overridden);
            if (i < 5) check(res && !overridden, "Co-op campaignarcade preserves native true on sites 0..4");
            else check(!res && overridden, "Co-op campaignarcade forces site 5 (0x256A9B2) false");
        }
        asar::CampaignAutoAdvanceState coopArcadeUnregistered = coopArcade;
        coopArcadeUnregistered.registered = false;
        check(asar::ResolveCampaignScoringPolicy(Site::ClientTeardownAdvance, coopArcadeUnregistered, overridden) && !overridden,
            "Co-op teardown guard does not override unregistered maps");
        check(asar::ResolveLanEndGameActivity(3u, true) == 3u &&
            asar::ResolveLanEndGameActivity(3u, false) == 0u &&
            asar::ResolveLanEndGameActivity(0u, true) == 0u,
            "LAN activity clamp preserves Campaign (3) only during Co-op Campaign");

        // A-T1..A-T6: Solo Normal ClientEndGameHandler::Update (0x2561443/0x2561461) pure-native guard.
        // ClientEndGameHandler is a static singleton (RVA 0x641AA80); Enter (0x2560DC0) zeroes +88/+91/+92
        // on every mission entry. No second dispatch state is kept.
        const uintptr_t singletonHandler = 0x7FF76951AA80ull;
        check(asar::ShouldDispatchSoloEndgameAction({singletonHandler, 2u, false, false, false}),
            "A-T1: first Solo Normal endgame tick (0,0,0) dispatches CampaignEndGameAction(2)");
        check(!asar::ShouldDispatchSoloEndgameAction({singletonHandler, 2u, false, true, false}),
            "A-T1: subsequent ticks while actionInFlight==true (0,1,0) suppress duplicate Queue 23 scheduling");
        // A-T2: null handler or non-advance action rejected; native retry (0x2560B00 clears +91=0, leaves +92=0) dispatches once.
        check(!asar::ShouldDispatchSoloEndgameAction({0u, 2u, false, false, false}),
            "A-T2: null handler never dispatches");
        check(!asar::ShouldDispatchSoloEndgameAction({singletonHandler, 1u, false, false, false}),
            "A-T2: non-advance action is not guarded as action=2");
        check(asar::ShouldDispatchSoloEndgameAction({singletonHandler, 2u, false, false, false}),
            "A-T2: native retry after failure clears +91=0 (+92=0,+88=0) and dispatches next attempt once");
        // A-T3: once actionSucceeded==true (normal success, >5 retries, final-mission 0x2560AA0, or unhooked Action(2))
        // unconditionally wait for already-chained 0x2560AC0 without flooding; once endComplete==true, never re-dispatch.
        check(!asar::ShouldDispatchSoloEndgameAction({singletonHandler, 2u, false, false, true}),
            "A-T3: pending 0x2560AC0 completion (+92=1,+91=0,+88=0) unconditionally suppresses Queue 23 flood");
        check(!asar::ShouldDispatchSoloEndgameAction({singletonHandler, 2u, true, false, true}),
            "A-T3: completed handler (endComplete==true) never re-dispatches");

        // A-T1/A-T3/A-T6: 300-frame Solo Normal transition burst (exceeds Queue 23 256-slot cap)
        // schedules 1 task while Loom decompresses, 1 retry on native failure, suppresses during +92=1/+88=1,
        // and dispatches cleanly again on the same singleton address after Enter (0x2560DC0) resets +88/+91/+92.
        uint32_t queue23Pushes = 0;
        bool inFlight = false, succeeded = false, complete = false;
        for (int frame = 0; frame < 300; ++frame) {
            if (asar::ShouldDispatchSoloEndgameAction({singletonHandler, 2u, complete, inFlight, succeeded})) {
                ++queue23Pushes;
                inFlight = true;
            }
            if (frame == 260) { inFlight = false; }                 // simulated 0x2560B00 retryable failure (+96 <= 5)
            if (frame == 280) { inFlight = false; succeeded = true; } // simulated 0x2560B00 / 0x2560AA0 completion (+92=1)
            if (frame == 290) { complete = true; }                    // simulated 0x2560AC0 latch (+88=1)
        }
        check(queue23Pushes == 2u,
            "A-T1/A-T3: 300-frame wait + 1 native retry pushes only 2 tasks instead of overflowing Queue 23 (256)");
        // Same singleton handler address on next mission after Enter (0x2560DC0) resets +88/+91/+92 to 0:
        check(asar::ShouldDispatchSoloEndgameAction({singletonHandler, 2u, false, false, false}),
            "A-T6: static singleton handler reset by Enter (0x2560DC0) dispatches next mission once");
    }

    // CampaignLocalReport X1-aligned Co-op snapshot validation (campaignarcade only, endRequested && endReason == 5).
    {
        asar::campaign_report::Snapshot snap{};
        snap.match = {1, 2};
        snap.mission = {3, 4};
        snap.mapId = 158432;
        snap.missionIndex = 0;
        snap.difficulty = 2;
        snap.simulation = 2;
        snap.endReason = 5;
        snap.endRequested = true;
        snap.won = false;
        snap.scoring = false;
        snap.seconds = 123.5f;
        snap.playerCount = 1;
        snap.players[0].xuid = 2533274790395904ull;
        wcscpy_s(snap.players[0].name.data(), snap.players[0].name.size(), L"Spartan");
        check(!asar::campaign_report::IsCoopCompleted(snap) && !asar::campaign_report::Valid(snap),
            "Co-op campaignnormal (scoring=false) never synthesizes a local PGCR report");
        snap.scoring = true;
        check(asar::campaign_report::IsCoopCompleted(snap) && asar::campaign_report::Valid(snap),
            "Co-op campaignarcade completed snapshot (won=0, endRequested=true, endReason=5) is valid");
        asar::campaign_report::Borrowed borrowed(snap, L"PT123.500S");
        check(borrowed.report.get<uint8_t>(0) == 1 && borrowed.report.get<uint8_t>(120) == 1,
            "Co-op campaignarcade borrowed report sets matchOver and reportSucceeded");
        snap.endReason = 0;
        check(!asar::campaign_report::IsCoopCompleted(snap) && !asar::campaign_report::Valid(snap),
            "Co-op campaignarcade non-completion endReason=0 is rejected");
        snap.endReason = 5;
        snap.endRequested = false;
        check(!asar::campaign_report::IsCoopCompleted(snap) && !asar::campaign_report::Valid(snap),
            "Co-op campaignarcade early quit (endRequested=false) is rejected");
        snap.endRequested = true;
        snap.simulation = 0;
        check(!asar::campaign_report::Valid(snap), "Solo snapshot still strictly requires won=true and scoring=true");
    }

    // CampaignCompletionObserver PGCR visibility suspension (0x6415D98 != 0).
    {
        asar::ManagedCoopReturnTracker tracker{};
        check(!tracker.Update(1000, 60000, true, 1, 2, true, false, false), "Track active managed co-op match");
        check(!tracker.Update(2000, 60000, false, 0, 0, true, false, true),
            "World exit while PGCR is visible does not arm lobby hijacking");
        check(asar::ResolveCampaignCoopDispatch(7, 4, true, true, true) == asar::CampaignUiDispatchDisposition::PassThrough &&
            asar::ResolveCampaignCoopDispatch(8, 4, true, true, true) == asar::CampaignUiDispatchDisposition::PassThrough,
            "Dispatch hook passes through while PGCR is visible");
        check(asar::ResolveCampaignGraphInitialEvent(11, true, 4, true, 11, 12, 13, 14, true) == 11,
            "Menu graph initial event is not rewritten while PGCR is visible");
        bool clearPending{};
        check(!asar::ShouldReplayDeferredCoopReturn(true, false, false, 4, true, clearPending, nullptr, true) && !clearPending,
            "Deferred co-op return replay stays suspended while PGCR is visible");
        check(tracker.Update(3000, 60000, false, 0, 0, true, false, false) && tracker.Active(3000),
            "Once PGCR closes (0x6415D98 == 0), return tracker arms cleanly");
        check(asar::ResolveCampaignCoopDispatch(7, 4, true, true, false) == asar::CampaignUiDispatchDisposition::RemapToSoloCarrier,
            "After PGCR closes, return event remaps to goto_campaign_solo");
        check(asar::ResolveCampaignCoopDispatch(7, 4, false, false, false) == asar::CampaignUiDispatchDisposition::PassThrough,
            "Run 1 regression: Solo mission exit (eventIndex=7, receiver=0, postGameCoopReturnActive=false) passes through without hanging mainmenu mount");
        check(asar::ResolveCampaignCoopDispatch(7, 4, true, false, false) == asar::CampaignUiDispatchDisposition::RemapToSoloCarrier,
            "Main menu foreground Co-op entry and 2P-4P auto-follow (eventIndex=7, soloCarrierReady=true) remap to goto_campaign_solo");
        check(asar::ResolveCampaignCoopDispatch(7, 4, false, true, false) == asar::CampaignUiDispatchDisposition::DeferCoopReturn,
            "Active post-game co-op return defers eventIndex=7 until mainmenu receiver mounts");
        check(!tracker.Update(4000, 60000, false, 0, 0, true, true, false) && !tracker.Active(4000),
            "Landing in theater_lobby clears return tracker");
    }

    // P1-4: Co-op match return latch survives early Action 3 endpoint release across PGCR until theater_lobby.
    {
        asar::CoopMatchReturnLatch latch{};
        asar::ManagedCoopReturnTracker tracker{};
        constexpr uint64_t kWindow = 60000ull;

        const auto step = [&](uint64_t tick, bool inWorld, uint32_t mode, uint32_t sim,
            bool endpointActive, bool inLobby, bool pgcrVisible) {
            const bool latched = latch.Update(tick, kWindow, inWorld, mode, sim, endpointActive, inLobby, pgcrVisible);
            const bool managedOwned = endpointActive || latched;
            (void)tracker.Update(tick, kWindow, inWorld, mode, sim, managedOwned, inLobby, pgcrVisible);
            return latched;
        };

        // 1. Active managed co-op campaign match.
        check(step(1000, true, 1, 2, true, false, false) && latch.Active(1000),
            "Managed co-op match sets return latch");

        // 2. Match ends, Action 3 releases endpoint early (endpointActive=false) while PGCR (0x6415D98==4) is open.
        check(step(2000, false, 0, 0, false, false, true) && latch.Active(2000),
            "Early Action 3 endpoint release while PGCR is visible keeps latch armed");
        // Even staying on PGCR past the 60s window must keep all 3 gates armed (LocalReport, Observer, ClientEndGameExit).
        check(step(125000, false, 0, 0, false, false, true) && latch.Active(125000),
            "Long PGCR viewing does not expire latch prematurely");
        // Three downstream gates check (endpointActive || latch.Active): all remain true while PGCR is visible.
        const bool localReportGate = false || latch.Active(125000);
        const bool observerGate = false || latch.Active(125000);
        const bool endGameExitGate = false || latch.Active(125000);
        check(localReportGate && observerGate && endGameExitGate,
            "All three post-game gates remain active during PGCR after Action 3");

        // 3. Player dismisses PGCR (0x6415D98==0): latch stays active and tracker arms post-game return to theater_lobby.
        check(step(126000, false, 0, 0, false, false, false) && latch.Active(126000) && tracker.Active(126000),
            "Dismissing PGCR keeps latch active and arms lobby return window");
        check(asar::ResolveCampaignCoopDispatch(8, 4, true, tracker.Active(126000), false) ==
            asar::CampaignUiDispatchDisposition::RemapToSoloCarrier,
            "Post-PGCR fallback dispatch still remaps to solo carrier after early Action 3");

        // 4. Player arrives at theater_lobby (postgameUi==0): latch and tracker both clear cleanly.
        check(!step(127000, false, 0, 0, false, true, false) && !latch.Active(127000) && !tracker.Active(127000),
            "Reaching theater_lobby with postgameUi==0 clears return latch and tracker");

        // 5. Leaving co-op without reaching theater_lobby expires after the bounded window once postgameUi==0.
        check(step(200000, true, 1, 2, true, false, false), "Re-enter managed co-op match");
        check(step(201000, false, 0, 0, false, false, false) && latch.Active(201000), "Window armed on exit");
        check(!step(201000 + kWindow, false, 0, 0, false, false, false) && !latch.Active(201000 + kWindow),
            "Latch clears when bounded return window expires with postgameUi==0");
    }

    // V0 op 12 top-level postgameUi & selectionAssets contract alignment (0x6415D98).
    {
        check(asar::IsPostgameUiBlockingReturn(4u), "postgameUi == 4 blocks post-match return barrier");
        check(!asar::IsPostgameUiBlockingReturn(0u), "postgameUi == 0 releases post-match return barrier");
        check(asar::FormatCoopObservationFields(4u, true) == ",\"postgameUi\":4,\"selectionAssets\":true",
            "op 12 emits top-level postgameUi=4 and selectionAssets=true");
        check(asar::FormatCoopObservationFields(0u, false) == ",\"postgameUi\":0,\"selectionAssets\":false",
            "op 12 emits top-level postgameUi=0 and selectionAssets=false");
        asar::CoopMatchReturnLatch latch{};
        check(latch.Update(1000, 60000, true, 1, 2, true, false, asar::IsPostgameUiBlockingReturn(0u)),
            "Enter managed co-op match with postgameUi==0");
        check(latch.Update(2000, 60000, false, 0, 0, false, true, asar::IsPostgameUiBlockingReturn(4u)) &&
            latch.Active(2000),
            "postgameUi == 4 holds return latch blocked even while theater_lobby is sampled");
        check(!latch.Update(3000, 60000, false, 0, 0, false, true, asar::IsPostgameUiBlockingReturn(0u)) &&
            !latch.Active(3000),
            "postgameUi == 0 releases return latch cleanly upon landing in theater_lobby");
    }

    // P1-6: Hardened LAN match ID resolution (image-range validation + SEH fallback).
    testLanMatchResolutionSafety();


    // Co-op character_select keyboard UI gate.
    check(asar::ShouldAllowSelectionKeyboardUi(true, true, false, true) &&
        asar::ShouldAllowSelectionKeyboardUi(true, false, true, true) &&
        !asar::ShouldAllowSelectionKeyboardUi(false, true, true, true) &&
        !asar::ShouldAllowSelectionKeyboardUi(true, false, false, true) &&
        !asar::ShouldAllowSelectionKeyboardUi(true, true, true, false),
        "Selection keyboard UI gate opens only when assets + (showing || uiMount) + manager active");

    // character_select horizontal->vertical arrow remap and Enter/Esc passthrough.
    {
        asar::SelectionUiInputEvent left{2u, 0u, 18u, 0xFFu, 0u, 1234ull};
        check(asar::RemapSelectionHorizontalInput(left) &&
            left.eventType == 1u && left.buttonId == 20u && left.value == 0xFFu && left.timestamp == 1234ull,
            "Left arrow (eventType=2, buttonId=18) remaps to Up (eventType=1, buttonId=20)");

        asar::SelectionUiInputEvent right{4u, 0u, 19u, 0xFFu, 0u, 5678ull};
        check(asar::RemapSelectionHorizontalInput(right) &&
            right.eventType == 3u && right.buttonId == 21u && right.value == 0xFFu && right.timestamp == 5678ull,
            "Right arrow (eventType=4, buttonId=19) remaps to Down (eventType=3, buttonId=21)");

        asar::SelectionUiInputEvent enterDown{13u, 0u, 0u, 0xFFu, 0u, 100ull};
        asar::SelectionUiInputEvent escDown{13u, 0u, 1u, 0xFFu, 0u, 102ull};
        asar::SelectionUiInputEvent upNav{1u, 0u, 20u, 0xFFu, 0u, 103ull};
        check(!asar::RemapSelectionHorizontalInput(enterDown) &&
            enterDown.eventType == 13u && enterDown.buttonId == 0u &&
            !asar::RemapSelectionHorizontalInput(escDown) &&
            !asar::RemapSelectionHorizontalInput(upNav),
            "Enter (A=0), Esc (B=1), and vertical navigation pass through unmodified");
    }

    // character_select.luac 1P mandatory-leader lock patch verification (HKS bytecode semantics).
    {
        auto evalHksSnippet = [](const std::array<unsigned char, 28>& snippet,
            int activePlayers, int atLeastSelected, bool needsMain) -> bool {
            struct Val { bool isBool{}; double num{}; bool b{}; };
            std::array<Val, 8> regs{};
            regs[3] = {true, 0.0, needsMain};
            regs[4] = {false, static_cast<double>(activePlayers), false};
            regs[5] = {false, static_cast<double>(atLeastSelected), false};
            auto rk = [&](uint32_t idx) -> Val {
                if (idx == 0x102u) return {false, 1.0, false};
                if (idx == 0x103u) return {false, 0.0, false};
                return regs[idx & 7u];
            };
            size_t pc = 0;
            while (pc < 7) {
                const uint32_t ins = (static_cast<uint32_t>(snippet[pc * 4]) << 24) |
                    (static_cast<uint32_t>(snippet[pc * 4 + 1]) << 16) |
                    (static_cast<uint32_t>(snippet[pc * 4 + 2]) << 8) |
                    static_cast<uint32_t>(snippet[pc * 4 + 3]);
                ++pc;
                const uint32_t op = (ins >> 25) & 0x7Fu;
                const uint32_t b = (ins >> 17) & 0xFFu;
                const uint32_t c = (ins >> 8) & 0x1FFu;
                const uint32_t a = ins & 0xFFu;
                const int32_t sbx = static_cast<int32_t>((ins >> 8) & 0x1FFFFu) - 0xFFFF;
                switch (op) {
                case 0x2Au: // HKS_OPCODE_SUB
                    regs[a] = {false, rk(b).num - rk(c).num, false};
                    break;
                case 0x04u: { // HKS_OPCODE_EQ
                    const Val lhs = rk(b), rhs = rk(c);
                    const bool eq = (lhs.isBool == rhs.isBool) &&
                        (lhs.isBool ? (lhs.b == rhs.b) : (lhs.num == rhs.num));
                    if (eq != (a != 0u)) ++pc;
                    break;
                }
                case 0x1Cu: // HKS_OPCODE_JMP
                    pc = static_cast<size_t>(static_cast<int32_t>(pc) + sbx);
                    break;
                case 0x07u: // HKS_OPCODE_MOVE
                    regs[a] = regs[b];
                    break;
                case 0x0Du: // HKS_OPCODE_LOADBOOL
                    regs[a] = {true, 0.0, b != 0u};
                    if (c != 0u) ++pc;
                    break;
                default:
                    check(false, "Unexpected HKS opcode in character_select snippet");
                    return false;
                }
            }
            check(regs[6].isBool, "onePlayerNeedsToChoose resolves to boolean");
            return regs[6].b;
        };

        std::vector<unsigned char> chunk{'\x1B', 'L', 'u', 'a', 'Q', '\x0E', 0x00, 0x04};
        chunk.insert(chunk.end(),
            asar::kCharacterSelectOnePlayerCheckOriginal.begin(),
            asar::kCharacterSelectOnePlayerCheckOriginal.end());
        chunk.push_back(0x12);

        const auto* originalBytes = reinterpret_cast<const char*>(chunk.data());
        struct LoaderFailure {};
        unsigned calls = 0;
        bool raised = false;
        bool sawPatchedCopy = false;
        try {
            asar::LoadCharacterSelectionLuaBuffer(true, originalBytes, chunk.size(), [&](const char* bytes) {
                if (++calls == 1) {
                    sawPatchedCopy = bytes != originalBytes &&
                        memcmp(bytes + 8, asar::kCharacterSelectOnePlayerCheckPatched.data(),
                            asar::kCharacterSelectOnePlayerCheckPatched.size()) == 0;
                    throw LoaderFailure{};
                }
                return 0;
            });
        } catch (const LoaderFailure&) { raised = true; }
        check(raised && calls == 1 && sawPatchedCopy, "Native Lua loader failure must propagate without retry");
        calls = 0;
        bool sawOriginal = false;
        FailAllocationOfSizeForTest(chunk.size());
        const auto fallback = asar::LoadCharacterSelectionLuaBuffer(true, originalBytes, chunk.size(), [&](const char* bytes) {
            ++calls;
            sawOriginal = bytes == originalBytes;
            return 42;
        });
        FailAllocationOfSizeForTest(0);
        check(fallback == 42 && calls == 1 && sawOriginal, "Lua copy allocation failure loads the original bytes once");

        std::vector<unsigned char> noMagic = chunk;
        noMagic[1] = 'X';
        check(!asar::PatchCharacterSelectSinglePlayerFreeChoice(noMagic.data(), noMagic.size()),
            "Bytecode patch rejects non-HKS header");

        std::vector<unsigned char> duplicate = chunk;
        duplicate.insert(duplicate.end(),
            asar::kCharacterSelectOnePlayerCheckOriginal.begin(),
            asar::kCharacterSelectOnePlayerCheckOriginal.end());
        check(!asar::PatchCharacterSelectSinglePlayerFreeChoice(duplicate.data(), duplicate.size()),
            "Bytecode patch rejects ambiguous duplicate match");

        check(asar::PatchCharacterSelectSinglePlayerFreeChoice(chunk.data(), chunk.size()),
            "Bytecode patch succeeds on unique character_select.luac signature");
        check(!asar::PatchCharacterSelectSinglePlayerFreeChoice(chunk.data(), chunk.size()),
            "Bytecode patch is idempotent and refuses second application");

        std::array<unsigned char, 28> patched{};
        memcpy(patched.data(), chunk.data() + 8, patched.size());
        for (int n = 0; n <= 4; ++n) {
            for (int s = 0; s <= n; ++s) {
                for (bool needsMain : {false, true}) {
                    const bool origVal = evalHksSnippet(asar::kCharacterSelectOnePlayerCheckOriginal, n, s, needsMain);
                    const bool patchedVal = evalHksSnippet(patched, n, s, needsMain);
                    check(origVal == ((n - 1 == s) && needsMain),
                        "Original HKS snippet matches retail (n - 1 == s) && needsMain");
                    const bool expectedPatched = (n > 1) && (n - 1 == s) && needsMain;
                    check(patchedVal == expectedPatched,
                        "Patched HKS snippet clears 1P mandatory lock while preserving 2P-4P leader lock");
                }
            }
        }
    }
}

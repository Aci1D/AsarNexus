#pragma once

#include <windows.h>
#include <cstddef>
#include <cstdint>

// Cross-process layouts use the Windows x64 ABI. Keep the assertions with
// the owning types so every producer and consumer compiles the same contract.
static_assert(sizeof(void*) == 8 && sizeof(wchar_t) == 2);

inline constexpr uint32_t kProbeFrameMagic = 0x50525341u;
inline constexpr uint32_t kProbeFrameVersion = 1;

struct ProbeFrame {
    uint32_t magic, version, operation, error;
    uint64_t offset, length;
    uint32_t requested, returned;
    wchar_t relative[1024];
    unsigned char bytes[65536];
};
static_assert(sizeof(ProbeFrame) == 67624);
static_assert(offsetof(ProbeFrame, magic) == 0 &&
    offsetof(ProbeFrame, version) == 4 &&
    offsetof(ProbeFrame, operation) == 8);
static_assert(offsetof(ProbeFrame, error) == 12 &&
    offsetof(ProbeFrame, offset) == 16 &&
    offsetof(ProbeFrame, length) == 24);
static_assert(offsetof(ProbeFrame, requested) == 32 &&
    offsetof(ProbeFrame, returned) == 36 &&
    offsetof(ProbeFrame, relative) == 40);
static_assert(offsetof(ProbeFrame, bytes) == 2088);


inline constexpr uint32_t kProbePipeEnvelopeMagic = 0x4E505242u;
inline constexpr uint32_t kProbePipeEnvelopeVersion = 1u;
inline constexpr uint32_t kProbePipeInitVersion = 1u;
inline constexpr size_t kProbePipeNameMaxChars = 256u;
inline constexpr wchar_t kProbePipeNamePrefix[] = L"\\\\.\\pipe\\asarnexus-probe-";

struct ProbePipeEnvelope {
    uint32_t magic;       // 0x4E505242
    uint32_t version;     // 1
    uint64_t requestId;   // Monotonic request ID, echoed unchanged in reply
};
static_assert(sizeof(ProbePipeEnvelope) == 16);
static_assert(offsetof(ProbePipeEnvelope, magic) == 0 &&
    offsetof(ProbePipeEnvelope, version) == 4 &&
    offsetof(ProbePipeEnvelope, requestId) == 8);

struct ProbePipeMessage {
    ProbePipeEnvelope header;
    ProbeFrame frame;     // Original 67,624-byte ProbeFrame unchanged
};
static_assert(sizeof(ProbePipeMessage) == 67640);
static_assert(offsetof(ProbePipeMessage, header) == 0 &&
    offsetof(ProbePipeMessage, frame) == 16);

struct ProbePipeInit {
    uint32_t size;                             // sizeof(ProbePipeInit) == 520
    uint32_t version;                          // 1
    wchar_t pipeName[kProbePipeNameMaxChars];  // Starts with L"\\\\.\\pipe\\asarnexus-probe-", NUL-terminated
};
static_assert(sizeof(ProbePipeInit) == 520);
static_assert(offsetof(ProbePipeInit, size) == 0 &&
    offsetof(ProbePipeInit, version) == 4 &&
    offsetof(ProbePipeInit, pipeName) == 8);


namespace asar {
inline constexpr uint32_t DisplayProtocolVersion = 3; // Startup preferences + UWP view resize;

struct DisplayOptions {
    uint32_t magic{0x53445341},version{DisplayProtocolVersion},flags{},frameRate{60};
    float fieldOfView{78}; uint32_t screenMode{1},fullScreenKind{1},resolutionHeight{};
};
static_assert(sizeof(DisplayOptions) == 32);
static_assert(offsetof(DisplayOptions, magic) == 0 &&
    offsetof(DisplayOptions, version) == 4 &&
    offsetof(DisplayOptions, flags) == 8);
static_assert(offsetof(DisplayOptions, frameRate) == 12 &&
    offsetof(DisplayOptions, fieldOfView) == 16 &&
    offsetof(DisplayOptions, screenMode) == 20);
static_assert(offsetof(DisplayOptions, fullScreenKind) == 24 &&
    offsetof(DisplayOptions, resolutionHeight) == 28);

inline constexpr uint64_t DisplayProtocolContract = (uint64_t{DisplayProtocolVersion} << 32) | sizeof(DisplayOptions);
} // namespace asar

namespace asar {
struct SpartanChoiceOptions {
    uint32_t magic{0x53505341}, version{1}, enabled{}, osiris{255}, blueTeam{255}, reserved{};
};
static_assert(sizeof(SpartanChoiceOptions) == 24);
static_assert(offsetof(SpartanChoiceOptions, magic) == 0 &&
    offsetof(SpartanChoiceOptions, version) == 4 &&
    offsetof(SpartanChoiceOptions, enabled) == 8);
static_assert(offsetof(SpartanChoiceOptions, osiris) == 12 &&
    offsetof(SpartanChoiceOptions, blueTeam) == 16 &&
    offsetof(SpartanChoiceOptions, reserved) == 20);

} // namespace asar

namespace asar {
struct InputBindingOptions {
    uint32_t magic{0x49425341}, version{2}, squadKey{'x'}, helpKey{'v'}, reserved{};
};
static_assert(sizeof(InputBindingOptions) == 20);
static_assert(offsetof(InputBindingOptions, magic) == 0 &&
    offsetof(InputBindingOptions, version) == 4 &&
    offsetof(InputBindingOptions, squadKey) == 8);
static_assert(offsetof(InputBindingOptions, helpKey) == 12 &&
    offsetof(InputBindingOptions, reserved) == 16);

inline constexpr uint32_t kPerfOverlayMagic = 0x504F5341u;
inline constexpr uint32_t kPerfOverlayVersion = 1u;

struct PerfOverlayOptions {
    uint32_t magic{kPerfOverlayMagic};
    uint32_t version{kPerfOverlayVersion};
    uint8_t mode{0};
    uint8_t reserved0{0};
    uint16_t toggleKey{0x73};
    uint32_t reserved1{0};
};
static_assert(sizeof(PerfOverlayOptions) == 16);
static_assert(offsetof(PerfOverlayOptions, magic) == 0 &&
    offsetof(PerfOverlayOptions, version) == 4 &&
    offsetof(PerfOverlayOptions, mode) == 8 &&
    offsetof(PerfOverlayOptions, reserved0) == 9 &&
    offsetof(PerfOverlayOptions, toggleKey) == 10 &&
    offsetof(PerfOverlayOptions, reserved1) == 12);

} // namespace asar

inline constexpr uint32_t CoopBridgeEndpointSource=1;

struct CoopBridgeCommand {
    uint32_t size,version,action,port;
    uint64_t instanceGeneration,generation;
    int32_t activationNonce;
    char address[16];
    uint32_t reserved;
    uint64_t expectedXuid,identityRevision;
};
static_assert(sizeof(CoopBridgeCommand) == 72);
static_assert(offsetof(CoopBridgeCommand, size) == 0 &&
    offsetof(CoopBridgeCommand, version) == 4 &&
    offsetof(CoopBridgeCommand, action) == 8);
static_assert(offsetof(CoopBridgeCommand, port) == 12 &&
    offsetof(CoopBridgeCommand, instanceGeneration) == 16 &&
    offsetof(CoopBridgeCommand, generation) == 24);
static_assert(offsetof(CoopBridgeCommand, activationNonce) == 32 &&
    offsetof(CoopBridgeCommand, address) == 36 &&
    offsetof(CoopBridgeCommand, reserved) == 52);
static_assert(offsetof(CoopBridgeCommand, expectedXuid) == 56 &&
    offsetof(CoopBridgeCommand, identityRevision) == 64);

struct CoopBridgeEvent {
    uint64_t sequence,instanceGeneration,generation;
    int32_t activationNonce;
    uint32_t action,error,threadId,enabled;
    char address[256];
};
static_assert(sizeof(CoopBridgeEvent) == 304);
static_assert(offsetof(CoopBridgeEvent, sequence) == 0 &&
    offsetof(CoopBridgeEvent, instanceGeneration) == 8 &&
    offsetof(CoopBridgeEvent, generation) == 16);
static_assert(offsetof(CoopBridgeEvent, activationNonce) == 24 &&
    offsetof(CoopBridgeEvent, action) == 28 &&
    offsetof(CoopBridgeEvent, error) == 32);
static_assert(offsetof(CoopBridgeEvent, threadId) == 36 &&
    offsetof(CoopBridgeEvent, enabled) == 40 &&
    offsetof(CoopBridgeEvent, address) == 44);

struct CoopBridgeObservation {
    uint32_t size,version,pid,threadId;
    uint64_t creationFileTime,sequence,tick,xuid;
    uint32_t signedIn,storageReady,identityError,eventCount;
    uint64_t commandGeneration;
    uint64_t identityRevision;
    CoopBridgeEvent events[16];
};
static_assert(sizeof(CoopBridgeObservation) == 4944);
static_assert(offsetof(CoopBridgeObservation, size) == 0 &&
    offsetof(CoopBridgeObservation, version) == 4 &&
    offsetof(CoopBridgeObservation, pid) == 8);
static_assert(offsetof(CoopBridgeObservation, threadId) == 12 &&
    offsetof(CoopBridgeObservation, creationFileTime) == 16 &&
    offsetof(CoopBridgeObservation, sequence) == 24);
static_assert(offsetof(CoopBridgeObservation, tick) == 32 &&
    offsetof(CoopBridgeObservation, xuid) == 40 &&
    offsetof(CoopBridgeObservation, signedIn) == 48);
static_assert(offsetof(CoopBridgeObservation, storageReady) == 52 &&
    offsetof(CoopBridgeObservation, identityError) == 56 &&
    offsetof(CoopBridgeObservation, eventCount) == 60);
static_assert(offsetof(CoopBridgeObservation, commandGeneration) == 64 &&
    offsetof(CoopBridgeObservation, identityRevision) == 72 &&
    offsetof(CoopBridgeObservation, events) == 80);

struct CoopBridgeEndpointOwner {
    uint64_t instanceGeneration,generation;
    int32_t activationNonce;
    uint32_t source;
};
static_assert(sizeof(CoopBridgeEndpointOwner) == 24);
static_assert(offsetof(CoopBridgeEndpointOwner, instanceGeneration) == 0 &&
    offsetof(CoopBridgeEndpointOwner, generation) == 8 &&
    offsetof(CoopBridgeEndpointOwner, activationNonce) == 16);
static_assert(offsetof(CoopBridgeEndpointOwner, source) == 20);


inline constexpr uint32_t CoopLobbyEndpointObserveAction = 26;
inline constexpr uint32_t CoopLobbyEndpointMaxEvents = 16;

struct CoopLobbyEndpointCommand {
    uint32_t size, version, action, reserved;
    uint64_t afterSequence;
};
static_assert(sizeof(CoopLobbyEndpointCommand) == 24);
static_assert(offsetof(CoopLobbyEndpointCommand, size) == 0 &&
    offsetof(CoopLobbyEndpointCommand, version) == 4 &&
    offsetof(CoopLobbyEndpointCommand, action) == 8);
static_assert(offsetof(CoopLobbyEndpointCommand, reserved) == 12 &&
    offsetof(CoopLobbyEndpointCommand, afterSequence) == 16);

struct CoopLobbyCoreSample {
    uint64_t tick;
    uint64_t xuid, identityRevision;
    uint64_t lobby;                 // CoreLobby object, 0 unless providerKind==Core
    int32_t managerLifecycle;       // manager+0x04
    uint32_t providerKind;
    uint8_t connecting;             // lobby+0x20
    uint8_t connectedMirror;        // lobby+0x21
    uint8_t requested;              // lobby+0x26D (621)
    uint8_t connected;              // lobby+0x26E (622)
    uint8_t mode;                   // lobby+0x26F (623)
    uint8_t joinPending;            // lobby+0x2E0 (736)
    uint8_t recovery;               // lobby+0x1E8 (488)
    uint8_t partyCreationGate;      // global read by 0x227B964
    uint8_t manager336;             // manager+0x150
    uint8_t reserved[3];
    uint32_t generation;            // lobby+0x24 (36)
    uint32_t nonce;                 // lobby+0x1E4 (484)
    uint32_t attempts;              // lobby+0x300 (768)
    uint32_t readError;             // nonzero: a guarded read faulted
    uint8_t lobbyGuid[16];          // lobby+0x1D4 (468..483)
    uint32_t reserved2;
    uint64_t gate1208;              // lobby+0x4B8 (1208), raw qword
};
static_assert(sizeof(CoopLobbyCoreSample) == 96);
static_assert(offsetof(CoopLobbyCoreSample, tick) == 0 &&
    offsetof(CoopLobbyCoreSample, xuid) == 8 &&
    offsetof(CoopLobbyCoreSample, identityRevision) == 16);
static_assert(offsetof(CoopLobbyCoreSample, lobby) == 24 &&
    offsetof(CoopLobbyCoreSample, managerLifecycle) == 32 &&
    offsetof(CoopLobbyCoreSample, providerKind) == 36);
static_assert(offsetof(CoopLobbyCoreSample, connecting) == 40 &&
    offsetof(CoopLobbyCoreSample, connectedMirror) == 41 &&
    offsetof(CoopLobbyCoreSample, requested) == 42);
static_assert(offsetof(CoopLobbyCoreSample, connected) == 43 &&
    offsetof(CoopLobbyCoreSample, mode) == 44 &&
    offsetof(CoopLobbyCoreSample, joinPending) == 45);
static_assert(offsetof(CoopLobbyCoreSample, recovery) == 46 &&
    offsetof(CoopLobbyCoreSample, partyCreationGate) == 47 &&
    offsetof(CoopLobbyCoreSample, manager336) == 48);
static_assert(offsetof(CoopLobbyCoreSample, reserved) == 49 &&
    offsetof(CoopLobbyCoreSample, generation) == 52 &&
    offsetof(CoopLobbyCoreSample, nonce) == 56);
static_assert(offsetof(CoopLobbyCoreSample, attempts) == 60 &&
    offsetof(CoopLobbyCoreSample, readError) == 64 &&
    offsetof(CoopLobbyCoreSample, lobbyGuid) == 68);
static_assert(offsetof(CoopLobbyCoreSample, reserved2) == 84 &&
    offsetof(CoopLobbyCoreSample, gate1208) == 88);

struct CoopLobbyEndpointEvent {
    uint64_t sequence;
    CoopLobbyCoreSample sample;
};
static_assert(sizeof(CoopLobbyEndpointEvent) == 104);
static_assert(offsetof(CoopLobbyEndpointEvent, sequence) == 0 &&
    offsetof(CoopLobbyEndpointEvent, sample) == 8);

struct CoopLobbyEndpointObservation {
    uint32_t size, version, error, threadId;
    uint64_t sequence, samples;
    CoopLobbyCoreSample current;
    uint32_t eventCount, truncated;
    CoopLobbyEndpointEvent events[CoopLobbyEndpointMaxEvents];
};
static_assert(sizeof(CoopLobbyEndpointObservation) == 1800);
static_assert(offsetof(CoopLobbyEndpointObservation, size) == 0 &&
    offsetof(CoopLobbyEndpointObservation, version) == 4 &&
    offsetof(CoopLobbyEndpointObservation, error) == 8);
static_assert(offsetof(CoopLobbyEndpointObservation, threadId) == 12 &&
    offsetof(CoopLobbyEndpointObservation, sequence) == 16 &&
    offsetof(CoopLobbyEndpointObservation, samples) == 24);
static_assert(offsetof(CoopLobbyEndpointObservation, current) == 32 &&
    offsetof(CoopLobbyEndpointObservation, eventCount) == 128 &&
    offsetof(CoopLobbyEndpointObservation, truncated) == 132);
static_assert(offsetof(CoopLobbyEndpointObservation, events) == 136);


inline constexpr uint32_t CoopLobbyGrantAction = 27;
inline constexpr uint32_t CoopLobbyGrantVersion = 2;
inline constexpr uint32_t CoopLobbyGrantHeaderSize = 72;
inline constexpr uint32_t CoopLobbyGrantCommandSize = 96;
inline constexpr uint32_t CoopLobbyGrantMaxSnapshotBytes = 48 * 1024;
inline constexpr uint32_t CoopLobbyGrantMaxLifetimeMilliseconds = 120 * 1000;
inline constexpr uint32_t CoopLobbyGrantUploadFlag = 0;
inline constexpr uint32_t CoopLobbyGrantRevokeFlag = 1;
inline constexpr uint32_t CoopLobbyGrantQueryFlag = 2;
inline constexpr uint32_t CoopLobbyGrantLocalStandbyFlag = 0x100u;

struct CoopLobbyGrantCommand {
    uint32_t size, version, action, reserved;
    uint64_t after;
    uint32_t bodySize, flags;
    uint64_t xuid, identityRevision, leaseId;
    int32_t nonce;
    uint32_t revision;
    GUID lobbyGuid;
    uint32_t snapshotBytes, reserved2;
    int64_t expiresUnixMilliseconds;
};
static_assert(sizeof(CoopLobbyGrantCommand) == 96);
static_assert(offsetof(CoopLobbyGrantCommand, size) == 0 &&
    offsetof(CoopLobbyGrantCommand, version) == 4 &&
    offsetof(CoopLobbyGrantCommand, action) == 8);
static_assert(offsetof(CoopLobbyGrantCommand, reserved) == 12 &&
    offsetof(CoopLobbyGrantCommand, after) == 16 &&
    offsetof(CoopLobbyGrantCommand, bodySize) == 24);
static_assert(offsetof(CoopLobbyGrantCommand, flags) == 28 &&
    offsetof(CoopLobbyGrantCommand, xuid) == 32 &&
    offsetof(CoopLobbyGrantCommand, identityRevision) == 40);
static_assert(offsetof(CoopLobbyGrantCommand, leaseId) == 48 &&
    offsetof(CoopLobbyGrantCommand, nonce) == 56 &&
    offsetof(CoopLobbyGrantCommand, revision) == 60);
static_assert(offsetof(CoopLobbyGrantCommand, lobbyGuid) == 64 &&
    offsetof(CoopLobbyGrantCommand, snapshotBytes) == 80 &&
    offsetof(CoopLobbyGrantCommand, reserved2) == 84);
static_assert(offsetof(CoopLobbyGrantCommand, expiresUnixMilliseconds) == 88);

struct CoopLobbyGrantUploadReply {
    uint32_t size, version, error, threadId;
    uint64_t xuid, identityRevision, leaseId;
    int32_t nonce;
    uint32_t revision;
};
static_assert(sizeof(CoopLobbyGrantUploadReply) == 48);
static_assert(offsetof(CoopLobbyGrantUploadReply, size) == 0 &&
    offsetof(CoopLobbyGrantUploadReply, version) == 4 &&
    offsetof(CoopLobbyGrantUploadReply, error) == 8);
static_assert(offsetof(CoopLobbyGrantUploadReply, threadId) == 12 &&
    offsetof(CoopLobbyGrantUploadReply, xuid) == 16 &&
    offsetof(CoopLobbyGrantUploadReply, identityRevision) == 24);
static_assert(offsetof(CoopLobbyGrantUploadReply, leaseId) == 32 &&
    offsetof(CoopLobbyGrantUploadReply, nonce) == 40 &&
    offsetof(CoopLobbyGrantUploadReply, revision) == 44);

struct CoopLobbyGrantRevokeReply {
    uint32_t size, version, error, threadId;
    uint64_t xuid, identityRevision, leaseId;
    uint32_t action, flags;
    uint64_t reserved;
};
static_assert(sizeof(CoopLobbyGrantRevokeReply) == 56);
static_assert(offsetof(CoopLobbyGrantRevokeReply, size) == 0 &&
    offsetof(CoopLobbyGrantRevokeReply, version) == 4 &&
    offsetof(CoopLobbyGrantRevokeReply, error) == 8);
static_assert(offsetof(CoopLobbyGrantRevokeReply, threadId) == 12 &&
    offsetof(CoopLobbyGrantRevokeReply, xuid) == 16 &&
    offsetof(CoopLobbyGrantRevokeReply, identityRevision) == 24);
static_assert(offsetof(CoopLobbyGrantRevokeReply, leaseId) == 32 &&
    offsetof(CoopLobbyGrantRevokeReply, action) == 40 &&
    offsetof(CoopLobbyGrantRevokeReply, flags) == 44);
static_assert(offsetof(CoopLobbyGrantRevokeReply, reserved) == 48);

struct CoopLobbyGrantQueryReply {
    uint32_t size, version, error, threadId;
    uint64_t highestLeaseId, activeLeaseId, activeXuid, activeIdentityRevision;
    int32_t activeNonce;
    uint32_t activeRevision;
    GUID activeLobbyGuid;
};
static_assert(sizeof(CoopLobbyGrantQueryReply) == 72);
static_assert(offsetof(CoopLobbyGrantQueryReply, size) == 0 &&
    offsetof(CoopLobbyGrantQueryReply, version) == 4 &&
    offsetof(CoopLobbyGrantQueryReply, error) == 8);
static_assert(offsetof(CoopLobbyGrantQueryReply, threadId) == 12 &&
    offsetof(CoopLobbyGrantQueryReply, highestLeaseId) == 16 &&
    offsetof(CoopLobbyGrantQueryReply, activeLeaseId) == 24);
static_assert(offsetof(CoopLobbyGrantQueryReply, activeXuid) == 32 &&
    offsetof(CoopLobbyGrantQueryReply, activeIdentityRevision) == 40 &&
    offsetof(CoopLobbyGrantQueryReply, activeNonce) == 48);
static_assert(offsetof(CoopLobbyGrantQueryReply, activeRevision) == 52 &&
    offsetof(CoopLobbyGrantQueryReply, activeLobbyGuid) == 56);


namespace asar::lobby_requests {
struct Command { uint32_t size, version, action, reserved; uint64_t after; };
static_assert(sizeof(Command) == 24);
static_assert(offsetof(Command, size) == 0 &&
    offsetof(Command, version) == 4 &&
    offsetof(Command, action) == 8);
static_assert(offsetof(Command, reserved) == 12 &&
    offsetof(Command, after) == 16);

struct Header { uint32_t size, version, error, threadId; uint64_t next; uint32_t count, truncated; };
static_assert(sizeof(Header) == 32);
static_assert(offsetof(Header, size) == 0 &&
    offsetof(Header, version) == 4 &&
    offsetof(Header, error) == 8);
static_assert(offsetof(Header, threadId) == 12 &&
    offsetof(Header, next) == 16 &&
    offsetof(Header, count) == 24);
static_assert(offsetof(Header, truncated) == 28);

struct WireEntry {
    uint64_t sequence;
    uint32_t kind, threadId, method, pathBytes, typeBytes, bodyBytes, offset, reserved;
    uint64_t reserved2;
};
static_assert(sizeof(WireEntry) == 48);
static_assert(offsetof(WireEntry, sequence) == 0 &&
    offsetof(WireEntry, kind) == 8 &&
    offsetof(WireEntry, threadId) == 12);
static_assert(offsetof(WireEntry, method) == 16 &&
    offsetof(WireEntry, pathBytes) == 20 &&
    offsetof(WireEntry, typeBytes) == 24);
static_assert(offsetof(WireEntry, bodyBytes) == 28 &&
    offsetof(WireEntry, offset) == 32 &&
    offsetof(WireEntry, reserved) == 36);
static_assert(offsetof(WireEntry, reserved2) == 40);

} // namespace asar::lobby_requests

inline constexpr uint32_t CoopLobbyHookControlAction = 29;
inline constexpr uint32_t CoopLobbyHookMailboxAction = 30;
inline constexpr uint32_t CoopLobbyHookVersion = 3;
inline constexpr uint32_t CoopLobbyHookMaxEvents = 8;

struct CoopLobbyHookCommand {
    uint32_t size, version, action, reserved;
    // control: 1 install lobby-only takeover, 2 uninstall; read: cursor
    uint64_t afterSequence;
};
static_assert(sizeof(CoopLobbyHookCommand) == 24);
static_assert(offsetof(CoopLobbyHookCommand, size) == 0 &&
    offsetof(CoopLobbyHookCommand, version) == 4 &&
    offsetof(CoopLobbyHookCommand, action) == 8);
static_assert(offsetof(CoopLobbyHookCommand, reserved) == 12 &&
    offsetof(CoopLobbyHookCommand, afterSequence) == 16);

struct CoopLobbyHookEntry {
    uint64_t sequence, tick;
    uint32_t kind, threadId, method, user;
    uint64_t uri, queue, queueVtable;
    uint64_t holderA, holderAVtable, holderATarget;
    uint64_t holderB, holderBVtable, holderBTarget;
    uint64_t result, outputObject, outputVtable;
    uint32_t readError, pathTruncated, hostTruncated, completed;
    char path[256], host[128];
    uint64_t outputExecuteTarget, outputBodyTarget, outputContentTypeTarget, outputTypeNameTarget;
};
static_assert(sizeof(CoopLobbyHookEntry) == 560);
static_assert(offsetof(CoopLobbyHookEntry, sequence) == 0 &&
    offsetof(CoopLobbyHookEntry, tick) == 8 &&
    offsetof(CoopLobbyHookEntry, kind) == 16);
static_assert(offsetof(CoopLobbyHookEntry, threadId) == 20 &&
    offsetof(CoopLobbyHookEntry, method) == 24 &&
    offsetof(CoopLobbyHookEntry, user) == 28);
static_assert(offsetof(CoopLobbyHookEntry, uri) == 32 &&
    offsetof(CoopLobbyHookEntry, queue) == 40 &&
    offsetof(CoopLobbyHookEntry, queueVtable) == 48);
static_assert(offsetof(CoopLobbyHookEntry, holderA) == 56 &&
    offsetof(CoopLobbyHookEntry, holderAVtable) == 64 &&
    offsetof(CoopLobbyHookEntry, holderATarget) == 72);
static_assert(offsetof(CoopLobbyHookEntry, holderB) == 80 &&
    offsetof(CoopLobbyHookEntry, holderBVtable) == 88 &&
    offsetof(CoopLobbyHookEntry, holderBTarget) == 96);
static_assert(offsetof(CoopLobbyHookEntry, result) == 104 &&
    offsetof(CoopLobbyHookEntry, outputObject) == 112 &&
    offsetof(CoopLobbyHookEntry, outputVtable) == 120);
static_assert(offsetof(CoopLobbyHookEntry, readError) == 128 &&
    offsetof(CoopLobbyHookEntry, pathTruncated) == 132 &&
    offsetof(CoopLobbyHookEntry, hostTruncated) == 136);
static_assert(offsetof(CoopLobbyHookEntry, completed) == 140 &&
    offsetof(CoopLobbyHookEntry, path) == 144 &&
    offsetof(CoopLobbyHookEntry, host) == 400);
static_assert(offsetof(CoopLobbyHookEntry, outputExecuteTarget) == 528 &&
    offsetof(CoopLobbyHookEntry, outputBodyTarget) == 536 &&
    offsetof(CoopLobbyHookEntry, outputContentTypeTarget) == 544);
static_assert(offsetof(CoopLobbyHookEntry, outputTypeNameTarget) == 552);

struct CoopLobbyHookObservation {
    uint32_t size, version, error, threadId;
    uint64_t sequence;
    uint32_t installedMask, pending, eventCount, truncated;
    uint64_t moduleBase, sendHits, listenHits, stopHits;
    uint32_t failureSlot, reserved;
    uint64_t expectedTarget, actualTarget;
    CoopLobbyHookEntry events[CoopLobbyHookMaxEvents];
};
static_assert(sizeof(CoopLobbyHookObservation) == 4576);
static_assert(offsetof(CoopLobbyHookObservation, size) == 0 &&
    offsetof(CoopLobbyHookObservation, version) == 4 &&
    offsetof(CoopLobbyHookObservation, error) == 8);
static_assert(offsetof(CoopLobbyHookObservation, threadId) == 12 &&
    offsetof(CoopLobbyHookObservation, sequence) == 16 &&
    offsetof(CoopLobbyHookObservation, installedMask) == 24);
static_assert(offsetof(CoopLobbyHookObservation, pending) == 28 &&
    offsetof(CoopLobbyHookObservation, eventCount) == 32 &&
    offsetof(CoopLobbyHookObservation, truncated) == 36);
static_assert(offsetof(CoopLobbyHookObservation, moduleBase) == 40 &&
    offsetof(CoopLobbyHookObservation, sendHits) == 48 &&
    offsetof(CoopLobbyHookObservation, listenHits) == 56);
static_assert(offsetof(CoopLobbyHookObservation, stopHits) == 64 &&
    offsetof(CoopLobbyHookObservation, failureSlot) == 72 &&
    offsetof(CoopLobbyHookObservation, reserved) == 76);
static_assert(offsetof(CoopLobbyHookObservation, expectedTarget) == 80 &&
    offsetof(CoopLobbyHookObservation, actualTarget) == 88 &&
    offsetof(CoopLobbyHookObservation, events) == 96);


inline constexpr uint32_t CoopUpdateAction = 31;

struct CoopUpdateCommand { uint32_t size, version, action, reserved; uint64_t control; };
static_assert(sizeof(CoopUpdateCommand) == 24);
static_assert(offsetof(CoopUpdateCommand, size) == 0 &&
    offsetof(CoopUpdateCommand, version) == 4 &&
    offsetof(CoopUpdateCommand, action) == 8);
static_assert(offsetof(CoopUpdateCommand, reserved) == 12 &&
    offsetof(CoopUpdateCommand, control) == 16);

struct CoopUpdateObservation {
    uint32_t size, version, error, updateThread;
    uint32_t mode, reserved; // 0 absent, 1 owned standalone, 2 borrowed campaign
    uint64_t updates, tick;
};
static_assert(sizeof(CoopUpdateObservation) == 40);
static_assert(offsetof(CoopUpdateObservation, size) == 0 &&
    offsetof(CoopUpdateObservation, version) == 4 &&
    offsetof(CoopUpdateObservation, error) == 8);
static_assert(offsetof(CoopUpdateObservation, updateThread) == 12 &&
    offsetof(CoopUpdateObservation, mode) == 16 &&
    offsetof(CoopUpdateObservation, reserved) == 20);
static_assert(offsetof(CoopUpdateObservation, updates) == 24 &&
    offsetof(CoopUpdateObservation, tick) == 32);


inline constexpr uint32_t CoopGameSessionGrantAction = 34;
inline constexpr uint32_t CoopGameSessionGrantVersion = 1;
inline constexpr uint32_t CoopGameSessionGrantCommandSize = 488;
inline constexpr uint32_t CoopGameSessionGrantMaxSnapshotBytes = 16 * 1024;
inline constexpr uint32_t CoopGameSessionGrantMaxLifetimeMilliseconds = 600 * 1000;
inline constexpr uint32_t CoopGameSessionGrantUploadFlag = 0;
inline constexpr uint32_t CoopGameSessionGrantRevokeFlag = 1;
inline constexpr uint32_t CoopGameSessionGrantObserveFlag = 2;
inline constexpr uint32_t CoopGameSessionGrantQueryFlag = 3;

struct CoopGameSessionGrantCommand {
    uint32_t size, version, action, flags;
    uint64_t xuid, identityRevision, leaseId;
    GUID gameId;
    uint32_t revision, snapshotBytes;
    int64_t expiresUnixMilliseconds;
    char scid[64];
    char templateName[128];
    char sessionName[224];
};
static_assert(sizeof(CoopGameSessionGrantCommand) == 488);
static_assert(offsetof(CoopGameSessionGrantCommand, size) == 0 &&
    offsetof(CoopGameSessionGrantCommand, version) == 4 &&
    offsetof(CoopGameSessionGrantCommand, action) == 8);
static_assert(offsetof(CoopGameSessionGrantCommand, flags) == 12 &&
    offsetof(CoopGameSessionGrantCommand, xuid) == 16 &&
    offsetof(CoopGameSessionGrantCommand, identityRevision) == 24);
static_assert(offsetof(CoopGameSessionGrantCommand, leaseId) == 32 &&
    offsetof(CoopGameSessionGrantCommand, gameId) == 40 &&
    offsetof(CoopGameSessionGrantCommand, revision) == 56);
static_assert(offsetof(CoopGameSessionGrantCommand, snapshotBytes) == 60 &&
    offsetof(CoopGameSessionGrantCommand, expiresUnixMilliseconds) == 64 &&
    offsetof(CoopGameSessionGrantCommand, scid) == 72);
static_assert(offsetof(CoopGameSessionGrantCommand, templateName) == 136 &&
    offsetof(CoopGameSessionGrantCommand, sessionName) == 264);

struct CoopGameSessionGrantReply {
    uint32_t size, version, error, threadId;
    uint64_t xuid, identityRevision, leaseId;
    uint32_t action, flags, revision, reserved;
};
static_assert(sizeof(CoopGameSessionGrantReply) == 56);
static_assert(offsetof(CoopGameSessionGrantReply, size) == 0 &&
    offsetof(CoopGameSessionGrantReply, version) == 4 &&
    offsetof(CoopGameSessionGrantReply, error) == 8);
static_assert(offsetof(CoopGameSessionGrantReply, threadId) == 12 &&
    offsetof(CoopGameSessionGrantReply, xuid) == 16 &&
    offsetof(CoopGameSessionGrantReply, identityRevision) == 24);
static_assert(offsetof(CoopGameSessionGrantReply, leaseId) == 32 &&
    offsetof(CoopGameSessionGrantReply, action) == 40 &&
    offsetof(CoopGameSessionGrantReply, flags) == 44);
static_assert(offsetof(CoopGameSessionGrantReply, revision) == 48 &&
    offsetof(CoopGameSessionGrantReply, reserved) == 52);

struct CoopGameSessionGrantObservation {
    uint32_t size, version, error, threadId;
    uint32_t active, transportReady, revision, snapshotBytes;
    uint64_t xuid, identityRevision, leaseId;
    GUID gameId;
    uint64_t localListen, stop, deliveryAttempt, activeSubscriptions;
    uint64_t stoppedSubscriptions, delivered, validationFailures;
    uint64_t epochMismatches, queueMismatches, closeDispatched;
    uint64_t reserved;
};
static_assert(sizeof(CoopGameSessionGrantObservation) == 160);
static_assert(offsetof(CoopGameSessionGrantObservation, size) == 0 &&
    offsetof(CoopGameSessionGrantObservation, version) == 4 &&
    offsetof(CoopGameSessionGrantObservation, error) == 8);
static_assert(offsetof(CoopGameSessionGrantObservation, threadId) == 12 &&
    offsetof(CoopGameSessionGrantObservation, active) == 16 &&
    offsetof(CoopGameSessionGrantObservation, transportReady) == 20);
static_assert(offsetof(CoopGameSessionGrantObservation, revision) == 24 &&
    offsetof(CoopGameSessionGrantObservation, snapshotBytes) == 28 &&
    offsetof(CoopGameSessionGrantObservation, xuid) == 32);
static_assert(offsetof(CoopGameSessionGrantObservation, identityRevision) == 40 &&
    offsetof(CoopGameSessionGrantObservation, leaseId) == 48 &&
    offsetof(CoopGameSessionGrantObservation, gameId) == 56);
static_assert(offsetof(CoopGameSessionGrantObservation, localListen) == 72 &&
    offsetof(CoopGameSessionGrantObservation, stop) == 80 &&
    offsetof(CoopGameSessionGrantObservation, deliveryAttempt) == 88);
static_assert(offsetof(CoopGameSessionGrantObservation, activeSubscriptions) == 96 &&
    offsetof(CoopGameSessionGrantObservation, stoppedSubscriptions) == 104 &&
    offsetof(CoopGameSessionGrantObservation, delivered) == 112);
static_assert(offsetof(CoopGameSessionGrantObservation, validationFailures) == 120 &&
    offsetof(CoopGameSessionGrantObservation, epochMismatches) == 128 &&
    offsetof(CoopGameSessionGrantObservation, queueMismatches) == 136);
static_assert(offsetof(CoopGameSessionGrantObservation, closeDispatched) == 144 &&
    offsetof(CoopGameSessionGrantObservation, reserved) == 152);

struct CoopGameSessionGrantQueryReply {
    uint32_t size, version, error, threadId;
    uint64_t highestLeaseId, activeLeaseId, activeXuid, activeIdentityRevision;
    GUID activeGameId;
};
static_assert(sizeof(CoopGameSessionGrantQueryReply) == 64);
static_assert(offsetof(CoopGameSessionGrantQueryReply, size) == 0 &&
    offsetof(CoopGameSessionGrantQueryReply, version) == 4 &&
    offsetof(CoopGameSessionGrantQueryReply, error) == 8);
static_assert(offsetof(CoopGameSessionGrantQueryReply, threadId) == 12 &&
    offsetof(CoopGameSessionGrantQueryReply, highestLeaseId) == 16 &&
    offsetof(CoopGameSessionGrantQueryReply, activeLeaseId) == 24);
static_assert(offsetof(CoopGameSessionGrantQueryReply, activeXuid) == 32 &&
    offsetof(CoopGameSessionGrantQueryReply, activeIdentityRevision) == 40 &&
    offsetof(CoopGameSessionGrantQueryReply, activeGameId) == 48);


inline constexpr uint32_t CoopJoinHandleGrantAction = 35;
inline constexpr uint32_t CoopJoinHandleGrantVersion = 2;
inline constexpr uint32_t CoopJoinHandleGrantMaxLifetimeMilliseconds = 60 * 1000;
inline constexpr uint32_t CoopJoinHandleGrantIssueFlag = 0;
inline constexpr uint32_t CoopJoinHandleGrantRevokeFlag = 1;
inline constexpr uint32_t CoopJoinHandleGrantReadFlag = 2;

struct CoopJoinHandleGrantCommand {
    uint32_t size, version, action, flags;
    uint64_t xuid, identityRevision, leaseId;
    GUID lobbyGuid;
    unsigned char handle[16];
    int64_t expiresUnixMilliseconds;
    uint64_t reserved;
    GUID targetLobbyGuid;
};
static_assert(sizeof(CoopJoinHandleGrantCommand) == 104);
static_assert(offsetof(CoopJoinHandleGrantCommand, size) == 0 &&
    offsetof(CoopJoinHandleGrantCommand, version) == 4 &&
    offsetof(CoopJoinHandleGrantCommand, action) == 8);
static_assert(offsetof(CoopJoinHandleGrantCommand, flags) == 12 &&
    offsetof(CoopJoinHandleGrantCommand, xuid) == 16 &&
    offsetof(CoopJoinHandleGrantCommand, identityRevision) == 24);
static_assert(offsetof(CoopJoinHandleGrantCommand, leaseId) == 32 &&
    offsetof(CoopJoinHandleGrantCommand, lobbyGuid) == 40 &&
    offsetof(CoopJoinHandleGrantCommand, handle) == 56);
static_assert(offsetof(CoopJoinHandleGrantCommand, expiresUnixMilliseconds) == 72 &&
    offsetof(CoopJoinHandleGrantCommand, reserved) == 80 &&
    offsetof(CoopJoinHandleGrantCommand, targetLobbyGuid) == 88);

struct CoopJoinHandleGrantReply {
    uint32_t size, version, error, threadId;
    uint64_t xuid, identityRevision, leaseId;
    GUID lobbyGuid;
    unsigned char handle[16];
    uint32_t flags, state, answerStatus, answers;
    uint64_t issuedTick, monotonicDeadline, answeredTick;
    GUID targetLobbyGuid;
};
static_assert(sizeof(CoopJoinHandleGrantReply) == 128);
static_assert(offsetof(CoopJoinHandleGrantReply, size) == 0 &&
    offsetof(CoopJoinHandleGrantReply, version) == 4 &&
    offsetof(CoopJoinHandleGrantReply, error) == 8);
static_assert(offsetof(CoopJoinHandleGrantReply, threadId) == 12 &&
    offsetof(CoopJoinHandleGrantReply, xuid) == 16 &&
    offsetof(CoopJoinHandleGrantReply, identityRevision) == 24);
static_assert(offsetof(CoopJoinHandleGrantReply, leaseId) == 32 &&
    offsetof(CoopJoinHandleGrantReply, lobbyGuid) == 40 &&
    offsetof(CoopJoinHandleGrantReply, handle) == 56);
static_assert(offsetof(CoopJoinHandleGrantReply, flags) == 72 &&
    offsetof(CoopJoinHandleGrantReply, state) == 76 &&
    offsetof(CoopJoinHandleGrantReply, answerStatus) == 80);
static_assert(offsetof(CoopJoinHandleGrantReply, answers) == 84 &&
    offsetof(CoopJoinHandleGrantReply, issuedTick) == 88 &&
    offsetof(CoopJoinHandleGrantReply, monotonicDeadline) == 96);
static_assert(offsetof(CoopJoinHandleGrantReply, answeredTick) == 104 &&
    offsetof(CoopJoinHandleGrantReply, targetLobbyGuid) == 112);


inline constexpr uint32_t CoopLanJoinAction = 36;
inline constexpr uint32_t CoopLanJoinVersion = 1;
inline constexpr uint32_t CoopLanJoinFlagJoin = 0;
inline constexpr uint32_t CoopLanJoinFlagObserve = 1;
inline constexpr uint32_t CoopLanJoinObserveMilliseconds = 10 * 1000;

struct CoopLanJoinCommand {
    uint32_t size, version, action, flags;
    uint64_t xuid, identityRevision, leaseId;
    GUID lobbyGuid;
    unsigned char handle[16];
    char address[16];
};
static_assert(sizeof(CoopLanJoinCommand) == 88);
static_assert(offsetof(CoopLanJoinCommand, size) == 0 &&
    offsetof(CoopLanJoinCommand, version) == 4 &&
    offsetof(CoopLanJoinCommand, action) == 8);
static_assert(offsetof(CoopLanJoinCommand, flags) == 12 &&
    offsetof(CoopLanJoinCommand, xuid) == 16 &&
    offsetof(CoopLanJoinCommand, identityRevision) == 24);
static_assert(offsetof(CoopLanJoinCommand, leaseId) == 32 &&
    offsetof(CoopLanJoinCommand, lobbyGuid) == 40 &&
    offsetof(CoopLanJoinCommand, handle) == 56);
static_assert(offsetof(CoopLanJoinCommand, address) == 72);

struct CoopLanJoinSample {
    uint64_t tick;
    uint32_t readError, providerKind;   // CoopLobbyProvider* values
    uint64_t lobby;
    GUID lobbyGuid;                     // lobby+0x1D4
    uint32_t generation;                // lobby+0x24
    uint32_t playerCount;               // 0x2143BA0()
    uint8_t connected;                  // lobby+0x26E
    uint8_t lan;                        // lobby+0x4C9 (1225), read by vt+0x160
    uint8_t sessionReady;               // 0x6418E90
    uint8_t dedicatedGate;              // 0x50B48C4
    uint32_t reserved;
    unsigned char lanAddress[24];       // lobby+0x4F0 (1264), read by vt+0x180
    uint64_t raw688, raw704;            // lobby+0x2B0, +0x2C0
};
static_assert(sizeof(CoopLanJoinSample) == 96);
static_assert(offsetof(CoopLanJoinSample, tick) == 0 &&
    offsetof(CoopLanJoinSample, readError) == 8 &&
    offsetof(CoopLanJoinSample, providerKind) == 12);
static_assert(offsetof(CoopLanJoinSample, lobby) == 16 &&
    offsetof(CoopLanJoinSample, lobbyGuid) == 24 &&
    offsetof(CoopLanJoinSample, generation) == 40);
static_assert(offsetof(CoopLanJoinSample, playerCount) == 44 &&
    offsetof(CoopLanJoinSample, connected) == 48 &&
    offsetof(CoopLanJoinSample, lan) == 49);
static_assert(offsetof(CoopLanJoinSample, sessionReady) == 50 &&
    offsetof(CoopLanJoinSample, dedicatedGate) == 51 &&
    offsetof(CoopLanJoinSample, reserved) == 52);
static_assert(offsetof(CoopLanJoinSample, lanAddress) == 56 &&
    offsetof(CoopLanJoinSample, raw688) == 80 &&
    offsetof(CoopLanJoinSample, raw704) == 88);

struct CoopLanJoinObservation {
    uint32_t size, version, error, threadId;
    uint64_t attempts;
    uint32_t state, failedCheck, checkError, handleState;
    uint32_t handleAnswerStatus, handleAnswers;
    uint64_t xuid, identityRevision, leaseId;
    GUID lobbyGuid;
    uint64_t stagedTick, executedTick, observeUntilTick, latestSamples;
    CoopLanJoinSample before, afterCall, latest;
};
static_assert(sizeof(CoopLanJoinObservation) == 408);
static_assert(offsetof(CoopLanJoinObservation, size) == 0 &&
    offsetof(CoopLanJoinObservation, version) == 4 &&
    offsetof(CoopLanJoinObservation, error) == 8);
static_assert(offsetof(CoopLanJoinObservation, threadId) == 12 &&
    offsetof(CoopLanJoinObservation, attempts) == 16 &&
    offsetof(CoopLanJoinObservation, state) == 24);
static_assert(offsetof(CoopLanJoinObservation, failedCheck) == 28 &&
    offsetof(CoopLanJoinObservation, checkError) == 32 &&
    offsetof(CoopLanJoinObservation, handleState) == 36);
static_assert(offsetof(CoopLanJoinObservation, handleAnswerStatus) == 40 &&
    offsetof(CoopLanJoinObservation, handleAnswers) == 44 &&
    offsetof(CoopLanJoinObservation, xuid) == 48);
static_assert(offsetof(CoopLanJoinObservation, identityRevision) == 56 &&
    offsetof(CoopLanJoinObservation, leaseId) == 64 &&
    offsetof(CoopLanJoinObservation, lobbyGuid) == 72);
static_assert(offsetof(CoopLanJoinObservation, stagedTick) == 88 &&
    offsetof(CoopLanJoinObservation, executedTick) == 96 &&
    offsetof(CoopLanJoinObservation, observeUntilTick) == 104);
static_assert(offsetof(CoopLanJoinObservation, latestSamples) == 112 &&
    offsetof(CoopLanJoinObservation, before) == 120 &&
    offsetof(CoopLanJoinObservation, afterCall) == 216);
static_assert(offsetof(CoopLanJoinObservation, latest) == 312);


inline constexpr uint32_t CoopSessionDocumentBoundaryAction = 37;
inline constexpr uint32_t CoopSessionDocumentBoundaryVersion = 1;
inline constexpr uint32_t CoopSessionDocumentBoundaryUninstallFlag = 0;
inline constexpr uint32_t CoopSessionDocumentBoundaryInstallFlag = 1;
inline constexpr uint32_t CoopSessionDocumentBoundaryObserveFlag = 2;
inline constexpr uint32_t CoopSessionDocumentBoundaryMaxEvents = 8;
inline constexpr uint32_t CoopSessionDocumentKindJoin = 1;
inline constexpr uint32_t CoopSessionDocumentKindLeave = 2;
inline constexpr uint32_t CoopSessionDocumentKindCorrelationId = 3;

struct CoopSessionDocumentBoundaryCommand {
    uint32_t size, version, action, flags;
    uint64_t afterSequence;
};
static_assert(sizeof(CoopSessionDocumentBoundaryCommand) == 24);
static_assert(offsetof(CoopSessionDocumentBoundaryCommand, size) == 0 &&
    offsetof(CoopSessionDocumentBoundaryCommand, version) == 4 &&
    offsetof(CoopSessionDocumentBoundaryCommand, action) == 8);
static_assert(offsetof(CoopSessionDocumentBoundaryCommand, flags) == 12 &&
    offsetof(CoopSessionDocumentBoundaryCommand, afterSequence) == 16);

struct CoopSessionDocumentEvent {
    uint64_t sequence;
    uint32_t kind;
    uint32_t localCompleted;
    char scid[64];
    char templateName[128];
    char sessionName[224];
};
static_assert(sizeof(CoopSessionDocumentEvent) == 432);
static_assert(offsetof(CoopSessionDocumentEvent, sequence) == 0 &&
    offsetof(CoopSessionDocumentEvent, kind) == 8 &&
    offsetof(CoopSessionDocumentEvent, localCompleted) == 12);
static_assert(offsetof(CoopSessionDocumentEvent, scid) == 16 &&
    offsetof(CoopSessionDocumentEvent, templateName) == 80 &&
    offsetof(CoopSessionDocumentEvent, sessionName) == 208);

struct CoopSessionDocumentBoundaryObservation {
    uint32_t size, version, error, serviceThread;
    uint32_t pending, installedMask, routeInitializingGate, eventCount;
    uint64_t sequence;
    uint64_t localJoinCompleted, localLeaveCompleted, localCorrelationCompleted;
    uint64_t forwardedJoin, forwardedLeave, forwardedCorrelation;
    uint64_t forwardedGranted, callbackFaults;
    uint64_t dedicatedJoinEnter, coreEndpointEnter, endpointResult, udpJoinStarted;
    uint32_t lastEndpointSessionByte, lastEndpointResultAl;
    CoopSessionDocumentEvent events[CoopSessionDocumentBoundaryMaxEvents];
};
static_assert(sizeof(CoopSessionDocumentBoundaryObservation) == 3600);
static_assert(offsetof(CoopSessionDocumentBoundaryObservation, size) == 0 &&
    offsetof(CoopSessionDocumentBoundaryObservation, version) == 4 &&
    offsetof(CoopSessionDocumentBoundaryObservation, error) == 8);
static_assert(offsetof(CoopSessionDocumentBoundaryObservation, serviceThread) == 12 &&
    offsetof(CoopSessionDocumentBoundaryObservation, pending) == 16 &&
    offsetof(CoopSessionDocumentBoundaryObservation, installedMask) == 20);
static_assert(offsetof(CoopSessionDocumentBoundaryObservation, routeInitializingGate) == 24 &&
    offsetof(CoopSessionDocumentBoundaryObservation, eventCount) == 28 &&
    offsetof(CoopSessionDocumentBoundaryObservation, sequence) == 32);
static_assert(offsetof(CoopSessionDocumentBoundaryObservation, localJoinCompleted) == 40 &&
    offsetof(CoopSessionDocumentBoundaryObservation, localLeaveCompleted) == 48 &&
    offsetof(CoopSessionDocumentBoundaryObservation, localCorrelationCompleted) == 56);
static_assert(offsetof(CoopSessionDocumentBoundaryObservation, forwardedJoin) == 64 &&
    offsetof(CoopSessionDocumentBoundaryObservation, forwardedLeave) == 72 &&
    offsetof(CoopSessionDocumentBoundaryObservation, forwardedCorrelation) == 80);
static_assert(offsetof(CoopSessionDocumentBoundaryObservation, forwardedGranted) == 88 &&
    offsetof(CoopSessionDocumentBoundaryObservation, callbackFaults) == 96 &&
    offsetof(CoopSessionDocumentBoundaryObservation, dedicatedJoinEnter) == 104);
static_assert(offsetof(CoopSessionDocumentBoundaryObservation, coreEndpointEnter) == 112 &&
    offsetof(CoopSessionDocumentBoundaryObservation, endpointResult) == 120 &&
    offsetof(CoopSessionDocumentBoundaryObservation, udpJoinStarted) == 128);
static_assert(offsetof(CoopSessionDocumentBoundaryObservation, lastEndpointSessionByte) == 136 &&
    offsetof(CoopSessionDocumentBoundaryObservation, lastEndpointResultAl) == 140 &&
    offsetof(CoopSessionDocumentBoundaryObservation, events) == 144);


namespace asar::storage {
inline constexpr uint32_t TmsClientMagic = 0x544D5331u;
inline constexpr uint16_t TmsClientVersion = 1u;

enum class TmsClientAction : uint16_t {
    ConfigureBridge = 3,
    ForceRecheck = 4,
    ObserveEvents = 6,
};
enum class TmsClientMode : uint16_t {
    Unknown = 0,
    LocalOnly = 2,
};
#pragma pack(push, 1)
struct TmsClientCommand {
    uint32_t magic = TmsClientMagic;
    uint16_t version = TmsClientVersion;
    uint16_t action{};
    uint32_t flags{}; // ForceRecheck: bit0=remount theater_lobby if active; ObserveEvents: bit0=clear dirtySlotMask
    uint32_t waitTimeoutMs{};
};
static_assert(sizeof(TmsClientCommand) == 16);
static_assert(offsetof(TmsClientCommand, magic) == 0 &&
    offsetof(TmsClientCommand, version) == 4 &&
    offsetof(TmsClientCommand, action) == 6);
static_assert(offsetof(TmsClientCommand, flags) == 8 &&
    offsetof(TmsClientCommand, waitTimeoutMs) == 12);

struct TmsClientConfigureCommand {
    TmsClientCommand header{};
    uint16_t mode{}; // TmsClientMode::LocalOnly (2)
    uint16_t flags{}; // bit0: queue main-thread refresh (remount=false); bit1: clear dirtySlotMask
    uint32_t reserved{};
    uint64_t expectedXuid{};
    wchar_t localRoot[260]{};
};
static_assert(sizeof(TmsClientConfigureCommand) == 552);
static_assert(offsetof(TmsClientConfigureCommand, header) == 0 &&
    offsetof(TmsClientConfigureCommand, mode) == 16 &&
    offsetof(TmsClientConfigureCommand, flags) == 18);
static_assert(offsetof(TmsClientConfigureCommand, reserved) == 20 &&
    offsetof(TmsClientConfigureCommand, expectedXuid) == 24 &&
    offsetof(TmsClientConfigureCommand, localRoot) == 32);

struct TmsClientEventReply {
    uint32_t magic = TmsClientMagic;
    uint16_t version = TmsClientVersion;
    uint16_t mode{};
    uint32_t error{};
    uint32_t iatInstalledMask{};
    uint64_t configuredXuid{};
    uint32_t dirtySlotMask{};
    uint32_t metadataCalls{};
    uint32_t loadCalls{};
    uint32_t saveCalls{};
    uint32_t deleteCalls{};
    uint32_t passthroughCalls{};
    uint32_t recheckCalls{};
    uint32_t remountCalls{};
    uint64_t lastSaveEpochMs{};
};
static_assert(sizeof(TmsClientEventReply) == 64);
static_assert(offsetof(TmsClientEventReply, magic) == 0 &&
    offsetof(TmsClientEventReply, version) == 4 &&
    offsetof(TmsClientEventReply, mode) == 6);
static_assert(offsetof(TmsClientEventReply, error) == 8 &&
    offsetof(TmsClientEventReply, iatInstalledMask) == 12 &&
    offsetof(TmsClientEventReply, configuredXuid) == 16);
static_assert(offsetof(TmsClientEventReply, dirtySlotMask) == 24 &&
    offsetof(TmsClientEventReply, metadataCalls) == 28 &&
    offsetof(TmsClientEventReply, loadCalls) == 32);
static_assert(offsetof(TmsClientEventReply, saveCalls) == 36 &&
    offsetof(TmsClientEventReply, deleteCalls) == 40 &&
    offsetof(TmsClientEventReply, passthroughCalls) == 44);
static_assert(offsetof(TmsClientEventReply, recheckCalls) == 48 &&
    offsetof(TmsClientEventReply, remountCalls) == 52 &&
    offsetof(TmsClientEventReply, lastSaveEpochMs) == 56);

#pragma pack(pop)
} // namespace asar::storage

namespace asar {
inline constexpr uint32_t Magic = 0x41534152, Abi = 2, Capacity = 256;
inline constexpr uint32_t ExceptionSnapshots = 8, ExitSnapshots = 2, SnapshotCapacity = ExceptionSnapshots + ExitSnapshots;

struct Event { uint64_t sequence, qpc; DWORD pid, tid, id, code; };
static_assert(sizeof(Event) == 32);
static_assert(offsetof(Event, sequence) == 0 &&
    offsetof(Event, qpc) == 8 &&
    offsetof(Event, pid) == 16);
static_assert(offsetof(Event, tid) == 20 &&
    offsetof(Event, id) == 24 &&
    offsetof(Event, code) == 28);

struct CrashSnapshot {
    volatile LONG state;
    LONG sequence;
    DWORD thread;
    uint64_t utc;
    EXCEPTION_RECORD exception;
    CONTEXT context;
};
static_assert(sizeof(CrashSnapshot) == 1408);
static_assert(offsetof(CrashSnapshot, state) == 0 &&
    offsetof(CrashSnapshot, sequence) == 4 &&
    offsetof(CrashSnapshot, thread) == 8);
static_assert(offsetof(CrashSnapshot, utc) == 16 &&
    offsetof(CrashSnapshot, exception) == 24 &&
    offsetof(CrashSnapshot, context) == 176);

struct Shared {
    uint32_t magic, abi;
    volatile LONG lock, written, consumed, dropped;
    Event events[Capacity];
    volatile LONG snapshotSequence, snapshotsDropped;
    CrashSnapshot snapshots[SnapshotCapacity];
    volatile LONG collectorReady, initialized;
    DWORD targetPid;
    uint64_t creation, collectorTick;
};
static_assert(sizeof(Shared) == 22336);
static_assert(offsetof(Shared, magic) == 0 &&
    offsetof(Shared, abi) == 4 &&
    offsetof(Shared, lock) == 8);
static_assert(offsetof(Shared, written) == 12 &&
    offsetof(Shared, consumed) == 16 &&
    offsetof(Shared, dropped) == 20);
static_assert(offsetof(Shared, events) == 24 &&
    offsetof(Shared, snapshotSequence) == 8216 &&
    offsetof(Shared, snapshotsDropped) == 8220);
static_assert(offsetof(Shared, snapshots) == 8224 &&
    offsetof(Shared, collectorReady) == 22304 &&
    offsetof(Shared, initialized) == 22308);
static_assert(offsetof(Shared, targetPid) == 22312 &&
    offsetof(Shared, creation) == 22320 &&
    offsetof(Shared, collectorTick) == 22328);

struct Init { uint32_t size, abi; wchar_t channel[128], renderPath[1024]; };
static_assert(sizeof(Init) == 2312);
static_assert(offsetof(Init, size) == 0 &&
    offsetof(Init, abi) == 4 &&
    offsetof(Init, channel) == 8);
static_assert(offsetof(Init, renderPath) == 264);

struct GameInit { uint32_t size, abi; wchar_t path[1024]; uint64_t creation; DWORD pid, reserved; };
static_assert(sizeof(GameInit) == 2072);
static_assert(offsetof(GameInit, size) == 0 &&
    offsetof(GameInit, abi) == 4 &&
    offsetof(GameInit, path) == 8);
static_assert(offsetof(GameInit, creation) == 2056 &&
    offsetof(GameInit, pid) == 2064 &&
    offsetof(GameInit, reserved) == 2068);

} // namespace asar

namespace dsprobe {
inline constexpr uint32_t kDsReportFlagCampaignWon = 0x0800u;

#pragma pack(push, 1)
struct ProtocolCommand {
    uint32_t magic = 0x31435344; // DSC1
    uint16_t version = 1, bytes = sizeof(ProtocolCommand);
    uint32_t pid{}, enabled{};
    uint64_t creation{}, hostObject{}, sequence{};
    uint8_t gameId[16]{}, peerIpv4[4]{};
    uint32_t reserved{};
};
static_assert(sizeof(ProtocolCommand) == 64);
static_assert(offsetof(ProtocolCommand, magic) == 0 &&
    offsetof(ProtocolCommand, version) == 4 &&
    offsetof(ProtocolCommand, bytes) == 6);
static_assert(offsetof(ProtocolCommand, pid) == 8 &&
    offsetof(ProtocolCommand, enabled) == 12 &&
    offsetof(ProtocolCommand, creation) == 16);
static_assert(offsetof(ProtocolCommand, hostObject) == 24 &&
    offsetof(ProtocolCommand, sequence) == 32 &&
    offsetof(ProtocolCommand, gameId) == 40);
static_assert(offsetof(ProtocolCommand, peerIpv4) == 56 &&
    offsetof(ProtocolCommand, reserved) == 60);

struct ProtocolCommandV2 {
    uint32_t magic = 0x31435344; // DSC1
    uint16_t version = 2, bytes = sizeof(ProtocolCommandV2);
    uint32_t pid{}, enabled{};
    uint64_t creation{}, hostObject{}, sequence{};
    uint8_t gameId[16]{};
    uint32_t peerCount{};
    uint8_t peerIpv4s[4][4]{};
    uint32_t reserved{};
};
static_assert(sizeof(ProtocolCommandV2) == 80);
static_assert(offsetof(ProtocolCommandV2, magic) == 0 &&
    offsetof(ProtocolCommandV2, version) == 4 &&
    offsetof(ProtocolCommandV2, bytes) == 6);
static_assert(offsetof(ProtocolCommandV2, pid) == 8 &&
    offsetof(ProtocolCommandV2, enabled) == 12 &&
    offsetof(ProtocolCommandV2, creation) == 16);
static_assert(offsetof(ProtocolCommandV2, hostObject) == 24 &&
    offsetof(ProtocolCommandV2, sequence) == 32 &&
    offsetof(ProtocolCommandV2, gameId) == 40);
static_assert(offsetof(ProtocolCommandV2, peerCount) == 56 &&
    offsetof(ProtocolCommandV2, peerIpv4s) == 60 &&
    offsetof(ProtocolCommandV2, reserved) == 76);

struct ReportFrame {
    uint32_t magic = 0x31525344; // DSR1
    uint16_t version = 1, bytes = sizeof(ReportFrame);
    uint32_t pid{}, flags{};
    uint64_t creation{}, sequence{}, qpc{}, frequency{};
    uint64_t mapState{}, scnr{}, world{}, tickEntries{}, hostObject{}, match{}, pregame{}, updateCount{};
    uint32_t zones{}, worldState{}, lifecycle{}, next{}, hostState{}, sessionMode{}, error{}, members{}, validMask{};
    uint16_t frameRequested{}, frameExecuted{}, udpPorts[16]{};
    uint8_t transition{}, processing{}, processed{}, retry{}, starting{}, precache{}, configured{}, udp1343{};
    uint8_t gameId[16]{};
    char loadedMap[260]{};
    uint64_t lobbyAnswered{}, lobbyRefused{}, lobbyPassed{}, stateResults{}, stateFailed{};
};
static_assert(sizeof(ReportFrame) == 508);
static_assert(offsetof(ReportFrame, magic) == 0 &&
    offsetof(ReportFrame, version) == 4 &&
    offsetof(ReportFrame, bytes) == 6);
static_assert(offsetof(ReportFrame, pid) == 8 &&
    offsetof(ReportFrame, flags) == 12 &&
    offsetof(ReportFrame, creation) == 16);
static_assert(offsetof(ReportFrame, sequence) == 24 &&
    offsetof(ReportFrame, qpc) == 32 &&
    offsetof(ReportFrame, frequency) == 40);
static_assert(offsetof(ReportFrame, mapState) == 48 &&
    offsetof(ReportFrame, scnr) == 56 &&
    offsetof(ReportFrame, world) == 64);
static_assert(offsetof(ReportFrame, tickEntries) == 72 &&
    offsetof(ReportFrame, hostObject) == 80 &&
    offsetof(ReportFrame, match) == 88);
static_assert(offsetof(ReportFrame, pregame) == 96 &&
    offsetof(ReportFrame, updateCount) == 104 &&
    offsetof(ReportFrame, zones) == 112);
static_assert(offsetof(ReportFrame, worldState) == 116 &&
    offsetof(ReportFrame, lifecycle) == 120 &&
    offsetof(ReportFrame, next) == 124);
static_assert(offsetof(ReportFrame, hostState) == 128 &&
    offsetof(ReportFrame, sessionMode) == 132 &&
    offsetof(ReportFrame, error) == 136);
static_assert(offsetof(ReportFrame, members) == 140 &&
    offsetof(ReportFrame, validMask) == 144 &&
    offsetof(ReportFrame, frameRequested) == 148);
static_assert(offsetof(ReportFrame, frameExecuted) == 150 &&
    offsetof(ReportFrame, udpPorts) == 152 &&
    offsetof(ReportFrame, transition) == 184);
static_assert(offsetof(ReportFrame, processing) == 185 &&
    offsetof(ReportFrame, processed) == 186 &&
    offsetof(ReportFrame, retry) == 187);
static_assert(offsetof(ReportFrame, starting) == 188 &&
    offsetof(ReportFrame, precache) == 189 &&
    offsetof(ReportFrame, configured) == 190);
static_assert(offsetof(ReportFrame, udp1343) == 191 &&
    offsetof(ReportFrame, gameId) == 192 &&
    offsetof(ReportFrame, loadedMap) == 208);
static_assert(offsetof(ReportFrame, lobbyAnswered) == 468 &&
    offsetof(ReportFrame, lobbyRefused) == 476 &&
    offsetof(ReportFrame, lobbyPassed) == 484);
static_assert(offsetof(ReportFrame, stateResults) == 492 &&
    offsetof(ReportFrame, stateFailed) == 500);

#pragma pack(pop)
} // namespace dsprobe

namespace dsprobe::platform_wire {
#pragma pack(push, 1)
struct Header {
    uint32_t magic; uint16_t version, bytes;
    uint32_t pid, expectationBytes; uint64_t creation, gsg, revision;
    unsigned char gameId[16]; uint32_t heartbeatBytes, settingsBytes;
};
static_assert(sizeof(Header) == 64);
static_assert(offsetof(Header, magic) == 0 &&
    offsetof(Header, version) == 4 &&
    offsetof(Header, bytes) == 6);
static_assert(offsetof(Header, pid) == 8 &&
    offsetof(Header, expectationBytes) == 12 &&
    offsetof(Header, creation) == 16);
static_assert(offsetof(Header, gsg) == 24 &&
    offsetof(Header, revision) == 32 &&
    offsetof(Header, gameId) == 40);
static_assert(offsetof(Header, heartbeatBytes) == 56 &&
    offsetof(Header, settingsBytes) == 60);

struct HeaderV4Tail {
    uint64_t expectedProtocolSequence{};
    uint8_t expectedProtocolEnabled{};
    uint8_t expectedPeerCount{};
    uint16_t reserved4{};
    uint32_t reserved5{};
    uint8_t expectedPeerIpv4s[4][4]{};
};
static_assert(sizeof(HeaderV4Tail) == 32);
static_assert(offsetof(HeaderV4Tail, expectedProtocolSequence) == 0 &&
    offsetof(HeaderV4Tail, expectedProtocolEnabled) == 8 &&
    offsetof(HeaderV4Tail, expectedPeerCount) == 9);
static_assert(offsetof(HeaderV4Tail, reserved4) == 10 &&
    offsetof(HeaderV4Tail, reserved5) == 12 &&
    offsetof(HeaderV4Tail, expectedPeerIpv4s) == 16);

struct HeaderV4 {
    Header base{};
    HeaderV4Tail tail{};
};
static_assert(sizeof(HeaderV4) == 96);
static_assert(offsetof(HeaderV4, base) == 0 &&
    offsetof(HeaderV4, tail) == 64);

struct Ack {
    uint32_t magic=0x31415044; uint16_t version=3, bytes=sizeof(Ack);
    uint32_t pid=GetCurrentProcessId(), flags{}, error{}, reserved{};
    uint64_t creation{}, gsg{}, revision{}; unsigned char gameId[16]{};
};
static_assert(sizeof(Ack) == 64);
static_assert(offsetof(Ack, magic) == 0 &&
    offsetof(Ack, version) == 4 &&
    offsetof(Ack, bytes) == 6);
static_assert(offsetof(Ack, pid) == 8 &&
    offsetof(Ack, flags) == 12 &&
    offsetof(Ack, error) == 16);
static_assert(offsetof(Ack, reserved) == 20 &&
    offsetof(Ack, creation) == 24 &&
    offsetof(Ack, gsg) == 32);
static_assert(offsetof(Ack, revision) == 40 &&
    offsetof(Ack, gameId) == 48);

struct AckV4 {
    Ack base{};
    uint64_t protocolSequence{};
    uint8_t protocolEnabled{};
    uint8_t protocolPeerCount{};
    uint16_t protocolReserved{};
    uint32_t protocolMatchedFlags{};
    uint8_t protocolPeers[4][4]{};
};
static_assert(sizeof(AckV4) == 96);
static_assert(offsetof(AckV4, base) == 0 &&
    offsetof(AckV4, protocolSequence) == 64 &&
    offsetof(AckV4, protocolEnabled) == 72);
static_assert(offsetof(AckV4, protocolPeerCount) == 73 &&
    offsetof(AckV4, protocolReserved) == 74 &&
    offsetof(AckV4, protocolMatchedFlags) == 76);
static_assert(offsetof(AckV4, protocolPeers) == 80);

struct Expectation {
    unsigned char match[16], party[16];
    uint32_t count, interval, activity, reserved;
    uint64_t xuids[4];
    uint32_t mapId, reserved2;
    uint64_t starter;
    char scenario[260];
};
static_assert(sizeof(Expectation) == 356);
static_assert(offsetof(Expectation, match) == 0 &&
    offsetof(Expectation, party) == 16 &&
    offsetof(Expectation, count) == 32);
static_assert(offsetof(Expectation, interval) == 36 &&
    offsetof(Expectation, activity) == 40 &&
    offsetof(Expectation, reserved) == 44);
static_assert(offsetof(Expectation, xuids) == 48 &&
    offsetof(Expectation, mapId) == 80 &&
    offsetof(Expectation, reserved2) == 84);
static_assert(offsetof(Expectation, starter) == 88 &&
    offsetof(Expectation, scenario) == 96);

#pragma pack(pop)
} // namespace dsprobe::platform_wire

namespace dsprobe::tms {
inline constexpr uint32_t kDtmsRequestMagic = 0x534D5444u;
inline constexpr uint32_t kDtmsResponseMagic = 0x524D5444u;
inline constexpr uint16_t kDtmsOpPutChunk = 1;
inline constexpr uint16_t kDtmsOpGetFile = 2;
inline constexpr uint16_t kDtmsOpAbortTx = 3;
inline constexpr uint32_t kDtmsMaxChunkBytes = 4u * 1024u * 1024u;
inline constexpr uint32_t kDtmsMaxSaveBytes = 16u * 1024u * 1024u;
inline constexpr uint32_t kDtmsMaxPathBytes = 1024u;
inline constexpr uint32_t kDtmsMaxQueryBytes = 16384u;
inline constexpr uint32_t kDtmsMaxTokenBytes = 256u;

#pragma pack(push, 1)
struct DtmsRequestHeader {
    uint32_t magic = kDtmsRequestMagic;
    uint16_t version = 1;
    uint16_t op{};
    uint32_t flags{};
    uint32_t chunkOffset{};
    uint32_t pathBytes{};
    uint32_t queryBytes{};
    uint32_t tokenBytes{};
    uint32_t payloadBytes{};
    uint64_t xuid{};
    uint64_t reserved{};
};
static_assert(sizeof(DtmsRequestHeader) == 48);
static_assert(offsetof(DtmsRequestHeader, magic) == 0 &&
    offsetof(DtmsRequestHeader, version) == 4 &&
    offsetof(DtmsRequestHeader, op) == 6);
static_assert(offsetof(DtmsRequestHeader, flags) == 8 &&
    offsetof(DtmsRequestHeader, chunkOffset) == 12 &&
    offsetof(DtmsRequestHeader, pathBytes) == 16);
static_assert(offsetof(DtmsRequestHeader, queryBytes) == 20 &&
    offsetof(DtmsRequestHeader, tokenBytes) == 24 &&
    offsetof(DtmsRequestHeader, payloadBytes) == 28);
static_assert(offsetof(DtmsRequestHeader, xuid) == 32 &&
    offsetof(DtmsRequestHeader, reserved) == 40);

struct DtmsResponseHeader {
    uint32_t magic = kDtmsResponseMagic;
    uint16_t version = 1;
    uint16_t httpStatus{};
    uint32_t finalized{};
    uint32_t bodyBytes{};
    uint64_t saveRevision{};
    uint64_t reserved{};
};
static_assert(sizeof(DtmsResponseHeader) == 32);
static_assert(offsetof(DtmsResponseHeader, magic) == 0 &&
    offsetof(DtmsResponseHeader, version) == 4 &&
    offsetof(DtmsResponseHeader, httpStatus) == 6);
static_assert(offsetof(DtmsResponseHeader, finalized) == 8 &&
    offsetof(DtmsResponseHeader, bodyBytes) == 12 &&
    offsetof(DtmsResponseHeader, saveRevision) == 16);
static_assert(offsetof(DtmsResponseHeader, reserved) == 24);

#pragma pack(pop)
} // namespace dsprobe::tms

namespace asar::abi {

constexpr bool IsProbeOpcode(uint32_t opcode) noexcept {
    return opcode == 1 || (opcode >= 5 && opcode <= 20) || (opcode >= 22 && opcode <= 24) ||
        opcode == 26 || opcode == 27 || (opcode >= 30 && opcode <= 32) ||
        (opcode >= 34 && opcode <= 42) || opcode == 49 || opcode == 50 || opcode == 51;
}

constexpr bool IsCoopAction(uint32_t action) noexcept {
    return (action >= 1 && action <= 4) || (action >= 26 && action <= 31) ||
        (action >= 34 && action <= 37);
}

constexpr bool IsStorageReadinessAction(uint32_t action) noexcept {
    return action == 0 || action == 2;
}

constexpr bool IsTmsClientAction(uint16_t action) noexcept {
    return action == 3 || action == 4 || action == 6;
}

} // namespace asar::abi

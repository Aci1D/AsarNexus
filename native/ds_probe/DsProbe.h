#pragma once
// Shared state of the LocalDS in-process probe. One DLL, independent modules:
//   lobby  (DsLobby.cpp)  DS-L: local answers at the ServiceLink request entry
//   start  (DsStart.cpp)  scenario launch, local session input, campaign input
//   crypto (DsCrypto.cpp) native default key derivation with Forge's public inputs
// Every module checks the pinned build before touching code and logs to one trace.
#include "AbiContracts.h"
#include "ImageProfiles.h"
#include <cstdint>

namespace dsprobe {

struct DecodedCampaignVariant;

constexpr uintptr_t kLobbyManagerRva = 0x6A6CDF0;               // GSG = *(manager + 0x48)
constexpr uintptr_t kGsgVtableRva = 0x3BFB8B0;

extern uintptr_t exeBase;

void log(const char* format, ...) noexcept;
void logX1AccessFailure(const char* operation, DWORD error, const wchar_t* path) noexcept;
using asar::profiles::PeIdentity;
inline bool stampMatches(uintptr_t base, PeIdentity expected) noexcept {
    return asar::profiles::MatchesAmd64Pe(reinterpret_cast<const void*>(base), expected);
}
bool bytesMatch(uintptr_t rva, const unsigned char* bytes, size_t length) noexcept;
// Writes one code byte with the old protection restored; atomic with respect to
// threads that may be executing the instruction.
bool writeCodeByte(uintptr_t address, unsigned char value) noexcept;
void readSession(uintptr_t* gsg, unsigned char id[16]) noexcept;

bool installLobby(bool answer) noexcept;
bool installStart(const char* scenario, uint32_t mapId) noexcept;
bool installCrypto() noexcept;
bool installReport() noexcept;
void setExpectedScenario(const char* scenario) noexcept;
bool installBootstrap() noexcept;
bool installProtocol() noexcept;
bool installPlatform() noexcept;
bool installSimScriptGuard() noexcept;
bool installTmsStorage() noexcept;
inline constexpr uint32_t kMaximumPlatformBodyBytes = 32768;
// Copies one published revision into the caller's storage.
bool copyPlatformBody(bool heartbeat, uintptr_t gsg, const unsigned char id[16],
    unsigned char (&data)[kMaximumPlatformBodyBytes], size_t& size) noexcept;
bool copyPlatformCampaignClientStateWire(unsigned char (&data)[kMaximumPlatformBodyBytes], size_t& size) noexcept;
bool seedPlatformCampaign(const unsigned char* settings, size_t length) noexcept;
bool platformFrozenCampaignVariant(DecodedCampaignVariant* out, int* resumeSlot = nullptr) noexcept;
void platformParsed(bool heartbeat, bool success, const void* blob, const void* target) noexcept;
void platformRosterConsumed(uintptr_t gsg) noexcept;
void platformSettingsConsumed(uintptr_t gsg) noexcept;
struct ProtocolAppliedState {
    uint64_t appliedSequence{};
    uint64_t hostObject{};
    uint8_t gameId[16]{};
    uint8_t enabled{};
    uint8_t peerCount{};
    uint8_t peerIpv4s[4][4]{};
    bool hasAcceptedControl{};
};
bool protocolControl(const void* command, size_t bytes) noexcept;
void protocolDisconnect() noexcept;
uint32_t protocolFlags() noexcept;
void protocolAppliedState(ProtocolAppliedState* out) noexcept;
void lobbyCounts(uint64_t* answered, uint64_t* refused, uint64_t* passed, uint64_t* results, uint64_t* failed) noexcept;

} // namespace dsprobe

#pragma once
#include "ProbeProtocol.h"
#include <string>
#include <vector>
DWORD CampaignBootstrapRequest(ProbeFrame& frame, unsigned char* image) noexcept;
// Narrow campaign page navigation contract used by the local player adapter.
// The caller supplies the requested activity; this module resolves the carrier
// from the live main-menu graph and the receiver subscription, and never from
// the local identity.
struct CampaignLocalEntryRoute {
    uint32_t requestedActivity{},carrierActivity{},carrierEvent{},carrierFallback{};
    uint32_t nodeName{},soloPresent{},coopPresent{},subscribed{},nodeCount{};
    int32_t dispatchResult{};
    uint64_t receiver{},graph{},ownerGraph{};
};
DWORD CampaignPrepareLocalEntry(uint32_t requestedActivity,CampaignLocalEntryRoute& route) noexcept;
uint32_t CampaignLocalEntryNode() noexcept;
// Receiver that owned the validated campaign page. A changed receiver means the
// UI graph was rebuilt after the request was dispatched.
uintptr_t CampaignLocalEntryReceiver() noexcept;
void __fastcall CampaignMarkUi();
void __fastcall CampaignUpdateUi();
DWORD CampaignBeginRegistry(const std::vector<std::string>& paths) noexcept;
DWORD CampaignBindRegistryRows(uintptr_t storage, uint32_t count) noexcept;
uint32_t CampaignAcceptedRequests() noexcept;
namespace asar {
struct CampaignObservationIdentity;
class NativePatchSet;
DWORD PrepareCampaignCompletionObservation(unsigned char* image, NativePatchSet& patches) noexcept;
DWORD PrepareCampaignMenuRoute(unsigned char* image, NativePatchSet& patches) noexcept;
DWORD PrepareCampaignAutoAdvance(unsigned char* image, NativePatchSet& patches) noexcept;
void JournalCampaignAutoAdvance() noexcept;
}
void CampaignRecordTransition(const char*, uint32_t, const asar::CampaignObservationIdentity* identity = nullptr) noexcept;
uint32_t CampaignExpectedNext(uint32_t map) noexcept;
bool CampaignShowCharacterSelection(bool show) noexcept;
bool CampaignHasRoute(uint32_t map) noexcept;
void CampaignObservePreload(uint32_t current) noexcept;
std::string CampaignBootstrapEvidence();
bool CampaignLocalCoopViewReady() noexcept;

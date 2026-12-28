#pragma once
#include <cstdint>
#include <vector>

namespace asar {
enum class DialogueBankStatus { Missing, Loading, Ready, Failed, Unavailable };
struct DialogueBankProgress { uint32_t required{}, loaded{}, queued{}, failedBank{}, fault{}; };

// Only schedules requests. Forge owns allocation, reads, Wwise callbacks and
// unloading. A disappeared native entry is requested again after a reset.
class DialogueBankRequests {
    struct Bank { uint32_t id; uint64_t requested{}; };
    std::vector<Bank> banks;
public:
    void Configure(const std::vector<uint32_t>& ids) {
        banks.clear(); for (auto id : ids) banks.push_back({id,0});
    }
    template<class Observe, class Enqueue>
    DialogueBankProgress Tick(uint64_t now, Observe observe, Enqueue enqueue) {
        DialogueBankProgress result{static_cast<uint32_t>(banks.size())};
        for (auto& bank : banks) {
            const auto status = observe(bank.id);
            if (status == DialogueBankStatus::Ready) { ++result.loaded; bank.requested=0; continue; }
            if (status == DialogueBankStatus::Failed) { result.failedBank=bank.id; result.fault=13; break; }
            if (status == DialogueBankStatus::Unavailable) continue;
            if (status == DialogueBankStatus::Missing && (!bank.requested || now-bank.requested>=10000) && enqueue(bank.id))
                bank.requested=now ? now : 1;
            if (bank.requested || status == DialogueBankStatus::Loading) ++result.queued;
        }
        return result;
    }
};
bool ConfigureCampaignDialogueBanks(const std::vector<uint32_t>& ids) noexcept;
void StartCampaignDialogueBanks() noexcept;
void ServiceCampaignDialogueBanks() noexcept;
DialogueBankProgress ObserveCampaignDialogueBanks() noexcept;
}

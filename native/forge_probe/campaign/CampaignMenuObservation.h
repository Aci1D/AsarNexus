#pragma once
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <set>
#include <vector>

namespace asar {
struct CampaignMenuView { uintptr_t bus{}, receiver{}, definition{}, node{}, screen{}; uint32_t name{}; };
struct MenuObservationChanged {};
struct MenuObservationInvalid {};

// The event tree is owned by the UI thread. A successful remote read is not
// a transaction: keep whole rows and reject a snapshot that changed underneath
// us before publishing any receiver or dispatching an event.
template<class Read> std::vector<CampaignMenuView> ObserveCampaignMenus(
    uintptr_t bus, uintptr_t receiverType, uint32_t graph, uint32_t event, bool filterEvent, Read read) {
    struct Row { uintptr_t at; std::vector<unsigned char> bytes; };
    std::vector<Row> captured;
    auto take=[&](uintptr_t at,size_t bytes) {auto data=read(at,bytes);captured.push_back({at,data});return data;};
    auto field=[]<class T>(const auto& bytes,size_t offset) {T v{};memcpy(&v,bytes.data()+offset,sizeof(v));return v;};
    const auto header=take(bus+8,16);
    const auto head=field.template operator()<uintptr_t>(header,0),count=field.template operator()<uintptr_t>(header,8);
    if(!head && !count)return {};
    if(!head || count>=3000)throw MenuObservationInvalid{};
    const auto sentinel=take(head,24);
    std::vector<uintptr_t> work{field.template operator()<uintptr_t>(sentinel,8)};
    std::set<uintptr_t> visited;
    std::vector<CampaignMenuView> found;
    while(!work.empty()) {
        const auto at=work.back();work.pop_back();if(at==head)continue;
        if(visited.size()>=3000 || !visited.insert(at).second)throw MenuObservationChanged{};
        const auto row=take(at,56);
        if(row[25])throw MenuObservationChanged{};
        work.push_back(field.template operator()<uintptr_t>(row,0));work.push_back(field.template operator()<uintptr_t>(row,16));
        if(filterEvent && field.template operator()<uint32_t>(row,32)!=event)continue;
        const auto list=field.template operator()<uintptr_t>(row,40),size=field.template operator()<uintptr_t>(row,48);
        if(!size)continue;
        if(!list || size>=256)throw MenuObservationInvalid{};
        const auto links=take(list,16);
        auto cursor=field.template operator()<uintptr_t>(links,0),previous=list;size_t n{};
        while(cursor!=list) {
            if(n++>=size)throw MenuObservationChanged{};
            const auto subscriber=take(cursor,40);
            if(field.template operator()<uintptr_t>(subscriber,8)!=previous)throw MenuObservationChanged{};
            const auto receiver=field.template operator()<uintptr_t>(subscriber,16);
            if(receiver && field.template operator()<uint32_t>(subscriber,24)==1 && !subscriber[36]) {
                const auto type=take(receiver,8);
                if(field.template operator()<uintptr_t>(type,0)==receiverType) {
                    const auto state=take(receiver+40,32);
                    const auto definition=field.template operator()<uintptr_t>(state,0);
                    if(definition) {
                        const auto identity=take(definition,4);
                        if(field.template operator()<uint32_t>(identity,0)==graph &&
                            std::none_of(found.begin(),found.end(),[&](const auto& m){return m.receiver==receiver;})) {
                            CampaignMenuView menu{bus,receiver,definition,field.template operator()<uintptr_t>(state,8),field.template operator()<uintptr_t>(state,24),0};
                            if(menu.node) {const auto node=take(menu.node,4);menu.name=field.template operator()<uint32_t>(node,0);}
                            found.push_back(menu);
                        }
                    }
                }
            }
            previous=cursor;cursor=field.template operator()<uintptr_t>(subscriber,0);
        }
        if(n!=size || field.template operator()<uintptr_t>(links,8)!=previous)throw MenuObservationChanged{};
    }
    if(visited.size()!=count)throw MenuObservationChanged{};
    for(const auto& row:captured)if(read(row.at,row.bytes.size())!=row.bytes)throw MenuObservationChanged{};
    return found;
}
}

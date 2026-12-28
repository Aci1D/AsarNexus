#pragma once
#include <span>
#include <cstdint>
#include <cstring>
#include <string_view>
namespace asar {
struct SuccessorRoute {uint32_t map,next;};
inline bool ValidateSuccessors(std::span<const SuccessorRoute> routes) noexcept {
    if(routes.size()!=19)return false;
    for(size_t i=0;i<routes.size();++i) {
        if(routes[i].map<=3 || routes[i].next!=(i+1<routes.size()?routes[i+1].map:UINT32_MAX))return false;
        for(size_t j=0;j<i;++j)if(routes[j].map==routes[i].map)return false;
    }
    return true;
}
// The descriptor keeps its native type/scnr identity; neither field is a
// catalogue map ID. The whole input is checked before comparing module bytes.
inline bool MatchingPreload(std::span<const unsigned char> options,std::string_view path,
    std::span<const unsigned char> modules,uint32_t expectedScnr,uint32_t& scnr) noexcept {
    if(options.size()!=0x1178 || path.size()>=260 || modules.empty() || modules.size()>4096)return false;
    uint32_t size{},type{};memcpy(&size,options.data(),4);memcpy(&type,options.data()+0x114c,4);memcpy(&scnr,options.data()+0x1150,4);
    if(type!=5 || scnr==UINT32_MAX || scnr!=expectedScnr || size!=modules.size() || memcmp(options.data()+8,modules.data(),modules.size()))return false;
    for(size_t i=0;i<=path.size();++i) {
        auto a=options[0x1048+i];auto b=i<path.size()?static_cast<unsigned char>(path[i]):0;
        if(a=='/')a='\\';if(b=='/')b='\\';
        if(a>='A'&&a<='Z')a+=32;if(b>='A'&&b<='Z')b+=32;
        if(a!=b)return false;
    }
    return true;
}
}

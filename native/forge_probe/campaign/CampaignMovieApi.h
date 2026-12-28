#pragma once
#include <windows.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <span>
#include <cstdint>
#include <cstring>
#include <string_view>
namespace asar::movie {
// Forge's cached Bink rectangle stores the horizontal pair first.
struct OutputRectangle { float left, right, top, bottom; };

inline bool FitOutputRectangle(uint32_t movieWidth, uint32_t movieHeight,
    float viewportWidth, float viewportHeight, OutputRectangle& output) noexcept {
    if (!movieWidth || !movieHeight || !std::isfinite(viewportWidth) || !std::isfinite(viewportHeight) ||
        viewportWidth <= 0 || viewportHeight <= 0) return false;

    const auto movieAspect = static_cast<double>(movieWidth) / movieHeight;
    const auto viewportAspect = static_cast<double>(viewportWidth) / viewportHeight;
    const auto width = std::min(1.0, movieAspect / viewportAspect);
    const auto height = std::min(1.0, viewportAspect / movieAspect);
    output = {static_cast<float>((1.0 - width) / 2), static_cast<float>((1.0 + width) / 2),
        static_cast<float>((1.0 - height) / 2), static_cast<float>((1.0 + height) / 2)};
    return true;
}

struct Metadata {
    uint32_t frames{},width{},height{},numerator{},denominator{},tracks{};bool english{},stereo{};
    std::array<uint32_t,256> ids{};
    std::array<bool,256> trackStereo{};
};
inline bool ReadMetadata(std::span<const unsigned char> data,uint64_t length,Metadata& result) noexcept {
    if(data.size()<44)return false;
    auto word=[&](size_t at){uint32_t v{};memcpy(&v,data.data()+at,4);return v;};
    const auto signature=word(0);if((signature!=0x6932424b && signature!=0x6732424b) || word(4)+8ull!=length)return false;
    const auto count=word(40);const size_t at=signature==0x6932424b?48:44;
    if(count>256 || data.size()<at+12ull*count || !word(8) || !word(28) || !word(32))return false;
    Metadata metadata{};bool found[3]{},stereo[3]{};
    for(uint32_t i=0;i<count;++i) {
        const auto id=word(at+8*count+4*i);
        for(uint32_t j=0;j<i;++j)if(word(at+8*count+4*j)==id)return false;
        if(id<3){found[id]=true;stereo[id]=(word(at+4*count+4*i)&0x20000000)!=0;}
        metadata.ids[i]=id;metadata.trackStereo[i]=(word(at+4*count+4*i)&0x20000000)!=0;
    }
    metadata.frames=word(8);metadata.width=word(20);metadata.height=word(24);
    metadata.numerator=word(28);metadata.denominator=word(32);metadata.tracks=count;
    metadata.english=found[0]&&found[1]&&found[2];metadata.stereo=stereo[0]&&stereo[1]&&stereo[2];result=metadata;
    return result.width>0 && result.height>0 && result.width<=8192 && result.height<=8192;
}
struct Record {void* handle{};std::array<uint32_t,3> requested{},selected{0,1,2};bool mapped{},stereo{};};
inline void SelectTracks(const Metadata& metadata,const std::array<uint32_t,3>& requested,uint32_t count,Record& record) noexcept {
    if(count!=3 || metadata.tracks>metadata.ids.size() || requested[0]==requested[1] || requested[0]==requested[2] || requested[1]==requested[2])return;
    record.requested=requested;record.selected=requested;
    auto index=[&](uint32_t id){for(uint32_t i=0;i<metadata.tracks;++i)if(metadata.ids[i]==id)return i;return metadata.tracks;};
    bool present=true;for(auto id:requested)present=present && index(id)<metadata.tracks;
    if(!present){if(!metadata.english)return;record.selected={0,1,2};}
    record.mapped=true;record.stereo=metadata.trackStereo[index(record.selected[2])];
}
// Per-handle state supports concurrent and repeated movie opens. Track IDs come
// from the validated container, never from the display-language index.
inline uint32_t MapTrack(const Record& record,uint32_t track) noexcept {
    if(record.mapped)for(uint32_t i=0;i<3;++i)if(record.requested[i]==track)return record.selected[i];return track;
}
inline bool CentreStereo(const Record& record,uint32_t track,const uint32_t* speakers,const int32_t* volumes,uint32_t count) noexcept {
    return record.mapped && record.stereo && track==record.requested[2] && count==2 && speakers && volumes && speakers[0]==0 && speakers[1]==0;
}
using Open=void*(WINAPI*)(const char*,uint32_t);
using Unary=void(WINAPI*)(void*);
using Tracks=void(WINAPI*)(uint32_t,uint32_t*);
using Speakers=void(WINAPI*)(void*,uint32_t,uint32_t*,int32_t*,uint32_t);
using Volume=void(WINAPI*)(void*,uint32_t,int32_t);
struct Api {Open open{};Unary next{},close{};Tracks tracks{};Speakers speakers{};Volume volume{};};
}

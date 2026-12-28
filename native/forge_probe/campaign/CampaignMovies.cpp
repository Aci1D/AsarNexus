#include "CampaignMovies.h"
#include <atomic>
#include <algorithm>
#include <sstream>
namespace {
using namespace asar::movie;
Api api;
std::vector<asar::MovieInput> movies;
std::string directory;
SRWLOCK gate=SRWLOCK_INIT;
std::array<Record,64> records{};
std::array<void*,64> retired{};
size_t retirement{};
thread_local std::array<uint32_t,3> requested{};
thread_local uint32_t requestedCount{};
std::atomic<uint32_t> opened{},closed{},failed{},remapped{},centre{},frames{};

using DrawMovie = void(__fastcall*)(unsigned char*, const OutputRectangle*, float);
using RenderContext = const unsigned char*(__fastcall*)();
DrawMovie drawNativeMovie{};
RenderContext currentRenderContext{};

void __fastcall drawFullscreenMovie(unsigned char* playback, const OutputRectangle* rectangle, float alpha) {
    OutputRectangle fitted{};
    if (!rectangle && playback[0x24]) {
        const unsigned char* movie{};
        memcpy(&movie, playback + 0x10, sizeof(movie));
        if (movie) {
            const auto incoming = GetLastError();
            const auto* render = currentRenderContext();
            SetLastError(incoming);
            if (render) {
                uint32_t movieSize[2];
                float viewportSize[2];
                memcpy(movieSize, movie, sizeof(movieSize));
                memcpy(viewportSize, render + 0x31988, sizeof(viewportSize));
                if (FitOutputRectangle(movieSize[0], movieSize[1], viewportSize[0], viewportSize[1], fitted))
                    rectangle = &fitted;
            }
        }
    }
    drawNativeMovie(playback, rectangle, alpha);
}

struct Lock {Lock(){AcquireSRWLockExclusive(&gate);}~Lock(){const auto error=GetLastError();ReleaseSRWLockExclusive(&gate);SetLastError(error);}};
Record* find(void* handle){if(handle)for(auto& record:records)if(record.handle==handle)return &record;return nullptr;}
const asar::MovieInput* resolve(const char* path,uint32_t flags) {
    if(!path || flags&0x0c000000)return nullptr;
    const auto length=strnlen_s(path,32768);if(length==32768)return nullptr;
    std::string name(path,length);std::replace(name.begin(),name.end(),'\\','/');
    for(auto& c:name)if(c>='A' && c<='Z')c+=32;
    if(name.starts_with(directory))name.erase(0,directory.size());
    if(name.starts_with("./"))name.erase(0,2);
    for(const auto& movie:movies)if(name==movie.path || name==movie.path.substr(5))return &movie;
    return nullptr;
}
void WINAPI tracks(uint32_t count,uint32_t* ids) {
    const auto incoming=GetLastError();Lock lock;
    requestedCount=count==3 && ids?3u:0u;
    if(requestedCount)memcpy(requested.data(),ids,12);
    SetLastError(incoming);api.tracks(count,ids);
}
void* WINAPI open(const char* path,uint32_t flags) {
    const auto incoming=GetLastError();Lock lock;const auto movie=resolve(path,flags);
    Record record{};
    if(movie)SelectTracks(movie->metadata,requested,requestedCount,record);
    if(record.mapped) {api.tracks(3,record.selected.data());flags|=0x4000;}
    SetLastError(incoming);auto handle=api.open(path,flags);const auto error=GetLastError();
    // Bink's selection is global; restore the caller's selection after open.
    if(record.mapped)api.tracks(3,requested.data());
    if(handle)for(auto& previous:retired)if(previous==handle)previous=nullptr;
    if(movie) {
        if(!handle)++failed;
        else {
            auto slot=std::find_if(records.begin(),records.end(),[](const auto& value){return !value.handle;});
            if(slot==records.end()){api.close(handle);++failed;SetLastError(ERROR_NOT_ENOUGH_QUOTA);return nullptr;}
            record.handle=handle;*slot=record;++opened;if(record.mapped && record.selected!=record.requested)++remapped;
        }
    }
    SetLastError(error);return handle;
}
void WINAPI next(void* handle){const auto incoming=GetLastError();Lock lock;if(find(handle))++frames;SetLastError(incoming);api.next(handle);}
void WINAPI close(void* handle){
    const auto incoming=GetLastError();Lock lock;
    if(auto record=find(handle)){*record={};retired[retirement++%retired.size()]=handle;++closed;}
    else if(handle && std::find(retired.begin(),retired.end(),handle)!=retired.end()){SetLastError(incoming);return;}
    SetLastError(incoming);api.close(handle);
}
void WINAPI speakers(void* handle,uint32_t track,uint32_t* ids,int32_t* volumes,uint32_t count) {
    const auto incoming=GetLastError();Lock lock;const auto record=find(handle);const auto mapped=record?MapTrack(*record,track):track;
    if(record && CentreStereo(*record,track,ids,volumes,count)) {
        uint32_t output[]{0,0,1,1};int32_t levels[]{volumes[0],0,volumes[0],0};++centre;
        SetLastError(incoming);api.speakers(handle,mapped,output,levels,4);return;
    }
    SetLastError(incoming);api.speakers(handle,mapped,ids,volumes,count);
}
void WINAPI volume(void* handle,uint32_t track,int32_t level) {
    const auto incoming=GetLastError();Lock lock;const auto record=find(handle);
    // Preserve Forge's actual volume, including zero/mute. No guessed boost.
    SetLastError(incoming);api.volume(handle,record?MapTrack(*record,track):track,level);
}
}
DWORD asar::PrepareCampaignMovies(unsigned char* image,const std::vector<MovieInput>& inputs,NativePatchSet& patches) {
    const auto decoder=GetModuleHandleW(L"bink2winrt_x64.uni10.dll");if(!decoder)return ERROR_MOD_NOT_FOUND;
    wchar_t imagePath[32768]{},decoderPath[32768]{};
    if(!GetModuleFileNameW(nullptr,imagePath,32768) || !GetModuleFileNameW(decoder,decoderPath,32768))return GetLastError();
    std::wstring expected=imagePath;const auto slash=expected.find_last_of(L'\\');if(slash==std::wstring::npos)return ERROR_INVALID_NAME;
    expected.resize(slash+1);expected+=L"bink2winrt_x64.uni10.dll";
    if(_wcsicmp(expected.c_str(),decoderPath))return ERROR_REVISION_MISMATCH;
    char host[32768]{};if(!GetModuleFileNameA(nullptr,host,32768))return GetLastError();
    directory=host;std::replace(directory.begin(),directory.end(),'\\','/');directory.resize(directory.find_last_of('/')+1);
    for(auto& c:directory)if(c>='A'&&c<='Z')c+=32;
    movies=inputs;
    for(auto& movie:movies)for(auto& c:movie.path)if(c>='A'&&c<='Z')c+=32;
    struct Import {uint32_t rva;const char* name;void* adapter;void** native;};
    const Import imports[]{
        {0x32856e0,"BinkOpen",reinterpret_cast<void*>(&open),reinterpret_cast<void**>(&api.open)},
        {0x3285640,"BinkNextFrame",reinterpret_cast<void*>(&next),reinterpret_cast<void**>(&api.next)},
        {0x3285630,"BinkClose",reinterpret_cast<void*>(&close),reinterpret_cast<void**>(&api.close)},
        {0x32856c0,"BinkSetSoundTrack",reinterpret_cast<void*>(&tracks),reinterpret_cast<void**>(&api.tracks)},
        {0x3285680,"BinkSetSpeakerVolumes",reinterpret_cast<void*>(&speakers),reinterpret_cast<void**>(&api.speakers)},
        {0x3285678,"BinkSetVolume",reinterpret_cast<void*>(&volume),reinterpret_cast<void**>(&api.volume)}};
    for(const auto& item:imports) {
        const auto original=GetProcAddress(decoder,item.name);if(!original)return ERROR_PROC_NOT_FOUND;
        *item.native=reinterpret_cast<void*>(original);
        if(auto error=patches.Pointer(reinterpret_cast<void**>(image+item.rva),reinterpret_cast<void*>(original),item.adapter))return error;
    }
    // Replace only the fullscreen tail call. The native draw accepts this
    // stack rectangle in place of computing its default source-pixel bounds.
    constexpr unsigned char fullscreenTail[]{0xe9, 0x2c, 0xf2, 0xff, 0xff};
    constexpr unsigned char frameReady[]{0x80, 0x79, 0x24, 0x00};
    constexpr unsigned char optionalRectangle[]{0x48, 0x85, 0xd2, 0x75, 0x09, 0xe8, 0xf6, 0x07, 0x00, 0x00,
        0x48, 0x8d, 0x57, 0x30};
    constexpr unsigned char sourceSize[]{0x48, 0x8b, 0x41, 0x10, 0x8b, 0x38, 0x8b, 0x70, 0x04};
    constexpr unsigned char viewportStore[]{0x0f, 0x11, 0x81, 0x80, 0x19, 0x03, 0x00};
    if (memcmp(image + 0xad8bd6, frameReady, sizeof(frameReady)) ||
        memcmp(image + 0xad8bf0, optionalRectangle, sizeof(optionalRectangle)) ||
        memcmp(image + 0xad9415, sourceSize, sizeof(sourceSize)) ||
        memcmp(image + 0x1584436, viewportStore, sizeof(viewportStore))) return ERROR_REVISION_MISMATCH;

    drawNativeMovie = reinterpret_cast<DrawMovie>(image + 0xad8bd0);
    currentRenderContext = reinterpret_cast<RenderContext>(image + 0x15298d0);
    return patches.Redirect(image + 0xad999f, fullscreenTail, &drawFullscreenMovie);
}
std::string asar::CampaignMoviesEvidence() {
    std::ostringstream out;out<<"{\"opened\":"<<opened<<",\"closed\":"<<closed<<",\"failed\":"<<failed<<",\"mapped\":"<<remapped
        <<",\"centre\":"<<centre<<",\"frames\":"<<frames<<",\"timingNative\":true}";return out.str();
}

#pragma once
#include <cstdint>
namespace asar {
enum class StorageWaitPhase:uint32_t {Unavailable,NotSignedIn,NotRequested,Waiting,Ready,Delayed};
struct StorageWaiting {
    uint64_t user{},object{},since{},last{};uint32_t generation{};bool warned{},active{};StorageWaitPhase phase{};
    bool Observe(uint64_t now,uint64_t xuid,uint64_t storage,bool available,bool ready) noexcept {
        if(xuid!=user || storage!=object || now<last) {user=xuid;object=storage;since=0;warned=false;active=false;}
        last=now;
        if(!available || !xuid || !storage || ready) {
            since=0;warned=false;active=false;phase=!available?StorageWaitPhase::Unavailable:!xuid?StorageWaitPhase::NotSignedIn:!storage?StorageWaitPhase::NotRequested:StorageWaitPhase::Ready;return false;
        }
        if(!active){since=now;active=true;++generation;}
        phase=now-since>=90000?StorageWaitPhase::Delayed:StorageWaitPhase::Waiting;
        if(phase==StorageWaitPhase::Delayed && !warned){warned=true;return true;}return false;
    }
};
}

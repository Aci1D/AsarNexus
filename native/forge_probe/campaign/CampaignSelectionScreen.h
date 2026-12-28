#pragma once
#include <cstdint>
#include <cstring>
#include <span>

namespace asar {
// A live tag reference is 32 bytes: vtable, name length, GID, AssetId,
// group and handle. A valid handle alone does not identify a WPF screen.
inline bool BindCampaignSelectionScreen(std::span<unsigned char> nodes, uintptr_t type,
    uint32_t nameLength, uint64_t asset, uint32_t handle) noexcept {
    if(nodes.size()!=312 || !type || !nameLength || !asset || handle==UINT32_MAX)return false;
    uint32_t node{};memcpy(&node,nodes.data()+156,4);
    if(node!=0x94ca9f21u)return false;
    auto* ref=nodes.data()+196;
    const uint32_t gid=0x0038341b,group=0x77706673;
    memcpy(ref,&type,8);memcpy(ref+8,&nameLength,4);memcpy(ref+12,&gid,4);
    memcpy(ref+16,&asset,8);memcpy(ref+24,&group,4);memcpy(ref+28,&handle,4);
    return true;
}
}

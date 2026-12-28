#pragma once
#include <array>
#include <cstdint>
#include <cstring>

namespace asar::aidialogue {
// Actor iteration can contain a unit whose native object slot is empty. Skip
// that actor using the original loop continuation; never manufacture a unit or
// a voice. For a valid unit replay the exact displaced instruction.
inline std::array<unsigned char, 40> VoiceSelectionGuard(uintptr_t skip, uintptr_t resume) {
    std::array<unsigned char, 40> code{
        0x48,0x85,0xc0,0x75,0x0e, // test rax,rax; jnz valid
        0xff,0x25,0,0,0,0,0,0,0,0,0,0,0,0,
        0x0f,0xb7,0x88,0x72,0x0a,0,0, // movzx ecx,word ptr [rax+A72]
        0xff,0x25,0,0,0,0,0,0,0,0,0,0,0,0};
    memcpy(code.data()+11,&skip,8); memcpy(code.data()+32,&resume,8);
    return code;
}
}

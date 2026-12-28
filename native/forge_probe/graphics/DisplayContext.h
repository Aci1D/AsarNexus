#pragma once
#include <windows.h>
#include <cstddef>
#include <cstdint>
namespace asar {
// Stack layout of DisplayContext.asm. The caller's RSP is never moved by an
// adapter. Tail-return is a separate RET continuation, preserving its ABI.
struct DisplayContext {
    M128A Xmm0,Xmm1,Xmm2,Xmm3,Xmm4,Xmm5,Xmm6,Xmm7,Xmm8,Xmm9,Xmm10,Xmm11,Xmm12,Xmm13,Xmm14,Xmm15;
    uint32_t MxCsr; uint32_t padding[3];
    uint64_t R15,R14,R13,R12,R11,R10,R9,R8,Rdi,Rsi,Rbp,Rbx,Rdx,Rcx,Rax,EFlags,Rip;
};
static_assert(offsetof(DisplayContext,R15)==0x110);
static_assert(offsetof(DisplayContext,Rip)==0x190);
static_assert(sizeof(DisplayContext)==0x1a0); // Last 8 bytes are alignment padding.
inline uintptr_t DisplayStack(const DisplayContext& c) noexcept { return reinterpret_cast<uintptr_t>(&c)+0x198; }
}
extern "C" void AsarDisplayDispatch(asar::DisplayContext* context) noexcept;
extern "C" void AsarDisplayContext();
extern "C" void AsarDisplayReturn();

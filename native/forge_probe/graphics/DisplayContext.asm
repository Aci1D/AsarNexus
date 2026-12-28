; The site thunk pushed its identity without changing RAX. Save all registers,
; flags, MXCSR and SIMD lanes before entering C++; no VEH or INT3 in gameplay.
EXTERN AsarDisplayDispatch:PROC
.code
AsarDisplayContext PROC FRAME
    pushfq
    .allocstack 8
    push rax
    .pushreg rax
    push rcx
    .pushreg rcx
    push rdx
    .pushreg rdx
    push rbx
    .pushreg rbx
    push rbp
    .pushreg rbp
    push rsi
    .pushreg rsi
    push rdi
    .pushreg rdi
    push r8
    .pushreg r8
    push r9
    .pushreg r9
    push r10
    .pushreg r10
    push r11
    .pushreg r11
    push r12
    .pushreg r12
    push r13
    .pushreg r13
    push r14
    .pushreg r14
    push r15
    .pushreg r15
    sub rsp,110h
    .allocstack 110h
    mov rbx,rsp
    .setframe rbx,0
    .endprolog
    movdqu [rbx+000h],xmm0
    movdqu [rbx+010h],xmm1
    movdqu [rbx+020h],xmm2
    movdqu [rbx+030h],xmm3
    movdqu [rbx+040h],xmm4
    movdqu [rbx+050h],xmm5
    movdqu [rbx+060h],xmm6
    movdqu [rbx+070h],xmm7
    movdqu [rbx+080h],xmm8
    movdqu [rbx+090h],xmm9
    movdqu [rbx+0a0h],xmm10
    movdqu [rbx+0b0h],xmm11
    movdqu [rbx+0c0h],xmm12
    movdqu [rbx+0d0h],xmm13
    movdqu [rbx+0e0h],xmm14
    movdqu [rbx+0f0h],xmm15
    stmxcsr [rbx+100h]
    mov rcx,rbx
    and rsp,-16
    sub rsp,20h
    call AsarDisplayDispatch
    ldmxcsr [rbx+100h]
    movdqu xmm0,[rbx+000h]
    movdqu xmm1,[rbx+010h]
    movdqu xmm2,[rbx+020h]
    movdqu xmm3,[rbx+030h]
    movdqu xmm4,[rbx+040h]
    movdqu xmm5,[rbx+050h]
    movdqu xmm6,[rbx+060h]
    movdqu xmm7,[rbx+070h]
    movdqu xmm8,[rbx+080h]
    movdqu xmm9,[rbx+090h]
    movdqu xmm10,[rbx+0a0h]
    movdqu xmm11,[rbx+0b0h]
    movdqu xmm12,[rbx+0c0h]
    movdqu xmm13,[rbx+0d0h]
    movdqu xmm14,[rbx+0e0h]
    movdqu xmm15,[rbx+0f0h]
    lea rsp,[rbx+110h]
    pop r15
    pop r14
    pop r13
    pop r12
    pop r11
    pop r10
    pop r9
    pop r8
    pop rdi
    pop rsi
    pop rbp
    pop rbx
    pop rdx
    pop rcx
    pop rax
    popfq
    ret
AsarDisplayContext ENDP
AsarDisplayReturn PROC
    ret
AsarDisplayReturn ENDP
END

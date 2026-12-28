; Formal read-only observers for the P3 campaign route. Each thunk preserves
; every volatile architectural state, samples without invoking Forge callbacks,
; and then replays the displaced instructions with their original control flow.
EXTERN CoopHandoffObserveDedicatedJoin:PROC
EXTERN CoopHandoffObserveCoreEndpoint:PROC
EXTERN CoopHandoffObserveEndpointResult:PROC
EXTERN CoopHandoffObserveUdpJoinStarted:PROC
EXTERN g_coopDedicatedJoinResume:QWORD
EXTERN g_coopCoreEndpointResume:QWORD
EXTERN g_coopEndpointResultNonzero:QWORD
EXTERN g_coopEndpointResultZero:QWORD
EXTERN g_coopEndpointResultFallthrough:QWORD
EXTERN g_coopUdpJoinStartedAddress:QWORD
EXTERN g_coopUdpJoinStartedResume:QWORD
PUBLIC CoopDedicatedJoinThunk
PUBLIC CoopCoreEndpointThunk
PUBLIC CoopEndpointResultThunk
PUBLIC CoopUdpJoinStartedThunk

; The entry-site thunks start at RSP % 16 = 8; the two redirects inside
; 0x256D4C0 start after push rbp/rsi/rdi and sub rsp,60h, leaving RSP % 16 = 0.
; Choose the subtraction so every call reaches the C++ observer with entry RSP
; aligned to 8 modulo 16 without changing the replay path.
SAVE_VOLATILE MACRO frameSize
    pushfq
    push rax
    push rcx
    push rdx
    push r8
    push r9
    push r10
    push r11
    sub rsp, frameSize
    movdqu xmmword ptr [rsp+20h], xmm0
    movdqu xmmword ptr [rsp+30h], xmm1
    movdqu xmmword ptr [rsp+40h], xmm2
    movdqu xmmword ptr [rsp+50h], xmm3
    movdqu xmmword ptr [rsp+60h], xmm4
    movdqu xmmword ptr [rsp+70h], xmm5
ENDM

RESTORE_VOLATILE MACRO frameSize
    movdqu xmm0, xmmword ptr [rsp+20h]
    movdqu xmm1, xmmword ptr [rsp+30h]
    movdqu xmm2, xmmword ptr [rsp+40h]
    movdqu xmm3, xmmword ptr [rsp+50h]
    movdqu xmm4, xmmword ptr [rsp+60h]
    movdqu xmm5, xmmword ptr [rsp+70h]
    add rsp, frameSize
    pop r11
    pop r10
    pop r9
    pop r8
    pop rdx
    pop rcx
    pop rax
    popfq
ENDM

.code
CoopDedicatedJoinThunk PROC
    SAVE_VOLATILE 88h
    call CoopHandoffObserveDedicatedJoin
    RESTORE_VOLATILE 88h
    mov r11, rsp
    push rbp
    push rsi
    push rdi
    sub rsp, 60h
    jmp qword ptr [g_coopDedicatedJoinResume]
CoopDedicatedJoinThunk ENDP

CoopCoreEndpointThunk PROC
    SAVE_VOLATILE 88h
    call CoopHandoffObserveCoreEndpoint
    RESTORE_VOLATILE 88h
    mov qword ptr [rsp+20h], rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    jmp qword ptr [g_coopCoreEndpointResume]
CoopCoreEndpointThunk ENDP

CoopEndpointResultThunk PROC
    SAVE_VOLATILE 80h
    movzx edx, al
    movzx ecx, byte ptr [rsi]
    call CoopHandoffObserveEndpointResult
    RESTORE_VOLATILE 80h
    cmp byte ptr [rsi], 0
    jne endpoint_nonzero
    test al, al
    je endpoint_zero
    jmp qword ptr [g_coopEndpointResultFallthrough]
endpoint_nonzero:
    jmp qword ptr [g_coopEndpointResultNonzero]
endpoint_zero:
    jmp qword ptr [g_coopEndpointResultZero]
CoopEndpointResultThunk ENDP

CoopUdpJoinStartedThunk PROC
    SAVE_VOLATILE 80h
    call CoopHandoffObserveUdpJoinStarted
    RESTORE_VOLATILE 80h
    push r11
    mov r11, qword ptr [g_coopUdpJoinStartedAddress]
    mov rax, qword ptr [r11]
    pop r11
    jmp qword ptr [g_coopUdpJoinStartedResume]
CoopUdpJoinStartedThunk ENDP

END

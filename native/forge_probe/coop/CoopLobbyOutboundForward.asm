; Tail-forward the outbound Message vtable slots that do not need observation.
; The helper locates the moved native object and the target cached from its
; verified vtable. This adapter preserves the caller's argument registers,
; vector argument registers, and stack arguments for every slot shape.
OPTION CASEMAP:NONE

EXTERN CoopLobbyOutboundResolveForward:PROC

PUBLIC CoopLobbyOutboundForward00
PUBLIC CoopLobbyOutboundForward01
PUBLIC CoopLobbyOutboundForward02
PUBLIC CoopLobbyOutboundForward04
PUBLIC CoopLobbyOutboundForward05
PUBLIC CoopLobbyOutboundForward06
PUBLIC CoopLobbyOutboundForward07
PUBLIC CoopLobbyOutboundForward08
PUBLIC CoopLobbyOutboundForward09
PUBLIC CoopLobbyOutboundForward10
PUBLIC CoopLobbyOutboundForward12
PUBLIC CoopLobbyOutboundForward13
PUBLIC CoopLobbyOutboundForward14
PUBLIC CoopLobbyOutboundForward15
PUBLIC CoopLobbyOutboundForward18

FORWARD_MESSAGE_SLOT MACRO slot
    push rdx
    .pushreg rdx
    push r8
    .pushreg r8
    push r9
    .pushreg r9
    sub rsp, 0B0h
    .allocstack 0B0h
    .endprolog

    movdqu xmmword ptr [rsp+20h], xmm0
    movdqu xmmword ptr [rsp+30h], xmm1
    movdqu xmmword ptr [rsp+40h], xmm2
    movdqu xmmword ptr [rsp+50h], xmm3
    movdqu xmmword ptr [rsp+60h], xmm4
    movdqu xmmword ptr [rsp+70h], xmm5

    lea r8, [rsp+80h]
    lea r9, [rsp+88h]
    mov edx, slot
    call CoopLobbyOutboundResolveForward
    mov r10, qword ptr [rsp+88h]
    mov r11, qword ptr [rsp+80h]

    movdqu xmm0, xmmword ptr [rsp+20h]
    movdqu xmm1, xmmword ptr [rsp+30h]
    movdqu xmm2, xmmword ptr [rsp+40h]
    movdqu xmm3, xmmword ptr [rsp+50h]
    movdqu xmm4, xmmword ptr [rsp+60h]
    movdqu xmm5, xmmword ptr [rsp+70h]
    add rsp, 0B0h
    pop r9
    pop r8
    pop rdx
    mov rcx, r11
    jmp r10
ENDM

.code

CoopLobbyOutboundForward00 PROC FRAME
    FORWARD_MESSAGE_SLOT 0
CoopLobbyOutboundForward00 ENDP

CoopLobbyOutboundForward01 PROC FRAME
    FORWARD_MESSAGE_SLOT 1
CoopLobbyOutboundForward01 ENDP

CoopLobbyOutboundForward02 PROC FRAME
    FORWARD_MESSAGE_SLOT 2
CoopLobbyOutboundForward02 ENDP

CoopLobbyOutboundForward04 PROC FRAME
    FORWARD_MESSAGE_SLOT 4
CoopLobbyOutboundForward04 ENDP

CoopLobbyOutboundForward05 PROC FRAME
    FORWARD_MESSAGE_SLOT 5
CoopLobbyOutboundForward05 ENDP

CoopLobbyOutboundForward06 PROC FRAME
    FORWARD_MESSAGE_SLOT 6
CoopLobbyOutboundForward06 ENDP

CoopLobbyOutboundForward07 PROC FRAME
    FORWARD_MESSAGE_SLOT 7
CoopLobbyOutboundForward07 ENDP

CoopLobbyOutboundForward08 PROC FRAME
    FORWARD_MESSAGE_SLOT 8
CoopLobbyOutboundForward08 ENDP

CoopLobbyOutboundForward09 PROC FRAME
    FORWARD_MESSAGE_SLOT 9
CoopLobbyOutboundForward09 ENDP

CoopLobbyOutboundForward10 PROC FRAME
    FORWARD_MESSAGE_SLOT 10
CoopLobbyOutboundForward10 ENDP

CoopLobbyOutboundForward12 PROC FRAME
    FORWARD_MESSAGE_SLOT 12
CoopLobbyOutboundForward12 ENDP

CoopLobbyOutboundForward13 PROC FRAME
    FORWARD_MESSAGE_SLOT 13
CoopLobbyOutboundForward13 ENDP

CoopLobbyOutboundForward14 PROC FRAME
    FORWARD_MESSAGE_SLOT 14
CoopLobbyOutboundForward14 ENDP

CoopLobbyOutboundForward15 PROC FRAME
    FORWARD_MESSAGE_SLOT 15
CoopLobbyOutboundForward15 ENDP

CoopLobbyOutboundForward18 PROC FRAME
    FORWARD_MESSAGE_SLOT 18
CoopLobbyOutboundForward18 ENDP

END

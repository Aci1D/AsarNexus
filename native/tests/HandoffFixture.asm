; Enter the production thunks with the same RSP alignment as the engine sites.
; Each return label undoes exactly the displaced stack instructions.
EXTERN CoopDedicatedJoinThunk:PROC
EXTERN CoopCoreEndpointThunk:PROC
EXTERN CoopEndpointResultThunk:PROC
EXTERN CoopUdpJoinStartedThunk:PROC
PUBLIC ReturnDedicatedJoin, ReturnCoreEndpoint, ReturnEndpointResult, ReturnUdpStarted
PUBLIC TestEndpointResult, TestUdpStarted

.code
ReturnDedicatedJoin PROC
    add rsp, 60h
    pop rdi
    pop rsi
    pop rbp
    mov eax, 1
    ret
ReturnDedicatedJoin ENDP

ReturnCoreEndpoint PROC
    pop r15
    pop r14
    pop r13
    pop r12
    pop rdi
    pop rsi
    pop rbp
    mov eax, 2
    ret
ReturnCoreEndpoint ENDP

TestEndpointResult PROC
    push rsi
    mov rsi, rcx
    mov eax, edx
    jmp CoopEndpointResultThunk
TestEndpointResult ENDP

ReturnEndpointResult PROC
    pop rsi
    ret
ReturnEndpointResult ENDP

TestUdpStarted PROC
    sub rsp, 8
    jmp CoopUdpJoinStartedThunk
TestUdpStarted ENDP

ReturnUdpStarted PROC
    add rsp, 8
    ret
ReturnUdpStarted ENDP
END

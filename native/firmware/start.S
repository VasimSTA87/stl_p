.intel_syntax noprefix
# AMD64 Microsoft ABI. Save the caller's nonvolatile integer registers.
# RBP anchors the outer frame, including for error returns from nested calls.
.macro enter_host
    push rbx
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    push rbp
    mov rbp, rsp
    sub rsp, 56
.endm
.macro leave_host
    leave
    pop r15
    pop r14
    pop r13
    pop r12
    pop rdi
    pop rsi
    pop rbx
    ret
.endm
.macro fail
    movabs rax, 0x8000000000000015 # EFI_ABORTED
    leave_host
.endm

.section .raw,"ax"
    enter_host
    .byte 0xe8
raw_disp:
    .long 0
    leave_host

.section .efi,"ax"
    enter_host
    test rdx,rdx
    jz invalid
    mov rax,[rdx+64]  # EFI_SYSTEM_TABLE.ConOut
    mov [rbp-8],rax
    .byte 0xff,0x15    # call qword ptr [rip+disp32] through relocated slot
efi_disp:
    .long 0
    leave_host
invalid:
    fail

.section .abort,"ax"
    fail

.section .console,"ax"
# RAX = integer bits or binary64, ECX = unsigned/signed/binary64, R8D = newline
# Buffer is above the 32-byte outgoing home area. 20 digits, CRLF and NUL fit.
number:
    sub rsp,88
    mov r10d,ecx
    cmp ecx,2
    jne integral
    movq xmm0,rax
    cvttsd2si rax,xmm0
    cvtsi2sd xmm1,rax
    ucomisd xmm0,xmm1
    jp bad
    jne bad
integral:
    lea r9,[rsp+84]
    mov word ptr [r9],0
    test r8d,r8d
    jz sign
    sub r9,4
    mov dword ptr [r9],0x000a000d
sign:
    test r10d,r10d
    jz digits
    xor r10d,r10d
    test rax,rax
    jns digits
    neg rax
    inc r10d
digits:
    mov ecx,10
digit:
    xor edx,edx
    div rcx
    add dl,48
    sub r9,2
    mov [r9],dx
    test rax,rax
    jnz digit
    test r10d,r10d
    jz ready
    sub r9,2
    mov word ptr [r9],45
ready:
    mov rdx,r9
    jmp output
string:
    sub rsp,88
output:
    mov rcx,[rbp-8]
    test rcx,rcx
    jz bad
    mov rax,[rcx+8]  # EFI_SIMPLE_TEXT_OUTPUT_PROTOCOL.OutputString
    test rax,rax
    jz bad
    call rax
    test rax,rax
    js firmware_error
    add rsp,88
    ret
bad:
    fail
firmware_error:
    leave_host

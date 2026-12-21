/* SysV adapters for a handwritten mirror of the new Win64 UDP sequences.
   The C shims perform real IPv4 loopback I/O on Linux. */
.intel_syntax noprefix
.text

/* RDI=record, RSI=buffer, EDX=count, ECX=host IP, R8D=host port. */
.globl mirror_udp_sendto
mirror_udp_sendto:
    sub rsp,104
    mov qword ptr [rsp+48],0
    mov qword ptr [rsp+56],0
    mov word ptr [rsp+48],2
    rol r8w,8
    mov [rsp+50],r8w
    bswap ecx
    mov [rsp+52],ecx
    mov r8d,edx
    mov rdx,rsi
    mov rcx,[rdi+8]
    xor r9d,r9d
    lea rax,[rsp+48]
    mov [rsp+32],rax
    mov qword ptr [rsp+40],16
    call fake_sendto
    test eax,eax
    js io_fail
    mov dword ptr [rip+udp_error],0
    add rsp,104
    ret
io_fail:
    call fake_error
    mov [rip+udp_error],eax
    mov eax,-1
    add rsp,104
    ret

/* RDI=record, RSI=buffer, EDX=count. */
.globl mirror_udp_recvfrom
mirror_udp_recvfrom:
    sub rsp,104
    mov dword ptr [rdi+20],0
    mov [rsp+72],rdi
    mov qword ptr [rsp+64],16
    mov qword ptr [rsp+48],0
    mov qword ptr [rsp+56],0
    mov r8d,edx
    mov rdx,rsi
    mov rcx,[rdi+8]
    xor r9d,r9d
    lea rax,[rsp+48]
    mov [rsp+32],rax
    lea rax,[rsp+64]
    mov [rsp+40],rax
    call fake_recvfrom
    test eax,eax
    js io_fail
    mov [rsp+80],eax
    cmp dword ptr [rsp+64],16
    jne unexpected
    cmp word ptr [rsp+48],2
    jne unexpected
    mov rcx,[rsp+72]
    mov eax,[rsp+52]
    bswap eax
    mov [rcx+24],eax
    movzx eax,word ptr [rsp+50]
    rol ax,8
    mov [rcx+28],eax
    mov dword ptr [rcx+20],1
    mov dword ptr [rip+udp_error],0
    mov eax,[rsp+80]
    add rsp,104
    ret
unexpected:
    mov eax,-2
    add rsp,104
    ret

/* RDI=token, ESI=kind (0 accepts both). 32-byte stride, tag 1100. */
.globl mirror_lookup
mirror_lookup:
    mov rax,rdi
    shr rax,60
    cmp eax,12
    jne 3f
    lea rax,[rip+slots]
    mov edx,64
1:  cmp [rax],rdi
    je 2f
    add rax,32
    dec edx
    jne 1b
    jmp 3f
2:  test esi,esi
    jz 4f
    cmp [rax+16],esi
    je 4f
3:  xor eax,eax
4:  ret

/* RDI=record pointer, RSI=seen mask pointer. Return 1 iff new slot. */
.globl mirror_mark
mirror_mark:
    lea r10,[rip+slots]
    mov rax,rdi
    sub rax,r10
    shr rax,5
    bts [rsi],rax
    setnc al
    movzx eax,al
    ret

/* RDI=record pointer. Close only on success, decrement correct kind. */
.globl mirror_udp_close_slot
mirror_udp_close_slot:
    sub rsp,104
    mov [rsp+72],rdi
    mov rcx,[rdi+8]
    call fake_close
    test eax,eax
    jne close_fail
    mov rcx,[rsp+72]
    cmp dword ptr [rcx+16],2
    je udp_count
    dec qword ptr [rip+tcp_live]
    jmp clear
udp_count:
    dec qword ptr [rip+udp_live]
clear:
    mov qword ptr [rcx],0
    mov qword ptr [rcx+8],0
    mov qword ptr [rcx+16],0
    mov qword ptr [rcx+24],0
    mov dword ptr [rip+udp_error],0
    mov eax,1
    add rsp,104
    ret
close_fail:
    call fake_error
    mov [rip+udp_error],eax
    xor eax,eax
    add rsp,104
    ret
.section .note.GNU-stack,"",@progbits

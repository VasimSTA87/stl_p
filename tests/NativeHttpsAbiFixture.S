/* Independent SysV-to-Win64 ABI mirror, not execution of generated PE code.
 * Slots and shadow-space arguments mirror MachineHttpsOpen/Send. */
.intel_syntax noprefix
.text
/* open request: SysV connection, method, path */
.globl mirror_open_request
mirror_open_request:
    sub rsp,56
    mov r8,rdx
    mov rcx,rdi
    mov rdx,rsi
    xor r9d,r9d
    mov qword ptr [rsp+32],0
    mov qword ptr [rsp+40],0
    mov qword ptr [rsp+48],0x00800000
    call fake_open_request
    add rsp,56
    ret

/* TLS option fallback: SysV session */
.globl mirror_tls
mirror_tls:
    sub rsp,56
    mov [rsp+40],rdi
    mov dword ptr [rsp+48],0x2800
    mov rcx,rdi
    mov edx,84
    lea r8,[rsp+48]
    mov r9d,4
    call fake_set_option
    test eax,eax
    jne .tls_done
    mov dword ptr [rsp+48],0x0800
    mov rcx,[rsp+40]
    mov edx,84
    lea r8,[rsp+48]
    mov r9d,4
    call fake_set_option
.tls_done:
    add rsp,56
    ret

/* SysV request, body, count. DWORD out parameters get zeroed slots. */
.globl mirror_send
mirror_send:
    sub rsp,88
    mov [rsp+56],rdi
    mov [rsp+64],rsi
    mov [rsp+72],rdx
    mov rcx,rdi
    mov [rsp+40],rdx
    xor edx,edx
    xor r8d,r8d
    xor r9d,r9d
    mov qword ptr [rsp+32],0
    mov qword ptr [rsp+48],0
    call fake_send
    test eax,eax
    jz .failure
.loop:
    cmp qword ptr [rsp+72],0
    je .receive
    mov qword ptr [rsp+80],0
    mov rcx,[rsp+56]
    mov rdx,[rsp+64]
    mov r8,[rsp+72]
    lea r9,[rsp+80]
    call fake_write
    test eax,eax
    jz .failure
    mov eax,[rsp+80]
    test eax,eax
    jz .no_progress
    cmp rax,[rsp+72]
    ja .failure
    add [rsp+64],rax
    sub [rsp+72],rax
    jmp .loop
.receive:
    mov rcx,[rsp+56]
    xor edx,edx
    call fake_receive
    test eax,eax
    jz .failure
    mov qword ptr [rsp+72],4
    mov qword ptr [rsp+80],0
    mov rcx,[rsp+56]
    mov edx,0x20000013
    xor r8d,r8d
    lea r9,[rsp+80]
    lea rax,[rsp+72]
    mov [rsp+32],rax
    mov qword ptr [rsp+40],0
    call fake_query
    test eax,eax
    jz .failure
    cmp dword ptr [rsp+72],4
    jne .failure
    mov eax,[rsp+80]
    jmp .done
.no_progress:
    mov eax,-29
    jmp .done
.failure:
    mov eax,-1
.done:
    add rsp,88
    ret
.section .note.GNU-stack,"",@progbits

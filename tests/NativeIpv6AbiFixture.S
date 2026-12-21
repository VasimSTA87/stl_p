/* SysV adapters mirroring the Win64 socket call sequences. */
.intel_syntax noprefix
.text
.globl mirror_open6
mirror_open6:
    sub rsp,56
    mov ecx,23
    mov edx,edi
    mov r8d,6
    cmp edx,2
    jne 1f
    mov r8d,17
1:  xor r9d,r9d
    mov qword ptr [rsp+32],0
    mov qword ptr [rsp+40],0x81
    call fake_open6
    add rsp,56
    ret

/* RCX=record, RDX=private sockaddr_in6. */
make:
    mov qword ptr [rdx],0
    mov word ptr [rdx],23
    movzx eax,word ptr [rcx+16]
    rol ax,8
    mov [rdx+2],ax
    mov rax,[rcx]
    mov [rdx+8],rax
    mov rax,[rcx+8]
    mov [rdx+16],rax
    mov eax,[rcx+20]
    mov [rdx+24],eax
    ret
/* RCX=private sockaddr, RDX=record. */
unpack:
    mov r8,[rcx+8]
    mov [rdx],r8
    mov r8,[rcx+16]
    mov [rdx+8],r8
    movzx r8d,word ptr [rcx+2]
    rol r8w,8
    mov [rdx+16],r8d
    mov r8d,[rcx+24]
    mov [rdx+20],r8d
    ret

.globl mirror_bind6
mirror_bind6:
    sub rsp,88
    mov rcx,rsi
    lea rdx,[rsp+48]
    call make
    mov rcx,rdi
    mov r8d,28
    call fake_bind6
    add rsp,88
    ret

.globl mirror_local6
mirror_local6:
    sub rsp,104
    mov [rsp+80],rsi
    mov qword ptr [rsp+88],28
    mov rcx,rdi
    lea rdx,[rsp+48]
    lea r8,[rsp+88]
    call fake_local6
    test eax,eax
    jne 1f
    cmp dword ptr [rsp+88],28
    jne 2f
    cmp word ptr [rsp+48],23
    jne 2f
    lea rcx,[rsp+48]
    mov rdx,[rsp+80]
    call unpack
    xor eax,eax
1:  add rsp,104
    ret
2:  mov eax,-2
    jmp 1b

.globl mirror_v6only
mirror_v6only:
    sub rsp,56
    mov [rsp+48],esi
    mov rcx,rdi
    mov edx,41
    mov r8d,27
    lea r9,[rsp+48]
    mov qword ptr [rsp+32],4
    call fake_v6only
    add rsp,56
    ret

.globl mirror_send6
mirror_send6:
    sub rsp,88
    mov r9d,edx
    mov r10,rsi
    mov r11,rdi
    lea rdx,[rsp+48]
    call make
    mov rcx,r11
    mov rdx,r10
    mov r8d,r9d
    xor r9d,r9d
    lea rax,[rsp+48]
    mov [rsp+32],rax
    mov qword ptr [rsp+40],28
    call fake_send6
    add rsp,88
    ret

.globl mirror_recv6
mirror_recv6:
    sub rsp,104
    mov [rsp+80],rcx
    mov qword ptr [rsp+88],28
    mov rcx,rdi
    mov r8d,edx
    mov rdx,rsi
    xor r9d,r9d
    lea rax,[rsp+48]
    mov [rsp+32],rax
    lea rax,[rsp+88]
    mov [rsp+40],rax
    call fake_recv6
    test eax,eax
    js 1f
    cmp dword ptr [rsp+88],28
    jne 2f
    cmp word ptr [rsp+48],23
    jne 2f
    mov [rsp+96],eax
    lea rcx,[rsp+48]
    mov rdx,[rsp+80]
    call unpack
    mov eax,[rsp+96]
1:  add rsp,104
    ret
2:  mov eax,-2
    jmp 1b

/* Mixed-family registry token lookup and duplicate bitset. */
.globl mirror_find6
mirror_find6:
    mov rax,rdi
    shr rax,60
    cmp eax,12
    jne 3f
    lea rax,[rip+slots]
    mov ecx,64
1:  cmp [rax],rdi
    je 2f
    add rax,64
    dec ecx
    jne 1b
    jmp 3f
2:  test esi,esi
    jz 4f
    cmp [rax+16],esi
    jne 3f
4:  test edx,edx
    jz 5f
    cmp [rax+32],edx
    je 5f
3:  xor eax,eax
5:  ret

.globl mirror_mark6
mirror_mark6:
    lea r10,[rip+slots]
    mov rax,rdi
    sub rax,r10
    shr rax,6
    bts [rsi],rax
    setnc al
    movzx eax,al
    ret
.section .note.GNU-stack,"",@progbits

/* SysV adapters to handwritten mirrors of the Win64 readiness and resolver
   instruction sequences. The fixture's records contain native shim handles,
   not STL registry tokens. Host C shims use real local sockets and getaddrinfo. */
.intel_syntax noprefix
.text
.set READ,112
.set WRITE,632
.set EXCEPT,1152
.set ORIG,1672
.set COUNT,1680
.set TIMEOUT,1688
.set CURSOR,1696
.set LEFT,1704
.set MASK,1712
.set READY,1720
.set TIME,1728
.set SEEN,1736
.set FRAME,1752

.macro add_to set,bit
    test dword ptr [rsp+MASK],\bit
    jz 9f
    mov eax,[rsp+\set]
    lea r10,[rsp+\set+8]
    mov rdx,[rsp+CURSOR]
    mov rdx,[rdx]
    mov [r10+rax*8],rdx
    inc dword ptr [rsp+\set]
9:
.endm
.macro check_set set,bit
    cmp dword ptr [rsp+\set],0
    je 9f
    mov rcx,[rsp+CURSOR]
    mov rcx,[rcx]
    lea rdx,[rsp+\set]
    call fake_isset
    test eax,eax
    jz 9f
    or dword ptr [rsp+MASK],\bit
9:
.endm

/* SysV int poll(records, count, ms). Input handle low word is fixture index. */
.globl mirror_poll
mirror_poll:
    sub rsp,FRAME
    mov [rsp+ORIG],rdi
    mov [rsp+COUNT],rsi
    mov [rsp+TIMEOUT],rdx
    test rsi,rsi
    jz poll_invalid
    cmp rsi,64
    ja poll_invalid
    mov qword ptr [rsp+READ],0
    mov qword ptr [rsp+WRITE],0
    mov qword ptr [rsp+EXCEPT],0
    mov qword ptr [rsp+SEEN],0
    mov qword ptr [rsp+READY],0
    mov [rsp+CURSOR],rdi
    mov [rsp+LEFT],rsi
poll_build:
    mov rcx,[rsp+CURSOR]
    mov eax,[rcx]
    cmp eax,64
    jae poll_invalid
    bts qword ptr [rsp+SEEN],rax
    jc poll_invalid
    mov eax,[rcx+8]
    test eax,eax
    jz poll_invalid
    cmp eax,7
    ja poll_invalid
    mov [rsp+MASK],eax
    add_to READ,1
    add_to WRITE,2
    add_to EXCEPT,4
    add qword ptr [rsp+CURSOR],16
    dec qword ptr [rsp+LEFT]
    jne poll_build

    mov eax,[rsp+TIMEOUT]
    cmp eax,-1
    je poll_infinite
    xor edx,edx
    mov ecx,1000
    div ecx
    mov [rsp+TIME],eax
    imul edx,edx,1000
    mov [rsp+TIME+4],edx
    lea rax,[rsp+TIME]
    jmp poll_time_done
poll_infinite:
    xor eax,eax
poll_time_done:
    mov [rsp+32],rax
    xor ecx,ecx
    xor edx,edx
    xor r8d,r8d
    xor r9d,r9d
    cmp dword ptr [rsp+READ],0
    je 1f
    lea rdx,[rsp+READ]
1:  cmp dword ptr [rsp+WRITE],0
    je 2f
    lea r8,[rsp+WRITE]
2:  cmp dword ptr [rsp+EXCEPT],0
    je 3f
    lea r9,[rsp+EXCEPT]
3:  call fake_select
    test eax,eax
    js poll_failed

    mov rax,[rsp+ORIG]
    mov [rsp+CURSOR],rax
    mov rax,[rsp+COUNT]
    mov [rsp+LEFT],rax
poll_out:
    mov qword ptr [rsp+MASK],0
    check_set READ,1
    check_set WRITE,2
    check_set EXCEPT,4
    mov eax,[rsp+MASK]
    mov rcx,[rsp+CURSOR]
    mov [rcx+12],eax
    test eax,eax
    jz 4f
    inc qword ptr [rsp+READY]
4:  add qword ptr [rsp+CURSOR],16
    dec qword ptr [rsp+LEFT]
    jne poll_out
    mov dword ptr [rip+last_error],0
    mov rax,[rsp+READY]
    add rsp,FRAME
    ret
poll_failed:
    call fake_error
    mov [rip+last_error],eax
poll_invalid:
    mov rax,-1
    add rsp,FRAME
    ret

/* SysV int resolve(UTF16 host, uint32_t *out, uint32_t cap). */
.globl mirror_resolve
mirror_resolve:
    sub rsp,232
    mov [rsp+112],rsi
    mov [rsp+120],rdx
    mov qword ptr [rsp+128],0 /* written */
    mov qword ptr [rsp+136],0 /* hints */
    mov qword ptr [rsp+144],0
    mov qword ptr [rsp+152],0
    mov qword ptr [rsp+160],0
    mov qword ptr [rsp+168],0
    mov qword ptr [rsp+176],0
    mov qword ptr [rsp+184],0 /* head */
    mov dword ptr [rsp+140],2
    mov dword ptr [rsp+144],1
    mov dword ptr [rsp+148],6
    mov rcx,rdi
    xor edx,edx
    lea r8,[rsp+136]
    lea r9,[rsp+184]
    call fake_resolve
    test eax,eax
    jne dns_fail
    mov rax,[rsp+184]
    mov [rsp+192],rax
dns_scan:
    mov rax,[rsp+192]
    test rax,rax
    jz dns_release
    cmp dword ptr [rax+4],2
    jne dns_next
    cmp qword ptr [rax+16],16
    jb dns_next
    mov rcx,[rax+32]
    test rcx,rcx
    jz dns_next
    cmp word ptr [rcx],2
    jne dns_next
    mov edx,[rcx+4]
    bswap edx
    mov rcx,[rsp+112]
    mov [rcx],edx
    add qword ptr [rsp+112],4
    inc qword ptr [rsp+128]
    mov rax,[rsp+128]
    cmp rax,[rsp+120]
    jae dns_release
dns_next:
    mov rax,[rsp+192]
    mov rax,[rax+40]
    mov [rsp+192],rax
    jmp dns_scan
dns_release:
    mov rcx,[rsp+184]
    test rcx,rcx
    jz dns_freed
    call fake_free
dns_freed:
    mov rax,[rsp+128]
    test rax,rax
    jz dns_no_data
    mov dword ptr [rip+last_error],0
    add rsp,232
    ret
dns_no_data:
    mov eax,11004
dns_fail:
    mov [rip+last_error],eax
    mov rax,-1
    add rsp,232
    ret

/* SysV int64 query(handle, kind, flag) kinds: 0 FIONBIO, 1 FIONREAD,
   2 SO_ERROR, 3 TCP_NODELAY, 4 SO_KEEPALIVE. */
.globl mirror_control
mirror_control:
    sub rsp,152
    mov rcx,rdi
    mov qword ptr [rsp+112],0
    cmp esi,0
    je ctl_block
    cmp esi,1
    je ctl_pending
    cmp esi,2
    je ctl_error
    mov [rsp+112],edx
    mov edx,6
    mov r8d,1
    cmp esi,3
    je ctl_setopt
    mov edx,0xffff
    mov r8d,8
ctl_setopt:
    lea r9,[rsp+112]
    mov qword ptr [rsp+32],4
    call fake_setopt
    jmp ctl_bool
ctl_block:
    mov eax,edx
    xor eax,1
    mov [rsp+112],eax
    mov edx,0x8004667e
    lea r8,[rsp+112]
    call fake_ioctl
    jmp ctl_bool
ctl_pending:
    mov edx,0x4004667f
    lea r8,[rsp+112]
    call fake_ioctl
    test eax,eax
    jne ctl_fail
    mov eax,[rsp+112]
    jmp ctl_ok
ctl_error:
    mov qword ptr [rsp+120],4
    mov edx,0xffff
    mov r8d,0x1007
    lea r9,[rsp+112]
    lea rax,[rsp+120]
    mov [rsp+32],rax
    call fake_getopt
    test eax,eax
    jne ctl_fail
    cmp dword ptr [rsp+120],4
    jne ctl_fail
    movsxd rax,dword ptr [rsp+112]
    jmp ctl_ok
ctl_bool:
    test eax,eax
    jne ctl_fail
    mov eax,1
ctl_ok:
    mov dword ptr [rip+last_error],0
    add rsp,152
    ret
ctl_fail:
    call fake_error
    mov [rip+last_error],eax
    mov rax,-1
    add rsp,152
    ret

.globl mirror_last_error
mirror_last_error:
    mov eax,[rip+last_error]
    ret
.bss
.align 8
last_error: .zero 8
.section .note.GNU-stack,"",@progbits

/* SysV adapters around a handwritten mirror of the STL Win64 socket
   emitter sequences. Linux ms_abi shims perform actual loopback I/O.
   Programming errors return sentinels instead of exiting the fixture. */
.intel_syntax noprefix
.text

/* Return free slot in RAX, or zero. */
free_slot:
    lea rax,[rip+table]
    mov edx,64
1:  cmp qword ptr [rax],0
    je 2f
    add rax,16
    dec edx
    jne 1b
    xor eax,eax
2:  ret

/* Private RCX=token; RAX=slot or zero. */
lookup:
    mov rax,rcx
    shr rax,60
    cmp eax,12
    jne 2f
    lea rax,[rip+table]
    mov edx,64
1:  cmp [rax],rcx
    je 3f
    add rax,16
    dec edx
    jne 1b
2:  xor eax,eax
3:  ret

/* Common publication path: RAX=SOCKET, saved free slot at rsp+136. */
publish:
    cmp rax,-1
    je publish_fail
    mov rcx,[rsp+136]
    mov [rcx+8],rax
    mov rax,[rip+sequence]
    inc rax
    mov r10,0x0fffffffffffffff
    cmp rax,r10
    ja open_fail
    mov [rip+sequence],rax
    bts rax,62
    bts rax,63
    mov [rcx],rax
    inc qword ptr [rip+live]
    xor edx,edx
    mov [rip+last_error],edx
    add rsp,152
    ret
publish_fail:
    call fake_error
    mov [rip+last_error],eax
open_fail:
    xor eax,eax
    add rsp,152
    ret

.globl mirror_open
mirror_open:
    sub rsp,152
    call free_slot
    test rax,rax
    jz open_fail
    mov [rsp+136],rax
    mov ecx,2
    mov edx,1
    mov r8d,6
    xor r9d,r9d
    mov qword ptr [rsp+32],0
    mov qword ptr [rsp+40],0x81
    call fake_open
    jmp publish

.globl mirror_accept
mirror_accept:
    sub rsp,152
    mov [rsp+112],rdi
    call free_slot
    test rax,rax
    jz open_fail
    mov [rsp+136],rax
    mov rcx,[rsp+112]
    call lookup
    test rax,rax
    jz open_fail
    mov rcx,[rax+8]
    xor edx,edx
    xor r8d,r8d
    call fake_accept
    jmp publish

/* token, host-order IP, port, operation (0=bind,1=connect). */
.globl mirror_address
mirror_address:
    sub rsp,152
    mov [rsp+136],rcx
    mov qword ptr [rsp+112],0
    mov qword ptr [rsp+120],0
    mov word ptr [rsp+112],2
    mov eax,edx
    rol ax,8
    mov [rsp+114],ax
    mov eax,esi
    bswap eax
    mov [rsp+116],eax
    mov rcx,rdi
    call lookup
    test rax,rax
    jz bool_invalid
    mov rcx,[rax+8]
    lea rdx,[rsp+112]
    mov r8d,16
    cmp qword ptr [rsp+136],0
    jne address_connect
    call fake_bind
    jmp bool_result
address_connect:
    call fake_connect
    jmp bool_result

/* token, scalar, 0=listen,1=shutdown */
.globl mirror_control
mirror_control:
    sub rsp,152
    mov [rsp+112],rsi
    mov [rsp+120],rdx
    mov rcx,rdi
    call lookup
    test rax,rax
    jz bool_invalid
    mov rcx,[rax+8]
    mov rdx,[rsp+112]
    cmp qword ptr [rsp+120],0
    jne control_shutdown
    call fake_listen
    jmp bool_result
control_shutdown:
    call fake_shutdown
    jmp bool_result

/* token, timeout, 1=receive,0=send */
.globl mirror_timeout
mirror_timeout:
    sub rsp,152
    mov [rsp+112],rsi
    mov [rsp+120],rdx
    mov rcx,rdi
    call lookup
    test rax,rax
    jz bool_invalid
    mov rcx,[rax+8]
    mov edx,0xffff
    mov r8d,0x1005
    cmp qword ptr [rsp+120],0
    je 1f
    mov r8d,0x1006
1:  lea r9,[rsp+112]
    mov qword ptr [rsp+32],4
    call fake_setopt
    jmp bool_result

/* token, peer flag, port flag */
.globl mirror_endpoint
mirror_endpoint:
    sub rsp,152
    mov [rsp+136],rdx
    mov [rsp+144],rsi
    mov qword ptr [rsp+112],0
    mov qword ptr [rsp+120],0
    mov qword ptr [rsp+128],16
    mov rcx,rdi
    call lookup
    test rax,rax
    jz value_invalid
    mov rcx,[rax+8]
    lea rdx,[rsp+112]
    lea r8,[rsp+128]
    cmp qword ptr [rsp+144],0
    jne endpoint_peer
    call fake_local
    jmp endpoint_check
endpoint_peer:
    call fake_peer
endpoint_check:
    test eax,eax
    jne value_failed
    cmp dword ptr [rsp+128],16
    jne value_invalid
    cmp word ptr [rsp+112],2
    jne value_invalid
    cmp qword ptr [rsp+136],0
    je endpoint_ip
    movzx eax,word ptr [rsp+114]
    rol ax,8
    jmp value_success
endpoint_ip:
    mov eax,[rsp+116]
    bswap eax
    jmp value_success

/* token, pointer, count, 1=send/0=receive. Allocator checks tested
   in Windows STL smoke tests, not duplicated by this fixture. */
.globl mirror_io
mirror_io:
    sub rsp,152
    mov [rsp+112],rsi
    mov [rsp+120],rdx
    mov [rsp+128],rcx
    mov rcx,rdi
    call lookup
    test rax,rax
    jz value_invalid
    mov rcx,[rax+8]
    mov rdx,[rsp+112]
    mov r8,[rsp+120]
    xor r9d,r9d
    cmp qword ptr [rsp+128],0
    je io_receive
    call fake_send
    jmp io_check
io_receive:
    call fake_recv
io_check:
    test eax,eax
    js value_failed
value_success:
    xor edx,edx
    mov [rip+last_error],edx
    mov eax,eax
    add rsp,152
    ret
value_failed:
    call fake_error
    mov [rip+last_error],eax
value_invalid:
    mov rax,-1
    add rsp,152
    ret

.globl mirror_close
mirror_close:
    sub rsp,152
    mov rcx,rdi
    call lookup
    test rax,rax
    jz bool_invalid
    mov [rsp+112],rax
    mov rcx,[rax+8]
    call fake_close
    test eax,eax
    jne bool_failed
    mov rcx,[rsp+112]
    mov qword ptr [rcx],0
    mov qword ptr [rcx+8],0
    dec qword ptr [rip+live]
bool_result:
    test eax,eax
    jne bool_failed
    xor edx,edx
    mov [rip+last_error],edx
    mov eax,1
    add rsp,152
    ret
bool_failed:
    call fake_error
    mov [rip+last_error],eax
bool_invalid:
    xor eax,eax
    add rsp,152
    ret

.globl mirror_count
mirror_count:
    mov rax,[rip+live]
    ret
.globl mirror_error
mirror_error:
    mov eax,[rip+last_error]
    ret

.bss
.align 16
sequence: .zero 8
live: .zero 8
last_error: .zero 8
table: .zero 1024
.section .note.GNU-stack,"",@progbits

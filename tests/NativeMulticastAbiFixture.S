/* SysV adapters mirroring setsockopt/getsockopt Win64 argument placement.
 * Input: RDI=64-bit socket, ESI=level, EDX=option, RCX=buffer, R8=len/len pointer. */
.intel_syntax noprefix
.text
.globl mirror_multicast_set
mirror_multicast_set:
    sub rsp,40
    mov qword ptr [rsp+32],r8
    mov r9,rcx
    mov r8d,edx
    mov edx,esi
    mov rcx,rdi
    call fake_multicast_set
    add rsp,40
    ret
.globl mirror_multicast_get
mirror_multicast_get:
    sub rsp,40
    mov [rsp+32],r8
    mov r9,rcx
    mov r8d,edx
    mov edx,esi
    mov rcx,rdi
    call fake_multicast_get
    add rsp,40
    ret
.section .note.GNU-stack,"",@progbits

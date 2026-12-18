/* SysV adapters to a handwritten mirror of the Win64 emitter sequences.
   Error paths return zero/-1 rather than terminating the process. */
.intel_syntax noprefix
.text
.globl sync_create
sync_create: /* kind, first, second */
    sub rsp, 152
    mov [rsp+112], rdi
    mov [rsp+120], rsi
    mov [rsp+128], rdx
    cmp edi, 2
    jne create_scan_start
    test rdx, rdx
    jz create_fail
    cmp rdx, 2147483647
    ja create_fail
    cmp rsi, rdx
    ja create_fail
create_scan_start:
    lea rax, [rip+table]
    mov edx, 64
create_scan:
    cmp qword ptr [rax], 0
    je create_found
    add rax, 32
    dec edx
    jne create_scan
    jmp create_fail
create_found:
    mov [rsp+136], rax
    mov rcx, rax
    mov rax, [rip+sequence]
    inc rax
    test rax, rax
    jle create_fail
    mov [rip+sequence], rax
    bts rax, 63
    mov [rcx], rax
    mov rax, [rsp+112]
    mov [rcx+16], rax
    xor ecx, ecx
    mov rdx, [rsp+120]
    mov r8, [rsp+128]
    xor r9d, r9d
    cmp eax, 1
    je create_event
    cmp eax, 2
    je create_sem
    xor edx, edx
    xor r8d, r8d
    call fake_mutex
    jmp create_check
create_event:
    call fake_event
    jmp create_check
create_sem:
    call fake_sem
create_check:
    test rax, rax
    jz create_clear
    mov rcx, [rsp+136]
    mov [rcx+8], rax
    inc qword ptr [rip+live]
    mov rax, [rcx]
    add rsp, 152
    ret
create_clear:
    mov rcx, [rsp+136]
    mov qword ptr [rcx], 0
create_fail:
    xor eax, eax
    add rsp, 152
    ret

/* Win64 private lookup: RCX=token, RAX=record or zero. */
lookup:
    test rcx, rcx
    jns lookup_miss
    lea rax, [rip+table]
    mov edx, 64
lookup_scan:
    cmp [rax], rcx
    je lookup_found
    add rax, 32
    dec edx
    jne lookup_scan
lookup_miss:
    xor eax, eax
lookup_found:
    ret

.globl sync_wait
sync_wait: /* token, milliseconds */
    sub rsp, 152
    mov [rsp+112], rsi
    mov rcx, rdi
    call lookup
    test rax, rax
    jz wait_fail
    mov rcx, [rax+8]
    mov rdx, [rsp+112]
    call fake_wait
    test eax, eax
    jz wait_ready
    cmp eax, 258
    je wait_timeout
    cmp eax, 128
    jne wait_fail
    mov eax, 2
    jmp wait_done
wait_ready:
    mov eax, 1
    jmp wait_done
wait_timeout:
    xor eax, eax
    jmp wait_done
wait_fail:
    mov eax, -1
wait_done:
    add rsp, 152
    ret

.globl sync_signal
sync_signal: /* token, operation: 1=set, 2=reset, 3=unlock */
    sub rsp, 152
    mov [rsp+112], rsi
    mov rcx, rdi
    call lookup
    test rax, rax
    jz signal_fail
    cmp qword ptr [rsp+112], 3
    je signal_mutex
    cmp qword ptr [rax+16], 1
    jne signal_fail
    mov rcx, [rax+8]
    cmp qword ptr [rsp+112], 2
    je signal_reset
    call fake_set
    jmp signal_done
signal_reset:
    call fake_reset
    jmp signal_done
signal_mutex:
    cmp qword ptr [rax+16], 3
    jne signal_fail
    mov rcx, [rax+8]
    call fake_unlock
    jmp signal_done
signal_fail:
    xor eax, eax
signal_done:
    add rsp, 152
    ret

.globl sync_release
sync_release: /* token, amount -> previous count or -1 */
    sub rsp, 152
    mov [rsp+112], rsi
    test rsi, rsi
    jz release_fail
    cmp rsi, 2147483647
    ja release_fail
    mov rcx, rdi
    call lookup
    test rax, rax
    jz release_fail
    cmp qword ptr [rax+16], 2
    jne release_fail
    mov rcx, [rax+8]
    mov rdx, [rsp+112]
    lea r8, [rsp+120]
    call fake_release
    test eax, eax
    jz release_fail
    mov eax, dword ptr [rsp+120]
    jmp release_done
release_fail:
    mov rax, -1
release_done:
    add rsp, 152
    ret

.globl sync_close
sync_close:
    sub rsp, 152
    mov rcx, rdi
    call lookup
    test rax, rax
    jz close_fail
    mov [rsp+112], rax
    mov rcx, [rax+8]
    call fake_close
    test eax, eax
    jz close_fail
    mov rcx, [rsp+112]
    mov qword ptr [rcx], 0
    mov qword ptr [rcx+8], 0
    mov qword ptr [rcx+16], 0
    dec qword ptr [rip+live]
    mov eax, 1
close_done:
    add rsp, 152
    ret
close_fail:
    xor eax, eax
    jmp close_done

.globl sync_count
sync_count:
    mov rax, [rip+live]
    ret

.globl sync_clock
sync_clock:
    sub rsp, 152
    lea rcx, [rsp+112]
    call fake_clock
    test eax, eax
    jz clock_fail
    mov rax, [rsp+112]
    test rax, rax
    js clock_fail
    add rsp, 152
    ret
clock_fail:
    xor eax, eax
    add rsp, 152
    ret

.bss
.align 16
sequence: .zero 8
live: .zero 8
table: .zero 2048
.section .note.GNU-stack,"",@progbits

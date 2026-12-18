/* Linux SysV test adapters + Win64 ABI callback, using the same register,
   context, stack-argument and registry sequences as the Native emitter.
   Error paths return sentinels here instead of terminating the test process. */
.intel_syntax noprefix
.text
.globl thread_init
thread_init:
    sub rsp, 152
    call fake_id
    mov dword ptr [rip+owner], eax
    add rsp, 152
    ret

/* SysV uint64_t thread_start(const uint64_t args[4]) */
.globl thread_start
thread_start:
    sub rsp, 152
    mov [rsp+112], rdi
    call fake_id
    cmp eax, dword ptr [rip+owner]
    jne start_fail
    lea rax, [rip+table]
    mov edx, 64
start_scan:
    cmp qword ptr [rax+40], 0
    je start_found
    add rax, 64
    dec edx
    jne start_scan
    jmp start_fail
start_found:
    mov [rsp+120], rax
    mov rcx, [rsp+120]
    mov rdx, [rsp+112]
    mov rax, [rdx]
    mov [rcx], rax
    mov rax, [rdx+8]
    mov [rcx+8], rax
    mov rax, [rdx+16]
    mov [rcx+16], rax
    mov rax, [rdx+24]
    mov [rcx+24], rax
    mov qword ptr [rcx+32], 0
    mov rax, [rip+sequence]
    inc rax
    jz start_fail
    mov [rip+sequence], rax
    mov [rcx+40], rax
    xor ecx, ecx
    xor edx, edx
    lea r8, [rip+entry]
    mov r9, [rsp+120]
    mov qword ptr [rsp+32], 0
    mov qword ptr [rsp+40], 0
    call fake_create
    test rax, rax
    jz start_failed_create
    mov rcx, [rsp+120]
    mov [rcx+48], rax
    inc qword ptr [rip+live]
    mov rax, [rcx+40]
    add rsp, 152
    ret
start_failed_create:
    mov rcx, [rsp+120]
    mov qword ptr [rcx+40], 0
start_fail:
    xor eax, eax
    add rsp, 152
    ret

/* Win64 callback receives RCX=context; private STL target returns XMM0. */
entry:
    sub rsp, 120
    mov [rsp+112], rcx
    call worker_target
    mov rcx, [rsp+112]
    movsd [rcx+32], xmm0
    xor eax, eax
    add rsp, 120
    ret

worker_target:
    /* args: gate+counter pointer, iterations, delta, exact return word */
    mov rax, [rcx]
worker_spin:
    cmp qword ptr [rax], 0
    jne worker_loop_setup
    pause
    jmp worker_spin
worker_loop_setup:
    mov rdx, [rcx+8]
    mov r8, [rcx+16]
    test rdx, rdx
    jz worker_done
worker_loop:
    lock add [rax+8], r8
    dec rdx
    jne worker_loop
worker_done:
    movq xmm0, [rcx+24]
    ret

/* Private RCX=token; RAX=slot, or zero. */
lookup:
    test rcx, rcx
    jz lookup_fail
    lea rax, [rip+table]
    mov edx, 64
lookup_scan:
    cmp [rax+40], rcx
    je lookup_done
    add rax, 64
    dec edx
    jne lookup_scan
lookup_fail:
    xor eax, eax
lookup_done:
    ret

/* SysV int thread_wait(token, milliseconds), returns -1 if invalid. */
.globl thread_wait
thread_wait:
    sub rsp, 152
    mov [rsp+112], rdi
    mov [rsp+120], rsi
    call fake_id
    cmp eax, dword ptr [rip+owner]
    jne wait_fail
    mov rcx, [rsp+112]
    call lookup
    test rax, rax
    jz wait_fail
    mov rcx, [rax+48]
    mov rdx, [rsp+120]
    call fake_wait
    test eax, eax
    jz wait_ready
    cmp eax, 258
    jne wait_fail
    xor eax, eax
    jmp wait_done
wait_ready:
    mov eax, 1
    jmp wait_done
wait_fail:
    mov eax, -1
wait_done:
    add rsp, 152
    ret

/* Private RCX=slot, XMM0=raw result, only after wait + close. */
join_slot:
    sub rsp, 120
    mov [rsp+112], rcx
    mov rcx, [rcx+48]
    mov edx, -1
    call fake_wait
    test eax, eax
    jne join_abort
    mov rcx, [rsp+112]
    mov rcx, [rcx+48]
    call fake_close
    test eax, eax
    jz join_abort
    mov rcx, [rsp+112]
    movsd xmm0, [rcx+32]
    mov qword ptr [rcx+40], 0
    mov qword ptr [rcx+48], 0
    dec qword ptr [rip+live]
    add rsp, 120
    ret
join_abort:
    ud2

/* SysV int thread_join(token, uint64_t *result), returns success flag. */
.globl thread_join
thread_join:
    sub rsp, 152
    mov [rsp+112], rdi
    mov [rsp+120], rsi
    call fake_id
    cmp eax, dword ptr [rip+owner]
    jne join_fail
    mov rcx, [rsp+112]
    call lookup
    test rax, rax
    jz join_fail
    mov rcx, rax
    call join_slot
    mov rcx, [rsp+120]
    movsd [rcx], xmm0
    mov eax, 1
    jmp join_done
join_fail:
    xor eax, eax
join_done:
    add rsp, 152
    ret

.globl thread_count
thread_count:
    mov rax, [rip+live]
    ret

/* SysV uint64_t thread_join_all(): owner only. */
.globl thread_join_all
thread_join_all:
    sub rsp, 152
    call fake_id
    cmp eax, dword ptr [rip+owner]
    jne all_fail
    lea rax, [rip+table]
    mov [rsp+112], rax
    mov qword ptr [rsp+120], 64
    mov qword ptr [rsp+128], 0
all_next:
    mov rcx, [rsp+112]
    cmp qword ptr [rcx+40], 0
    je all_skip
    call join_slot
    inc qword ptr [rsp+128]
all_skip:
    add qword ptr [rsp+112], 64
    dec qword ptr [rsp+120]
    jne all_next
    mov rax, [rsp+128]
    add rsp, 152
    ret
all_fail:
    mov rax, -1
    add rsp, 152
    ret


/* Worker error path uses only Win32-style APIs. The fixture's child
   process actually exits with status 2 after writing the diagnostic. */
.globl thread_fatal_probe
thread_fatal_probe:
    sub rsp, 120
    mov ecx, -11
    call fake_stdhandle
    mov rcx, rax
    lea rdx, [rip+message]
    mov r8d, OFFSET FLAT:message_end-message
    lea r9, [rsp+96]
    mov qword ptr [rsp+32], 0
    call fake_write
    mov ecx, 2
    call fake_exit
    ud2

.section .rodata
message: .ascii "STL runtime error: probe\r\n"
message_end:

.bss
.align 16
owner: .zero 8
sequence: .zero 8
live: .zero 8
.zero 8
table: .zero 4096

.section .note.GNU-stack,"",@progbits

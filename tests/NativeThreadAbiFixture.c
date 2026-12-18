/* Test Win64 CreateThread/WaitForSingleObject/CloseHandle calling sequences
   against actual Linux pthreads. Not a Windows or STL compilation test. */
#define _POSIX_C_SOURCE 200809L
#include <assert.h>
#include <errno.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
#include <string.h>
#include <unistd.h>
#include <sys/wait.h>

#define WINABI __attribute__((ms_abi))
typedef uint32_t (WINABI *entry_fn)(void *);

struct handle {
    pthread_t tid;
    pthread_mutex_t mutex;
    pthread_cond_t cond;
    int done;
    entry_fn entry;
    void *context;
};

static _Atomic unsigned next_id;
static _Thread_local unsigned own_id;
static _Atomic unsigned open_handles;

uint32_t WINABI fake_id(void) {
    if (!own_id) own_id = atomic_fetch_add(&next_id, 1) + 1;
    return own_id;
}

static void *runner(void *data) {
    struct handle *h = data;
    assert(h->entry(h->context) == 0);
    assert(!pthread_mutex_lock(&h->mutex));
    h->done = 1;
    assert(!pthread_cond_broadcast(&h->cond));
    assert(!pthread_mutex_unlock(&h->mutex));
    return NULL;
}

/* Exact six-argument Win64 ABI. The asm must pass two stack arguments. */
uintptr_t WINABI fake_create(void *attributes, size_t stack, entry_fn entry,
                             void *context, uint32_t flags, uint32_t *id) {
    assert(!attributes && !stack && !flags && !id && entry && context);
    assert((uintptr_t)context % 16 == 0);
    struct handle *h = calloc(1, sizeof(*h));
    assert(h);
    assert(!pthread_mutex_init(&h->mutex, NULL));
    assert(!pthread_cond_init(&h->cond, NULL));
    h->entry = entry;
    h->context = context;
    assert(!pthread_create(&h->tid, NULL, runner, h));
    atomic_fetch_add(&open_handles, 1);
    return (uintptr_t)h;
}

uint32_t WINABI fake_wait(struct handle *h, uint32_t ms) {
    assert(h);
    assert(!pthread_mutex_lock(&h->mutex));
    if (!h->done && ms == UINT32_MAX) {
        while (!h->done) assert(!pthread_cond_wait(&h->cond, &h->mutex));
    } else if (!h->done && ms) {
        struct timespec until;
        assert(!clock_gettime(CLOCK_REALTIME, &until));
        until.tv_sec += ms / 1000;
        until.tv_nsec += (ms % 1000) * 1000000L;
        if (until.tv_nsec >= 1000000000L) {
            until.tv_sec++;
            until.tv_nsec -= 1000000000L;
        }
        while (!h->done) {
            int result = pthread_cond_timedwait(&h->cond, &h->mutex, &until);
            if (result == ETIMEDOUT) break;
            assert(!result);
        }
    }
    uint32_t status = h->done ? 0 : 258;
    assert(!pthread_mutex_unlock(&h->mutex));
    return status;
}

int WINABI fake_close(struct handle *h) {
    assert(!pthread_join(h->tid, NULL));
    assert(h->done);
    assert(!pthread_cond_destroy(&h->cond));
    assert(!pthread_mutex_destroy(&h->mutex));
    free(h);
    atomic_fetch_sub(&open_handles, 1);
    return 1;
}

uintptr_t WINABI fake_stdhandle(uint32_t code) {
    assert(code == (uint32_t)-11);
    return (uintptr_t)STDOUT_FILENO;
}

int WINABI fake_write(uintptr_t handle, const void *data, uint32_t bytes,
                      uint32_t *written, void *overlapped) {
    assert(handle == STDOUT_FILENO && data && written && !overlapped);
    ssize_t count = write((int)handle, data, bytes);
    assert(count == bytes);
    *written = (uint32_t)count;
    return 1;
}

void WINABI fake_exit(uint32_t status) {
    _exit((int)status);
}

extern void thread_fatal_probe(void);
extern void thread_init(void);
extern uint64_t thread_start(const uint64_t args[4]);
extern int thread_wait(uint64_t token, uint32_t milliseconds);
extern int thread_join(uint64_t token, uint64_t *result);
extern uint64_t thread_count(void), thread_join_all(void);

static _Atomic uint64_t words[2];

struct outsider_args { uint64_t token; uint64_t *args; };
static void *outsider(void *arg) {
    struct outsider_args *a = arg;
    uint64_t ignored;
    assert(!thread_start(a->args));
    assert(thread_wait(a->token, 0) == -1);
    assert(!thread_join(a->token, &ignored));
    assert(thread_join_all() == UINT64_MAX);
    return NULL;
}

int main(void) {
    thread_init();
    assert(thread_count() == 0);
    uint64_t token[64], result, previous = 0;
    uint64_t a[4] = {(uintptr_t)words, 10000, 2, UINT64_MAX};
    uint64_t b[4] = {(uintptr_t)words, 10000, 3, UINT64_C(0x8000000000000000)};
    token[0] = thread_start(a);
    token[1] = thread_start(b);
    assert(token[0] && token[1] > token[0]);
    assert(thread_count() == 2);
    assert(thread_wait(token[0], 0) == 0);
    assert(thread_wait(token[1], 1) == 0);

    /* Registry lifecycle may not be invoked from another thread. */
    struct outsider_args other = {token[0], a};
    pthread_t outside;
    assert(!pthread_create(&outside, NULL, outsider, &other));
    assert(!pthread_join(outside, NULL));
    assert(thread_count() == 2);

    atomic_store(&words[0], 1);
    assert(thread_wait(token[0], UINT32_MAX) == 1);
    assert(thread_wait(token[0], 0) == 1);
    assert(thread_join(token[0], &result) && result == a[3]);
    assert(thread_join(token[1], &result) && result == b[3]);
    assert(atomic_load(&words[1]) == 50000);
    assert(thread_count() == 0 && atomic_load(&open_handles) == 0);
    assert(!thread_join(token[0], &result));
    assert(thread_wait(token[1], 0) == -1);
    assert(thread_wait(0, 0) == -1);
    previous = token[1];

    /* Completed workers remain live until joined. Reuse all slots repeatedly,
       proving identity, capacity, close-once and monotonic tokens. */
    a[1] = 0;
    for (unsigned batch = 0; batch < 8; ++batch) {
        uint64_t stale = previous;
        for (unsigned i = 0; i < 64; ++i) {
            a[3] = UINT64_MAX - (batch * 64 + i);
            token[i] = thread_start(a);
            assert(token[i] > previous);
            previous = token[i];
        }
        assert(thread_count() == 64 && atomic_load(&open_handles) == 64);
        assert(!thread_start(a));
        assert(thread_wait(stale, 0) == -1);
        /* Join out of allocation order; verify full payloads. */
        for (unsigned i = 64; i > 32; --i) {
            assert(thread_join(token[i-1], &result));
            assert(result == UINT64_MAX - (batch * 64 + i-1));
        }
        assert(thread_count() == 32);
        assert(thread_join_all() == 32);
        assert(thread_count() == 0 && atomic_load(&open_handles) == 0);
        assert(thread_join_all() == 0);
    }
    int fd[2], status;
    assert(!pipe(fd));
    pid_t child = fork();
    assert(child >= 0);
    if (!child) {
        close(fd[0]);
        assert(dup2(fd[1], STDOUT_FILENO) == STDOUT_FILENO);
        close(fd[1]);
        thread_fatal_probe();
        _exit(99);
    }
    close(fd[1]);
    char message[128] = {0};
    size_t used = 0;
    for (;;) {
        assert(used < sizeof(message) - 1);
        ssize_t n = read(fd[0], message+used, sizeof(message)-used-1);
        assert(n >= 0);
        if (!n) break;
        used += (size_t)n;
    }
    close(fd[0]);
    assert(waitpid(child, &status, 0) == child);
    assert(WIFEXITED(status) && WEXITSTATUS(status) == 2);
    assert(!strcmp(message, "STL runtime error: probe\r\n"));
    puts("PASS 514 real worker lifecycles, 20000 atomic adds, wait/identity/owner/limit checks and Win64 failure-call ABI");
    return 0;
}

/* Host-side Win64 ABI shims; no STL compiler or Windows OS is involved. */
#define _GNU_SOURCE
#include <assert.h>
#include <errno.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>

#define ABI __attribute__((ms_abi))
typedef struct {
    pthread_mutex_t mutex;
    pthread_cond_t wake;
    int kind, count, max, manual;
} object;

extern uint64_t sync_create(uint64_t, uint64_t, uint64_t);
extern int sync_wait(uint64_t, uint64_t);
extern int sync_signal(uint64_t, uint64_t);
extern int64_t sync_release(uint64_t, uint64_t);
extern int sync_close(uint64_t);
extern uint64_t sync_count(void);
extern uint64_t sync_clock(void);

static object *make(int kind, int count, int max, int manual) {
    object *o = calloc(1, sizeof(*o));
    assert(o);
    o->kind=kind; o->count=count; o->max=max; o->manual=manual;
    pthread_mutexattr_t attr;
    assert(!pthread_mutexattr_init(&attr));
    if (kind==3) {
        assert(!pthread_mutexattr_settype(&attr,PTHREAD_MUTEX_RECURSIVE));
        assert(!pthread_mutexattr_setrobust(&attr,PTHREAD_MUTEX_ROBUST));
    }
    assert(!pthread_mutex_init(&o->mutex,&attr));
    assert(!pthread_mutexattr_destroy(&attr));
    assert(!pthread_cond_init(&o->wake,NULL));
    return o;
}
ABI object *fake_event(void *a, int manual, int initial, void *name) {
    assert(!a && !name && (manual==0 || manual==1) && (initial==0 || initial==1));
    return make(1,initial,1,manual);
}
ABI object *fake_sem(void *a, int initial, int max, void *name) {
    assert(!a && !name && initial>=0 && max>0 && initial<=max);
    return make(2,initial,max,0);
}
ABI object *fake_mutex(void *a, int initial, void *name) {
    assert(!a && !name && !initial);
    return make(3,0,0,0);
}
static struct timespec deadline(uint32_t ms) {
    struct timespec t;
    assert(!clock_gettime(CLOCK_REALTIME,&t));
    t.tv_sec += ms/1000;
    t.tv_nsec += (long)(ms%1000)*1000000;
    if (t.tv_nsec>=1000000000) { t.tv_nsec-=1000000000; ++t.tv_sec; }
    return t;
}
ABI int fake_wait(object *o, uint32_t ms) {
    struct timespec until = deadline(ms);
    if (o->kind==3) {
        int e = ms==0 ? pthread_mutex_trylock(&o->mutex) :
                ms==UINT32_MAX ? pthread_mutex_lock(&o->mutex) :
                pthread_mutex_timedlock(&o->mutex,&until);
        if (e==EOWNERDEAD) { assert(!pthread_mutex_consistent(&o->mutex)); return 128; }
        if (e==EBUSY || e==ETIMEDOUT) return 258;
        return e ? -1 : 0;
    }
    assert(!pthread_mutex_lock(&o->mutex));
    int r=0;
    while (!o->count) {
        if (!ms) { r=258; break; }
        int e=ms==UINT32_MAX ? pthread_cond_wait(&o->wake,&o->mutex) :
            pthread_cond_timedwait(&o->wake,&o->mutex,&until);
        if (e==ETIMEDOUT) { r=258; break; }
        assert(!e);
    }
    if (!r && !o->manual) --o->count;
    assert(!pthread_mutex_unlock(&o->mutex));
    return r;
}
ABI int fake_set(object *o) {
    assert(o->kind==1);
    assert(!pthread_mutex_lock(&o->mutex));
    o->count=1;
    assert(!pthread_cond_broadcast(&o->wake));
    assert(!pthread_mutex_unlock(&o->mutex));
    return 1;
}
ABI int fake_reset(object *o) {
    assert(o->kind==1);
    assert(!pthread_mutex_lock(&o->mutex));
    o->count=0;
    assert(!pthread_mutex_unlock(&o->mutex));
    return 1;
}
ABI int fake_unlock(object *o) {
    assert(o->kind==3);
    return !pthread_mutex_unlock(&o->mutex);
}
ABI int fake_release(object *o,int amount,int32_t *previous) {
    assert(o->kind==2 && amount>0);
    assert(!pthread_mutex_lock(&o->mutex));
    int ok=amount<=o->max-o->count;
    if (ok) {
        *previous=o->count;
        o->count+=amount;
        assert(!pthread_cond_broadcast(&o->wake));
    }
    assert(!pthread_mutex_unlock(&o->mutex));
    return ok;
}
ABI int fake_close(object *o) {
    assert(!pthread_mutex_destroy(&o->mutex));
    assert(!pthread_cond_destroy(&o->wake));
    free(o);
    return 1;
}
ABI int fake_clock(uint64_t *out) {
    *out=UINT64_C(0x7123456789abcdef); /* beyond binary64 exact range */
    return 1;
}
static uint64_t gate, lock, permits;
static unsigned counter;
static void *worker(void *unused) {
    (void)unused;
    assert(sync_wait(gate,UINT32_MAX)==1);
    assert(sync_wait(permits,UINT32_MAX)==1);
    for (int i=0;i<2000;i++) {
        assert(sync_wait(lock,UINT32_MAX)==1);
        ++counter;
        assert(sync_signal(lock,3)==1);
    }
    assert(sync_release(permits,1)>=0);
    return NULL;
}
static void *abandon(void *unused) {
    (void)unused;
    assert(sync_wait(lock,UINT32_MAX)==1);
    return NULL;
}
static void *wrong_owner(void *unused) {
    (void)unused;
    assert(sync_signal(lock,3)==0);
    assert(sync_wait(lock,0)==0);
    return NULL;
}
int main(void) {
    assert(sync_count()==0 && sync_wait(1,0)==-1);
    assert(sync_clock()==UINT64_C(0x7123456789abcdef));
    uint64_t e=sync_create(1,0,1);
    assert(e>>63 && sync_wait(e,0)==1 && sync_wait(e,1)==0);
    assert(sync_signal(e,1) && sync_signal(e,1));
    assert(sync_wait(e,0)==1 && sync_wait(e,0)==0);
    assert(!sync_signal(e,3) && sync_release(e,1)==-1);
    assert(sync_close(e) && !sync_close(e) && sync_wait(e,0)==-1);
    assert(sync_create(2,2,1)==0 && sync_create(2,0,0)==0);
    assert(sync_create(2,0,UINT64_C(2147483648))==0);
    uint64_t s=sync_create(2,1,3);
    assert(s>e && sync_release(s,3)==-1 && sync_release(s,0)==-1);
    assert(sync_release(s,2)==1 && sync_wait(s,0)==1 && sync_wait(s,0)==1);
    assert(sync_wait(s,0)==1 && sync_wait(s,2)==0 && sync_close(s));
    gate=sync_create(1,1,0);
    lock=sync_create(3,0,0);
    permits=sync_create(2,0,2);
    assert(!sync_signal(lock,3));
    assert(sync_wait(lock,0)==1 && sync_wait(lock,0)==1);
    pthread_t t[4];
    assert(!pthread_create(&t[0],NULL,wrong_owner,NULL));
    assert(!pthread_join(t[0],NULL));
    assert(sync_signal(lock,3) && sync_signal(lock,3));
    for (int i=0;i<4;i++) assert(!pthread_create(&t[i],NULL,worker,NULL));
    assert(sync_wait(gate,0)==0 && sync_signal(gate,1));
    assert(sync_release(permits,2)==0);
    for (int i=0;i<4;i++) assert(!pthread_join(t[i],NULL));
    assert(counter==8000 && sync_wait(gate,0)==1 && sync_wait(gate,0)==1);
    assert(sync_signal(gate,2) && sync_wait(gate,0)==0);
    assert(!pthread_create(&t[0],NULL,abandon,NULL) && !pthread_join(t[0],NULL));
    assert(sync_wait(lock,0)==2 && sync_signal(lock,3));
    assert(sync_close(gate) && sync_close(lock) && sync_close(permits));
    uint64_t slots[64], last=permits;
    for (int i=0;i<64;i++) {
        slots[i]=sync_create(1,1,1);
        assert(slots[i]>last);
        last=slots[i];
    }
    assert(sync_count()==64 && sync_create(1,0,0)==0);
    for (int i=0;i<64;i++) {
        assert(sync_close(slots[i]));
        assert(sync_wait(slots[i],0)==-1);
        uint64_t replacement=sync_create(1,1,0);
        assert(replacement>last && sync_wait(replacement,0)==0);
        last=replacement;
        assert(sync_close(replacement));
    }
    assert(sync_count()==0);
    puts("PASS sync ABI mirror: exact clock, event modes, semaphore bounds, recursive/abandoned mutex, 8000 guarded increments, 64 slots and stale tokens");
    return 0;
}

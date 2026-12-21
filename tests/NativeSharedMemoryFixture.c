/* Run the generated dispatch bytes using mock Windows imports on Linux. */
#define _GNU_SOURCE
#include <assert.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/mman.h>
#include "../native/runtime/shared_memory.c"

typedef unsigned (WIN *Dispatch)(Shared*,unsigned,uint64_t*);
static Dispatch run;
static pthread_mutex_t mutex=PTHREAD_MUTEX_INITIALIZER;
static Shared world;
static unsigned live,fail_alloc,fail_free;
static void WIN enter(void *p) { assert(p==&world.srw && !pthread_mutex_lock(&mutex)); }
static void WIN leave(void *p) { assert(p==&world.srw && !pthread_mutex_unlock(&mutex)); }
static void *WIN reserve(void *p,size_t n,uint32_t mode,uint32_t prot) {
    assert(!p && n>16 && n<=16+MAX_SIZE && mode==0x3000 && prot==4);
    if(fail_alloc) return NULL;
    live++; return calloc(1,n);
}
static int WIN release(void *p,size_t n,uint32_t mode) {
    assert(p && !n && mode==0x8000 && live);
    if(fail_free) return 0;
    live--; free(p); return 1;
}
static uint64_t invoke(unsigned status,unsigned op,uint64_t *args) {
    assert(run(&world,op,args)==status);
    return args[0];
}
#define D(op,...) invoke(0,op,(uint64_t[5]){__VA_ARGS__})
#define FAIL(status,op,...) ((void)invoke(status,op,(uint64_t[5]){__VA_ARGS__}))
static void check(void) {
    assert(!D(1,0) && !D(1,MAX_SIZE+1));
    fail_alloc=1; assert(!D(1,1)); fail_alloc=0;
    uint64_t h=D(1,48);
    assert(h && (h>>60)==11 && D(2,0)==1 && D(3,0)==48 && D(4,0)==1);
    assert(!D(5,0) && !D(5,h^(1ULL<<60)) && !D(8,0));
    assert(!D(10,h,0,0) && !D(10,h,UINT64_MAX,1) && !D(10,h,1,UINT64_MAX));
    assert(D(12,h,48,0) && !D(12,h,48,1));
    for(unsigned j=0;j<4;j++) {
        unsigned n=1u<<j;
        uint64_t max=UINT64_MAX>>(64-8*n);
        D(13,h,0,0,48);
        assert(D(32+j,h,1)==0);
        assert(D(36+j,h,1,max)==max && D(32+j,h,1)==max);
        assert(D(48+j,h,1,1)==max && !D(32+j,h,1));
        assert(!D(52+j,h,1,1) && D(32+j,h,1)==max);
        assert(D(56+j,h,1,3)==max && D(60+j,h,1,4)==3);
        assert(D(64+j,h,1,6)==7 && D(40+j,h,1,42)==1);
        assert(D(44+j,h,1,5,7)==42 && D(32+j,h,1)==42);
        assert(D(44+j,h,1,42,7)==42 && D(32+j,h,1)==7);
        assert(D(36+j,h,48-n,5)==5);
        FAIL(2,36+j,h,49-n,4); FAIL(2,32+j,h,UINT64_MAX);
        assert(D(32+j,h,48-n)==5);
    }
    uint64_t a=D(10,h,8,16),b=D(10,a,1,8),r=D(9,b);
    assert(D(7,h)==4 && D(6,r)==8 && D(4,0)==4);
    assert(D(13,a,0,123,16)==16 && D(32,h,9)==123);
    D(39,b,0,0x0807060504030201ULL);
    assert(D(32,h,9)==1 && D(32,h,16)==8);
    uint64_t copy=D(11,b);
    assert(D(3,0)==56 && D(7,copy)==1 && D(6,copy)==8);
    assert(D(14,a,2,b,0,8)==8 && D(32,a,9)==8 && D(32,b,1)==1);
    assert(D(14,b,0,a,2,8)==8 && D(35,b,0)==D(35,copy,0));
    FAIL(2,14,a,0,b,0,9); FAIL(2,13,b,7,3,2); FAIL(1,14,a,0,0,0,1);
    assert(D(8,h) && !D(8,h) && !D(9,h) && !D(5,h));
    uint64_t next=D(9,r);
    assert(next!=h && (next&255)==(h&255) && !D(5,h));
    FAIL(1,32,h,0);
    D(8,a); D(8,b); D(8,r);
    assert(D(7,next)==1 && D(35,next,0)==D(35,copy,0));
    D(13,next,0,0,8); assert(D(32,copy,0)==1);
    fail_free=1; FAIL(3,8,next); assert(D(5,next) && D(7,next)==1);
    fail_free=0; D(8,next);
    for(unsigned i=1;i<LIMIT;i++) assert(D(9,copy));
    assert(!D(9,copy) && !D(1,1) && D(4,0)==LIMIT);
    D(0,0);
    assert(!live && !D(2,0) && !D(3,0) && !D(4,0));
}

static void *add(void *arg) {
    uint64_t h=*(uint64_t*)arg;
    for(unsigned i=0;i<10000;i++) {
        uint64_t t=D(9,h);
        assert(t && D(51,t,0,1)<80000 && D(8,t));
        assert(!D(5,t));
    }
    assert(D(8,h)); return NULL;
}
int main(int argc,char **argv) {
    assert(argc==2);
    FILE *f=fopen(argv[1],"rb"); assert(f);
    assert(!fseek(f,0,SEEK_END)); long n=ftell(f); assert(n>0); rewind(f);
    void *code=mmap(NULL,n,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);
    assert(code!=MAP_FAILED && fread(code,1,n,f)==(size_t)n); fclose(f);
    assert(!mprotect(code,n,PROT_READ|PROT_EXEC)); run=(Dispatch)code;
    world=(Shared){.alloc=reserve,.release=release,.lock=enter,.unlock=leave};
    check();
    pthread_t threads[8]; uint64_t ids[8],h=D(1,8),observer=D(9,h);
    for(int i=0;i<8;i++) {
        ids[i]=D(9,h);
        assert(!pthread_create(&threads[i],NULL,add,&ids[i]));
    }
    assert(D(8,h));
    for(int i=0;i<8;i++) assert(!pthread_join(threads[i],NULL));
    assert(D(35,observer,0)==80000 && D(7,observer)==1 && D(8,observer) && !live);
    world.sequence=LAST-1;
    h=D(1,8); assert(h && !D(9,h) && D(8,h) && !D(1,8));
    assert(!munmap(code,n));
    puts("PASS all 50 shared operations, overlap, stale handles, bounds, failures, 80000 concurrent updates, last release");
}

/* Execute checked-in Win64 machine code with per-thread mock Heap APIs.
 * The mock always moves successful reallocations, including shrinks. */
#define _GNU_SOURCE
#include <assert.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include "../native/runtime/worker_memory.c"

typedef uint64_t (WIN *Dispatch)(Worker*,uint64_t,uint64_t,uint64_t,uint64_t);
static Dispatch run;
typedef struct { void *blocks[8]; size_t sizes[8]; } Heap;
static _Thread_local unsigned creates,destroys,live,fail_op;
static void *WIN create(uint32_t flags,size_t initial,size_t limit) {
    assert(!flags && !initial && !limit);
    if(fail_op==1) return NULL;
    creates++; return calloc(1,sizeof(Heap));
}
static void *WIN alloc(void *ctx,uint32_t flags,size_t size) {
    Heap *h=ctx;
    assert(flags==8 && size>16 && size<=MAX_BYTES+16);
    if(fail_op==2) return NULL;
    unsigned i=0;
    while(i<8 && h->blocks[i]) i++;
    assert(i<8); live++;
    h->sizes[i]=size;
    return h->blocks[i]=calloc(1,size);
}
static int WIN release(void *ctx,uint32_t flags,void *p) {
    Heap *h=ctx;
    assert(!flags && p);
    if(fail_op==4) return 0;
    for(unsigned i=0;i<8;i++) if(h->blocks[i]==p) {
        free(p); h->blocks[i]=NULL; live--; return 1;
    }
    abort();
}
static void *WIN resize(void *ctx,uint32_t flags,void *p,size_t n) {
    Heap *h=ctx;
    if(fail_op==3) return NULL;
    for(unsigned i=0;i<8;i++) if(h->blocks[i]==p) {
        void *q=alloc(ctx,flags,n);
        memcpy(q,p,h->sizes[i]<n?h->sizes[i]:n);
        assert(release(ctx,0,p)); return q;
    }
    abort();
}
static int WIN destroy(void *ctx) {
    Heap *h=ctx;
    if(fail_op==5) return 0;
    for(unsigned i=0;i<8;i++) if(h->blocks[i]) assert(release(h,0,h->blocks[i]));
    free(h); destroys++; return 1;
}
static Worker fresh(void) {
    return (Worker){.create=create,.alloc=alloc,.resize=resize,.release=release,.destroy=destroy};
}
#define D(op,a,b,n) run(&w,op,a,b,n)
#define BAD(op,a,b,n,code) assert(!D(op,a,b,n) && w.error==code)
static void test(void) {
    Worker w=fresh(),other=fresh();
    unsigned char network[65536]={0};
    w.network=(uintptr_t)network;
    uint64_t net=w.network;
    assert(D(7,net+2,0,0)==65536 && D(10,net+65535,1,0)==net+65535);
    BAD(10,net+65535,2,0,6);
    BAD(2,net,0,0,3); BAD(3,net,8,0,3);
    assert(!D(4,0,0,0) && !w.heap);
    BAD(1,0,0,0,1); BAD(1,MAX_BYTES+1,0,0,1);
    fail_op=1; BAD(1,16,0,0,2);
    fail_op=2; BAD(1,16,0,0,2); fail_op=0;
    uint64_t a=D(3,0,16,0), b=D(1,32,0,0);
    assert(a && b && D(4,0,0,0)==2 && D(5,0,0,0)==48);
    assert(D(6,a+4,0,0)==a && D(7,a+4,0,0)==16 && D(8,a+4,0,0)==12);
    assert(D(9,a+15,1,0) && !D(9,a+16,0,0) && !D(9,a,UINT64_MAX,0));
    assert(!run(&other,9,a,1,0) && !run(&other,2,a,0,0) && other.error==3);
    assert(D(11,a+1,3,12)==a+4 && D(12,a,3,4)==a+12);
    BAD(11,a,UINT64_MAX,1,6); BAD(11,a,0,0,6);
    BAD(12,a,UINT64_MAX,16,6); BAD(12,a,0,0,6);
    BAD(2,a+1,0,0,3); BAD(3,a+1,16,0,3);
    BAD(15,b,a,17,6); BAD(15,a,b,17,6); BAD(16,a,0,0,6);
    assert(D(18,a,42,16)==a && D(21,a,42,16)==16);
    assert(D(19,a,0,16)==UINT64_MAX && D(20,a,42,16)==15);
    assert(D(15,net,a,16)==net && network[15]==42);
    unsigned char *p=(unsigned char*)(uintptr_t)a;
    for(int i=0;i<16;i++) p[i]=i;
    assert(D(15,a+1,a,15)==a+1 && p[15]==14 && p[1]==0);
    assert(D(15,a,a+1,15)==a && p[0]==0 && p[14]==14);
    uint64_t copy=D(13,a,16,0);
    assert(copy && D(17,a,copy,16)==1 && D(16,a,copy,16)==0);
    assert(D(14,copy,16,0)==copy && D(16,a,copy,16)==UINT64_MAX);
    assert(D(16,copy,a,16)==1 && D(17,copy,a,16)==0);
    fail_op=3; BAD(3,a,40,0,2); assert(D(7,a,0,0)==16);
    fail_op=0;
    uint64_t moved=D(3,a,40,0);
    assert(moved && moved!=a && D(5,0,0,0)==88 && !D(9,a,1,0));
    assert(D(21,moved+16,0,24)==24 && D(19,moved,4,16)==4);
    moved=D(3,moved,8,0);
    assert(moved && D(7,moved,0,0)==8 && D(19,moved,7,8)==7);
    fail_op=4; BAD(2,b,0,0,4); assert(D(7,b,0,0)==32);
    fail_op=0; assert(!D(2,b,0,0) && !w.error); BAD(2,b,0,0,3);
    assert(!D(2,0,0,0) && !w.error && D(4,0,0,0)==2);
    fail_op=5; BAD(0,0,0,0,4); fail_op=0;
    assert(!D(0,0,0,0) && !w.error && !live && !w.count && !w.bytes);
    assert(!D(0,0,0,0) && creates==destroys);
}
static void *exercise(void *unused) {
    (void)unused;
    for(int i=0;i<1000;i++) test();
    return NULL;
}
int main(int argc,char **argv) {
    assert(argc==2);
    FILE *f=fopen(argv[1],"rb"); assert(f);
    assert(!fseek(f,0,SEEK_END)); long n=ftell(f); assert(n>0); rewind(f);
    void *code=mmap(NULL,n,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);
    assert(code!=MAP_FAILED && fread(code,1,n,f)==(size_t)n); fclose(f);
    assert(!mprotect(code,n,PROT_READ|PROT_EXEC)); run=(Dispatch)code;
    pthread_t workers[8];
    for(int i=0;i<8;i++) assert(!pthread_create(&workers[i],NULL,exercise,NULL));
    for(int i=0;i<8;i++) assert(!pthread_join(workers[i],NULL));
    assert(!munmap(code,n));
    puts("PASS 8000 private worker heaps, all operations, bounds, overlap, failures, borrowing and cleanup");
}

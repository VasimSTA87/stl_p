/* Native threadStart manual memory. A stack-owned context per invocation,
 * lazy private Win32 heap, no global variables, CRT or collector calls. */
#include <stdint.h>
#include <stddef.h>
#define WIN __attribute__((ms_abi))
#define ENTRY __attribute__((ms_abi, used, section(".text.stl_entry")))
#define MAX_BYTES (64u * 1024u * 1024u)
#define ZERO_MEMORY 8u
typedef struct Block { struct Block *next; uint64_t size; } Block;
typedef struct {
    void *(WIN *create)(uint32_t,size_t,size_t);
    void *(WIN *alloc)(void*,uint32_t,size_t);
    void *(WIN *resize)(void*,uint32_t,void*,size_t);
    int (WIN *release)(void*,uint32_t,void*);
    int (WIN *destroy)(void*);
    void *heap;
    Block *head;
    uint64_t bytes,count,network,error;
} Worker;
_Static_assert(sizeof(Block)==16 && sizeof(Worker)==88 && offsetof(Worker,error)==80,"worker ABI");

static uint64_t fail(Worker *w,unsigned code) { w->error=code; return 0; }
static uint64_t base(Block *p) { return (uintptr_t)(p+1); }
static uint64_t allocate(Worker *w,uint64_t size) {
    if(!size || size>MAX_BYTES) return fail(w,1);
    if(!w->heap) w->heap=w->create(0,0,0);
    if(!w->heap) return fail(w,2);
    Block *p=w->alloc(w->heap,ZERO_MEMORY,sizeof(Block)+size);
    if(!p) return fail(w,2);
    p->size=size; p->next=w->head; w->head=p;
    w->bytes+=size; w->count++;
    return base(p);
}
static uint64_t change(Worker *w,uint64_t address,uint64_t size,int resize) {
    if(!address) return resize?allocate(w,size):0;
    Block **link=&w->head;
    while(*link && base(*link)!=address) link=&(*link)->next;
    if(!*link) return fail(w,3);
    Block *p=*link,*next=p->next;
    uint64_t old=p->size;
    if(resize) {
        if(!size || size>MAX_BYTES) return fail(w,1);
        Block *q=w->resize(w->heap,ZERO_MEMORY,p,sizeof(Block)+size);
        if(!q) return fail(w,2);
        q->size=size; *link=q; w->bytes=w->bytes-old+size;
        return base(q);
    }
    if(!w->release(w->heap,0,p)) return fail(w,4);
    *link=next; w->count--; w->bytes-=old; return 0;
}

/* The network buffer is borrowed. It never enters the owned list or stats. */
static uint64_t remaining(Worker *w,uint64_t addr,uint64_t *start) {
    if(w->network && addr-w->network<65536) {
        *start=w->network; return 65536-(addr-w->network);
    }
    for(Block *p=w->head;p;p=p->next) {
        uint64_t offset=addr-base(p);
        if(offset<p->size) { *start=base(p); return p->size-offset; }
    }
    *start=0; return 0;
}
static void move_bytes(unsigned char *dst,const unsigned char *src,uint64_t n) {
    if((uintptr_t)dst>(uintptr_t)src) {
        while(n) { n--; dst[n]=src[n]; }
    } else for(uint64_t i=0;i<n;i++) dst[i]=src[i];
}

/* RCX=context, RDX=operation, R8/R9/stack=arguments.
 * Status is separate because every possible uint64 result is usable. */
ENTRY uint64_t stl_worker_dispatch(Worker *w,uint64_t op,uint64_t a,uint64_t b,uint64_t n) {
    w->error=0;
    switch(op) {
    case 0:
        if(w->heap && !w->destroy(w->heap)) return fail(w,4);
        w->heap=0; w->head=0; w->bytes=w->count=0; return 0;
    case 1: return allocate(w,a);
    case 2: return change(w,a,0,0);
    case 3: return change(w,a,b,1);
    case 4: return w->count;
    case 5: return w->bytes;
    }
    uint64_t start,avail=remaining(w,a,&start);
    switch(op) {
    case 6: return start;
    case 7: return avail?avail+(a-start):0;
    case 8: return avail;
    case 9: return avail && b<=avail;
    }
    if(!avail) return fail(w,5);
    unsigned char *x=(unsigned char*)(uintptr_t)a;
    unsigned char *y=(unsigned char*)(uintptr_t)b;
    switch(op) {
    case 10: return b<=avail?a:fail(w,6);
    case 11: return n && b<avail && n<=avail-b?a+b:fail(w,6);
    case 12: return n && b<avail/n?a+b*n:fail(w,6);
    case 13: {
        if(!b || b>avail) return fail(w,6);
        uint64_t copy=allocate(w,b);
        if(copy) move_bytes((unsigned char*)(uintptr_t)copy,x,b);
        return copy;
    }
    case 14:
        if(b>avail) return fail(w,6);
        for(uint64_t i=0;i<b/2;i++) {
            unsigned char t=x[i]; x[i]=x[b-i-1]; x[b-i-1]=t;
        }
        return a;
    }
    if(n>avail) return fail(w,6);
    if(op>=15 && op<=17) {
        uint64_t other=remaining(w,b,&start);
        if(!other || n>other) return fail(w,6);
        if(op==15) { move_bytes(x,y,n); return a; }
        for(uint64_t i=0;i<n;i++) if(x[i]!=y[i])
            return op==17?0:x[i]<y[i]?UINT64_MAX:1;
        return op==17;
    }
    if(op==18) { for(uint64_t i=0;i<n;i++) x[i]=(unsigned char)b; return a; }
    if(op<19 || op>21) return fail(w,7);
    uint64_t result=op==21?0:UINT64_MAX;
    for(uint64_t i=0;i<n;i++) if(x[i]==b) {
        if(op==19) return i;
        if(op==20) result=i;
        else result++;
    }
    return result;
}

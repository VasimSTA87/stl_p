/* Shared, non-GC bytes for native STL. All table and payload accesses
 * are serialized. No pointer to a block or a table entry leaves the lock. */
#include <stdint.h>
#include <stddef.h>
#define WIN __attribute__((ms_abi))
#define ENTRY __attribute__((ms_abi,used,section(".text.stl_entry")))
#define LIMIT 256u
#define MAX_SIZE (64u*1024u*1024u)
#define TAG UINT64_C(0xb000000000000000)
#define LAST UINT64_C(0xfffffffffffff)

typedef struct {
    uint64_t size,refs;
    unsigned char data[];
} Block;
typedef struct {
    uint64_t token;
    Block *block;
    uint64_t offset,size;
} View;
typedef struct {
    void *(WIN *alloc)(void*,size_t,uint32_t,uint32_t);
    int (WIN *release)(void*,size_t,uint32_t);
    void (WIN *lock)(void*);
    void (WIN *unlock)(void*);
    uintptr_t srw;
    uint64_t sequence,blocks,bytes,handles;
    View views[LIMIT];
} Shared;
_Static_assert(sizeof(Shared)==8264 && offsetof(Shared,srw)==32,"shared memory ABI");

static View *lookup(Shared *w,uint64_t token) {
    View *v=&w->views[token&255];
    return token && v->token==token?v:0;
}
static View *vacant(Shared *w) {
    if(w->sequence==LAST) return 0;
    for(unsigned i=0;i<LIMIT;i++) if(!w->views[i].token) return &w->views[i];
    return 0;
}
static uint64_t publish(Shared *w,View *v,Block *p,uint64_t offset,uint64_t size) {
    v->block=p; v->offset=offset; v->size=size;
    p->refs++; w->handles++;
    return v->token=TAG|(++w->sequence<<8)|(uint64_t)(v-w->views);
}
static uint64_t create(Shared *w,uint64_t size,const unsigned char *src) {
    View *slot=vacant(w);
    if(!slot || !size || size>MAX_SIZE) return 0;
    Block *p=w->alloc(0,sizeof(Block)+size,0x3000,4);
    if(!p) return 0;
    p->size=size; p->refs=0;
    if(src) for(uint64_t i=0;i<size;i++) p->data[i]=src[i];
    w->blocks++; w->bytes+=size;
    return publish(w,slot,p,0,size);
}
static unsigned drop(Shared *w,View *v) {
    Block *p=v->block;
    if(p->refs==1) {
        uint64_t size=p->size;
        if(!w->release(p,0,0x8000)) return 3;
        w->blocks--; w->bytes-=size;
    } else p->refs--;
    v->block=0; v->token=v->offset=v->size=0; w->handles--;
    return 0;
}
static int fits(View *v,uint64_t at,uint64_t size) {
    return v && at<=v->size && size<=v->size-at;
}
static unsigned apply(Shared *w,unsigned op,uint64_t *a) {
    uint64_t id=a[0],at=a[1],value=a[2];
    a[0]=0;
    switch(op) {
    case 0: /* compiler-only shutdown after joining every user worker */
        for(unsigned i=0;i<LIMIT;i++)
            if(w->views[i].token && drop(w,&w->views[i])) return 3;
        return 0;
    case 1: a[0]=create(w,id,0); return 0;
    case 2: a[0]=w->blocks; return 0;
    case 3: a[0]=w->bytes; return 0;
    case 4: a[0]=w->handles; return 0;
    }
    View *v=lookup(w,id);
    if(!v) return op>=5 && op<=12?0:1;
    unsigned char *data=v->block->data+v->offset;
    switch(op) {
    case 5: a[0]=1; return 0;
    case 6: a[0]=v->size; return 0;
    case 7: a[0]=v->block->refs; return 0;
    case 8: a[0]=1; return drop(w,v);
    case 9: case 10: {
        if(op==9) { at=0; value=v->size; }
        if(!value || !fits(v,at,value)) return 0;
        View *slot=vacant(w);
        if(slot) a[0]=publish(w,slot,v->block,v->offset+at,value);
        return 0;
    }
    case 11: a[0]=create(w,v->size,data); return 0;
    case 12: a[0]=fits(v,at,value); return 0;
    case 13: /* fill(view,offset,byte,length) */
        if(!fits(v,at,a[3])) return 2;
        for(uint64_t i=0;i<a[3];i++) data[at+i]=(unsigned char)value;
        a[0]=a[3]; return 0;
    case 14: { /* copy(dst,offset,src,offset,length), including overlapping views */
        View *from=lookup(w,value);
        if(!from) return 1;
        uint64_t n=a[4];
        if(!fits(v,at,n) || !fits(from,a[3],n)) return 2;
        unsigned char *src=from->block->data+from->offset+a[3],*dst=data+at;
        if(v->block==from->block && dst>src) {
            while(n) { --n; dst[n]=src[n]; }
        } else for(uint64_t i=0;i<n;i++) dst[i]=src[i];
        a[0]=a[4]; return 0;
    }
    }
    if(op<32 || op>=68) return 4;
    unsigned bytes=1u<<((op-32)&3),kind=(op-32)/4;
    if(!fits(v,at,bytes)) return 2;
    uint64_t old=0;
    for(unsigned i=0;i<bytes;i++) old|=(uint64_t)data[at+i]<<(8*i);
    a[0]=old;
    switch(kind) {
    case 0: return 0;
    case 1: a[0]=value; break;
    case 2: break;
    case 3: if(old!=value) return 0; value=a[3]; break;
    case 4: value=old+value; break;
    case 5: value=old-value; break;
    case 6: value=old&value; break;
    case 7: value=old|value; break;
    case 8: value=old^value; break;
    }
    for(unsigned i=0;i<bytes;i++) data[at+i]=(unsigned char)(value>>(8*i));
    return 0;
}

/* RCX=runtime, EDX=operation, R8=five caller-owned words. Result in word 0.
 * Return status separately so UINT64_MAX is a regular value. */
ENTRY unsigned stl_shared_dispatch(Shared *w,unsigned op,uint64_t *a) {
    w->lock(&w->srw);
    unsigned status=apply(w,op,a);
    w->unlock(&w->srw);
    return status;
}

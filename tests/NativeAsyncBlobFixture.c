/* Execute the generated Win64 IOCP blob under Linux with a deterministic
 * completion-port provider. Asserts lifetime, layouts, and call ABI. */
#define _GNU_SOURCE
#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include "../native/runtime/net_async.c"

typedef uint64_t (WIN *Dispatch)(World*,uint32_t,uint64_t,uint64_t,uint64_t);
typedef struct { uint64_t h,key; int closed; } Handle;
typedef struct {
    uint64_t h,key;
    Overlapped *ov;
    Buf *buf;
    uint32_t *flags;
    unsigned ready,bytes,error;
} Request;
static Handle handles[128];
static Request requests[128];
static unsigned nh, nr, allocs, frees, closes, ports, port_closes;
static unsigned mode, cancel_race, alloc_fail, port_fail, close_no_packet;
static uint32_t error;
static void *const port=(void*)(uintptr_t)0x1234567800000010ULL;
static uint64_t word(const void *p) { return (uint64_t)(uintptr_t)p; }

static Handle *find_handle(uint64_t h) {
    for(unsigned i=0;i<nh;i++) if(handles[i].h==h && !handles[i].closed) return &handles[i];
    return 0;
}
static int WIN fake_peer(uint64_t h,void *address,int *n) {
    assert(address && *n==128);
    if(h==0xbad) { error=10057; return -1; }
    *n=16; return 0;
}
static void *WIN fake_port(uint64_t h,void *existing,uintptr_t key,uint32_t concurrency) {
    if(h==UINT64_MAX) {
        assert(!existing && !key && concurrency==1);
        if(port_fail) { error=5; return 0; }
        ports++; return port;
    }
    assert(existing==port && key && !concurrency && nh<128 && !find_handle(h));
    if(port_fail==2) { error=6; return 0; }
    handles[nh++]=(Handle){h,key,0};
    return port;
}
static int WIN fake_close_port(void *p) {
    assert(p==port && !nr);
    for(unsigned i=0;i<nh;i++) assert(handles[i].closed);
    port_closes++;
    return 1;
}
static void *WIN fake_alloc(void *p,size_t n,uint32_t allocation,uint32_t protect) {
    assert(!p && n>=sizeof(Operation) && n<=sizeof(Operation)+CAP && allocation==0x3000 && protect==4);
    if(alloc_fail) { error=8; return 0; }
    allocs++;
    return calloc(1,n);
}
static int WIN fake_free(void *p,size_t n,uint32_t type) {
    assert(p && !n && type==0x8000);
    for(unsigned i=0;i<nr;i++) assert(requests[i].ov!=p); /* no OS reference survives release */
    frees++; free(p); return 1;
}
static uint32_t WIN fake_error(void) { return error; }
static int WIN fake_wsa_error(void) { return (int)error; }
static void complete(Request *q,uint32_t bytes,uint32_t e) {
    assert(!q->ready && bytes<=q->buf->len);
    q->ready=1; q->bytes=bytes; q->error=e;
}
static Request *request_for(Overlapped *ov) {
    for(unsigned i=0;i<nr;i++) if(requests[i].ov==ov) return &requests[i];
    return 0;
}
static int begin(uint64_t h,Buf *buf,Overlapped *ov,uint32_t *flags) {
    Handle *s=find_handle(h);
    assert(s && buf && ov && !ov->internal && !ov->high && !ov->offset && !ov->offset_high && !ov->event);
    assert(buf->ptr==(unsigned char*)ov+offsetof(Operation,data));
    if(mode==2) { error=10054; return -1; }
    assert(nr<128);
    Request *q=&requests[nr++];
    *q=(Request){h,s->key,ov,buf,flags,0,0,0};
    if(mode==1) {
        complete(q,buf->len>3?3:buf->len,0);
        return 0; /* immediate success must still await packet */
    }
    error=IO_PENDING; return -1;
}
static int WIN fake_send(uint64_t h,Buf *buf,uint32_t n,uint32_t *bytes,uint32_t flags,Overlapped *ov,void *routine) {
    assert(n==1 && !bytes && !flags && !routine);
    return begin(h,buf,ov,0);
}
static int WIN fake_recv(uint64_t h,Buf *buf,uint32_t n,uint32_t *bytes,uint32_t *flags,Overlapped *ov,void *routine) {
    assert(n==1 && !bytes && flags && !*flags && !routine && buf->len);
    assert((uintptr_t)flags==(uintptr_t)ov+offsetof(Operation,flags));
    return begin(h,buf,ov,flags);
}
static int WIN fake_dequeue(void *p,uint32_t *bytes,uintptr_t *key,Overlapped **ov,uint32_t timeout) {
    assert(p==port && bytes && key && ov);
    (void)timeout;
    for(unsigned i=0;i<nr;i++) if(requests[i].ready) {
        Request q=requests[i]; *bytes=q.bytes; *key=q.key; *ov=q.ov;
        requests[i]=requests[--nr]; error=q.error;
        return !q.error;
    }
    *ov=0; error=WAIT_TIMEOUT; return 0;
}
static int WIN fake_cancel(uint64_t h,Overlapped *ov) {
    Request *q=request_for(ov); assert(q && q->h==h);
    if(cancel_race || q->ready) { error=1168; return 0; }
    complete(q,0,OP_ABORTED); return 1;
}
static int WIN fake_close_socket(uint64_t h) {
    Handle *s=find_handle(h);
    if(s) {
        s->closed=1;
        if(!close_no_packet)
            for(unsigned i=0;i<nr;i++) if(requests[i].h==h && !requests[i].ready) complete(&requests[i],0,OP_ABORTED);
    }
    closes++; return 0;
}
static World new_world(void) {
    World w={0};
    w.api=(Api){.create_port=fake_port,fake_dequeue,fake_cancel,fake_close_port,fake_error,fake_alloc,fake_free,
                fake_send,fake_recv,fake_peer,fake_close_socket,fake_wsa_error};
    return w;
}

/* Patch 29 extension calls, including the provider GUID and address layouts. */
static uint64_t next_h=800;
static unsigned post_failure, updates, frees_dns, jobs_closed, fail_context, refuse;
static int WIN post_job(void *p,uint32_t bytes,uintptr_t key,Overlapped *ov) {
    assert(p==port && !key && nr<128);
    if(post_failure) { error=8; return 0; }
    requests[nr++]=(Request){.ov=ov,.ready=1,.bytes=bytes};
    return 1;
}
static void *WIN launch(void *security,size_t stack,Worker fn,void *arg,uint32_t flags,void *id) {
    assert(!security && !stack && !flags && !id);
    assert(fn(arg)==0);
    return arg;
}
static uint32_t WIN join_job(void *h,uint32_t ms) { assert(h && ms==30000); return 0; }
static int WIN close_job(void *h) {
    if(h==port) return fake_close_port(h);
    assert(h); jobs_closed++; return 1;
}
static int WIN lookup(const uint16_t *name,void *service,Addr *hint,Addr **out) {
    static unsigned char ip[16]={2,0,0,0,127,0,0,1};
    static Addr a={.family=2,.address=ip,.len=16};
    if(hint->family==23) {
        static unsigned char addr[28]={23,0,1,2,[23]=1,[24]=42};
        static Addr six={.family=23,.address=addr,.len=28};
        *out=&six; return 0;
    }
    assert(!service && hint->family==2 && hint->type==1 && hint->protocol==6);
    if(*name=='!') return 11001;
    *out=&a; return 0;
}
static void WIN free_lookup(Addr *a) { assert(a); frees_dns++; }
static uint64_t WIN open_tcp(int af,int type,int proto,void *p,uint32_t g,uint32_t flags) {
    assert((af==2 || af==23) && ((type==1 && proto==6) || (type==2 && proto==17)) && !p && !g && flags==0x81); return ++next_h;
}
static int WIN bind_tcp(uint64_t h,void *a,int n) {
    unsigned char *ip=a;
    if(n==28) { assert(h && ip[0]==23 && !ip[1] && !ip[2] && !ip[3]); return 0; }
    assert(h && n==16 && ip[0]==2 && !ip[1] && !ip[2] && !ip[3]);
    assert(ip[4]==0 || (ip[4]==127 && ip[7]==1)); return 0;
}
static int WIN listen_tcp(uint64_t h,int n) { assert(h && n==4); return 0; }
static int WIN port_tcp(uint64_t h,void *a,int *n) {
    assert(h && (*n==16 || *n==28)); unsigned char *b=a; b[2]=0x12; b[3]=0x34;return 0;
}
static int WIN context_tcp(uint64_t h,int level,int opt,void *value,int len) {
    assert(h && level==65535);
    if(opt==0x700b) { assert(len==8 && value && find_handle(*(uint64_t*)value)); }
    else assert(opt==0x7010 && !len && !value);
    if(fail_context) { error=10022; return -1; }
    updates++; return 0;
}
static int WIN connect_ex(uint64_t h,void *a,int n,void *send,uint32_t size,uint32_t *out,Overlapped *ov) {
    const unsigned char addr[]={2,0,0x12,0x34,127,0,0,1};
    if(n==28) {
        unsigned char expected[28]={23,0,0x12,0x34,[23]=1,[24]=42};
        assert(!memcmp(a,expected,28));
    } else assert(n==16 && !memcmp(a,addr,8));
    assert(!send && !size && out && ov);
    if(refuse==2) { error=10061; return 0; }
    requests[nr++]=(Request){.h=h,.key=find_handle(h)->key,.ov=ov,.ready=1,.error=refuse?10061:0};
    return 1;
}
static int WIN accept_ex(uint64_t l,uint64_t h,void *a,uint32_t size,uint32_t local,uint32_t remote,uint32_t *out,Overlapped *ov) {
    assert(l!=h && a && !size && local==64 && remote==64 && out && ov);
    requests[nr++]=(Request){.h=l,.key=find_handle(l)->key,.ov=ov,.buf=&((Operation*)ov)->buf};
    error=997; return 0;
}
static int WIN extension(uint64_t h,uint32_t code,void *id,uint32_t n,void *fn,uint32_t size,uint32_t *used,void *ov,void *cb) {
    static const unsigned char cx[]={0xb9,7,0xa2,0x25,0xf3,0xdd,0x60,0x46,0x8e,0xe9,0x76,0xe5,0x8c,0x74,6,0x3e};
    static const unsigned char ax[]={0xf1,0x7d,0x36,0xb5,0xac,0xcb,0xcf,0x11,0x95,0xca,0,0x80,0x5f,0x48,0xa1,0x92};
    assert(find_handle(h) && code==0xc8000006 && n==16 && size==8 && !ov && !cb);
    if(!memcmp(id,cx,16)) *(ConnectFn*)fn=connect_ex;
    else { assert(!memcmp(id,ax,16)); *(AcceptFn*)fn=accept_ex; }
    *used=8; return 0;
}
static void test_jobs(Dispatch d) {
    World w=new_world();
    w.api.open_socket=open_tcp; w.api.bind_socket=bind_tcp; w.api.listen_socket=listen_tcp;
    w.api.local=port_tcp; w.api.setopt=context_tcp; w.api.ioctl=extension;
    w.api.thread=launch; w.api.join=join_job; w.api.post=post_job; w.api.close_handle=close_job;
    w.api.resolve=lookup; w.api.free_addr=free_lookup;
#define J(op,a,b,c) d(&w,op,a,b,c)
    uint16_t name[]={'x',0},bad[]={'!',0};
    uint64_t dns=J(19,word(name),0,0);
    assert(dns && J(25,dns,0,0)==FAIL && J(3,100,0,0)==dns);
    assert(J(25,dns,0,0)==0x7f000001 && J(9,dns,0,0));
    dns=J(19,word(bad),0,0);
    assert(J(3,0,0,0)==dns && J(6,dns,0,0)==11001 && J(9,dns,0,0));
    dns=J(19,word(name),0,0);
    assert(J(8,dns,0,0) && J(3,0,0,0)==dns && J(4,dns,0,0)==3 && J(9,dns,0,0));
    assert(frees_dns==2 && jobs_closed==3);
    post_failure=1;
    dns=J(19,word(name),0,0);
    assert(J(3,UINT32_MAX,0,0)==dns && J(6,dns,0,0)==8 && J(9,dns,0,0));
    post_failure=0;
    for(unsigned i=0;i<8;i++) assert(J(19,word(name),0,0));
    assert(!J(19,word(name),0,0) && J(13,0,0,0)==1);
    unsigned char batch[66];
    memset(batch,0xcc,sizeof batch);
    assert(J(47,word(batch+1),65,0)==INVALID && J(47,word(batch+1),0,0)==INVALID);
    assert(J(47,word(batch+1),3,10)==3 && batch[25]==0xcc && J(18,0,0,0)==5);
    assert(J(47,word(batch+25),5,0)==5 && batch[0]==0xcc && batch[65]==0xcc);
    for(unsigned i=0;i<8;i++) {
        uint64_t t; memcpy(&t,batch+1+8*i,8);
        assert(J(4,t,0,0)==1 && J(9,t,0,0)==1);
    }
    assert(J(15,0,0,0)==0 && allocs==frees);
    puts("PASS batch queue bounds, unaligned tokens, partial drain and release");
    uint64_t l=J(21,0x7f000001,0,4);
    assert(l && J(23,l,0,0)==0x1234);
    uint64_t a=J(22,l,0,0),c=J(20,0x7f000001,0x1234,0);
    assert(a && c && !J(22,l,0,0) && !J(24,a,0,0));
    assert(J(3,0,0,0)==c && J(4,c,0,0)==1);
    uint64_t x=J(24,c,0,0); assert(x && !J(24,c,0,0) && J(9,c,0,0));
    assert(nr==1); complete(&requests[0],0,0);
    assert(J(3,0,0,0)==a && J(4,a,0,0)==1);
    uint64_t y=J(24,a,0,0); assert(y && y!=x && J(9,a,0,0));
    assert(updates==2 && J(10,x,0,0)==1 && J(10,y,0,0)==1);
    a=J(22,l,0,0);
    assert(J(8,a,0,0) && J(3,0,0,0)==a && J(4,a,0,0)==3 && J(9,a,0,0));
    for(int i=0;i<3;i++) {
        refuse=i==1; fail_context=i==2;
        c=J(20,0x7f000001,0x1234,0);
        assert(c && J(3,0,0,0)==c && J(4,c,0,0)==(i?2:1) && J(9,c,0,0)==1);
        assert(J(11,0,0,0)==1);
    }
    refuse=2; assert(!J(20,0x7f000001,0x1234,0) && J(13,0,0,0)==10061);
    assert(J(22,l,0,0) && J(19,word(name),0,0));
    assert(J(15,0,0,0)==2 && !nr && allocs==frees && ports==port_closes);
    puts("PASS DNS worker, ConnectEx/AcceptEx ABI, mixed queue, context errors, take-once, discard and cleanup");
#undef J
}

static unsigned char v6[28]={23,0,0x12,0x34,[23]=1,[24]=42};
static unsigned char v4[16]={2,0,0x12,0x34,127,0,0,1};
static int WIN send_addressed(uint64_t h,Buf *buf,uint32_t n,uint32_t *bytes,uint32_t flags,
                             void *addr,int size,Overlapped *ov,void *routine) {
    Operation *o=(Operation*)ov;
    assert(n==1 && !bytes && !flags && !routine && addr==o->addr);
    assert((size==28 && !memcmp(addr,v6,28)) || (size==16 && !memcmp(addr,v4,16)));
    return begin(h,buf,ov,0);
}
static int WIN recv_addressed(uint64_t h,Buf *buf,uint32_t n,uint32_t *bytes,uint32_t *flags,
                             void *addr,int *size,Overlapped *ov,void *routine) {
    Operation *o=(Operation*)ov;
    assert(n==1 && !bytes && !routine && size==&o->addrlen && addr==o->addr);
    assert(flags==&o->flags && !*flags && (*size==16 || *size==28));
    memcpy(addr,*size==16?v4:v6,*size);
    return begin(h,buf,ov,flags);
}
static void test_families(Dispatch d) {
    World w=new_world();
    w.api.open_socket=open_tcp; w.api.bind_socket=bind_tcp; w.api.listen_socket=listen_tcp;
    w.api.local=port_tcp; w.api.setopt=context_tcp; w.api.ioctl=extension;
    w.api.thread=launch; w.api.join=join_job; w.api.post=post_job; w.api.close_handle=close_job;
    w.api.resolve=lookup; w.api.free_addr=free_lookup;
    w.api.send_to=send_addressed; w.api.recv_from=recv_addressed;
    mode=refuse=fail_context=0;
#define F(op,a,b,c) d(&w,op,a,b,c)
    unsigned char ep[26], bind6[28]={23,[23]=1};
    memset(ep,0xcc,sizeof ep);
    uint16_t name[]={':',':','1',0};
    uint64_t dns=F(26,word(name),0,0);
    assert(dns && F(3,10,0,0)==dns && F(25,dns,0,0)==FAIL);
    assert(F(27,dns,word(ep+1),0)==1 && ep[0]==0xcc && ep[25]==0xcc);
    assert(ep[16]==1 && !ep[17] && !ep[18] && !ep[19] && !ep[20] && ep[21]==42);
    assert(F(9,dns,0,0)==1);
    uint64_t l=F(29,word(bind6),4,0);
    assert(l && F(23,l,0,0)==0x1234);
    uint64_t a=F(22,l,0,0),c=F(28,word(v6),0,0);
    assert(a && c && F(3,10,0,0)==c && nr==1);
    complete(&requests[0],0,0);
    assert(F(3,10,0,0)==a && F(24,a,0,0) && F(24,c,0,0));
    assert(F(15,0,0,0)==3);
    for(int six=0;six<=1;six++) {
        uint64_t u=six ? F(31,word(bind6),0,0) : F(30,0x7f000001,0,0);
        assert(u && F(23,u,0,0)==0x1234);
        unsigned char dest[28],data[3]={1,2,3};
        memcpy(dest,six?v6:v4,six?28:16);
        SendArgs args={3,dest};
        assert(!F(six?32:33,u,word(data),word(&args)) && F(13,0,0,0)==9);
        uint64_t r=F(34,u,8,0),s=F(six?33:32,u,word(data),word(&args));
        assert(r && s && nr==2 && !F(34,u,1,0));
        memset(dest,0,sizeof dest); data[0]=0;
        assert(((Operation*)requests[1].ov)->addr[2]==0x12 && *(char*)requests[1].buf->ptr==1);
        complete(&requests[1],3,0);
        assert(F(3,0,0,0)==s && F(9,s,0,0)==1);
        complete(&requests[0],0,0);
        assert(F(3,0,0,0)==r && F(36,r,0,0)==0x1234 && !F(7,r,0,0));
        if(six) {
            assert(F(35,r,0,0)==FAIL && F(37,r,word(ep+1),0)==1);
            assert(ep[0]==0xcc && ep[25]==0xcc && ep[16]==1 && ep[17]==0x34 && ep[18]==0x12 && ep[21]==42);
        } else assert(F(35,r,0,0)==0x7f000001 && !F(37,r,word(ep+1),0));
        assert(F(9,r,0,0)==1);
        r=F(34,u,1,0); complete(&requests[0],0,10040);
        assert(F(3,0,0,0)==r && F(4,r,0,0)==2 && F(36,r,0,0)==FAIL && F(9,r,0,0));
        assert(F(34,u,1,0) && F(15,0,0,0)==1);
        assert(!nr && allocs==frees && ports==port_closes);
    }
    puts("PASS IPv6 DNS and TCP setup, UDP4/6 nine-argument calls, copies, scope, empty datagrams and truncation recovery");
#undef F
}

int main(int argc,char **argv) {
    assert(argc==2);
    FILE *f=fopen(argv[1],"rb"); assert(f);
    assert(!fseek(f,0,SEEK_END)); long n=ftell(f); assert(n>0); rewind(f);
    void *blob=mmap(0,(size_t)n,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);
    assert(blob!=MAP_FAILED && fread(blob,1,(size_t)n,f)==(size_t)n); fclose(f);
    assert(!mprotect(blob,(size_t)n,PROT_READ|PROT_EXEC));
    Dispatch d=(Dispatch)blob;
    World w=new_world();
#define D(op,a,b,c) d(&w,op,a,b,c)
    assert(D(3,UINT32_MAX,0,0)==0 && D(13,0,0,0)==0);
    assert(!D(0,0xbad,1,0) && D(13,0,0,0)==10057 && D(14,0,0,0)==1 && closes==1);
    port_fail=1;
    assert(!D(0,9,1,0) && D(13,0,0,0)==5 && D(14,0,0,0)==2 && closes==2);
    port_fail=0;
    uint64_t s=D(0,UINT64_C(0x1234567800000000),1,0);
    uint64_t u=D(0,0,2,0); /* full-width and zero raw sockets */
    assert((s>>59)==26 && (u>>59)==26 && s!=u && D(11,0,0,0)==2);
    port_fail=2;
    assert(!D(0,8,1,0) && D(13,0,0,0)==6 && D(14,0,0,0)==2); port_fail=0;
    assert(D(4,s,0,0)==INVALID && D(10,0,0,0)==INVALID);
    char src[]="abcdef",dst[8]={0};
    mode=1;
    uint64_t send=D(1,s,word(src),6);
    assert((send>>59)==27 && D(4,send,0,0)==0 && D(18,0,0,0)==1);
    memset(src,'x',6);
    assert(!memcmp(requests[0].buf->ptr,"abcdef",6));
    assert(!D(1,s,word(src),6) && D(13,0,0,0)==4);
    assert(!D(9,send,0,0) && D(13,0,0,0)==5);
    assert(!D(10,s,0,0) && D(13,0,0,0)==5);
    mode=0;
    uint64_t read=D(2,s,6,0);
    assert(read && read!=send && D(12,0,0,0)==2 && D(18,0,0,0)==2);
    assert(D(3,0,0,0)==send && D(4,send,0,0)==1 && D(5,send,0,0)==3 && D(17,send,0,0)==1);
    assert(D(16,send,0,0)==s && D(6,send,0,0)==0 && D(9,send,0,0)==1);
    assert(D(4,send,0,0)==INVALID && D(3,1,0,0)==0 && D(13,0,0,0)==WAIT_TIMEOUT);
    assert(D(4,read,0,0)==0 && D(13,0,0,0)==WAIT_TIMEOUT && D(14,0,0,0)==2);
    assert(D(7,read,word(dst),6)==FAIL);
    assert(nr==1 && requests[0].flags);
    memcpy(requests[0].buf->ptr,"xyz",3); complete(&requests[0],3,0);
    assert(D(3,20,0,0)==read && D(4,read,0,0)==1 && D(5,read,0,0)==3 && D(17,read,0,0)==2);
    assert(D(7,read,word(dst),2)==FAIL && D(13,0,0,0)==6 && !dst[0]);
    assert(D(7,read,word(dst),sizeof dst)==3 && !memcmp(dst,"xyz",3) && !dst[3]);
    assert(D(9,read,0,0)==1);
    assert(D(2,s,0,0)==INVALID && D(2,s,CAP+1,0)==INVALID);
    alloc_fail=1; assert(!D(2,s,1,0) && D(13,0,0,0)==8 && !D(12,0,0,0)); alloc_fail=0;
    mode=2; assert(!D(2,s,1,0) && D(13,0,0,0)==10054 && !D(12,0,0,0)); mode=0;
    puts("PASS exact IOCP blob: Win64 5/7-argument calls, immediate/pending operations, private copies, partial transfers, timeout and range guards");

    read=D(2,s,4,0);
    assert(D(8,read,0,0)==1 && D(4,read,0,0)==0);
    assert(!D(2,s,1,0) && D(13,0,0,0)==3);
    assert(D(3,100,0,0)==read && D(4,read,0,0)==3 && D(6,read,0,0)==OP_ABORTED);
    assert(D(9,read,0,0)==1 && D(10,s,0,0)==1);
    mode=1; send=D(1,u,0,0);
    assert(send && D(3,100,0,0)==send && D(5,send,0,0)==0 && D(9,send,0,0)==1);
    mode=0; read=D(2,u,1,0); assert(read);
    complete(&requests[0],0,0);
    assert(D(3,0,0,0)==read && D(7,read,0,0)==0 && D(9,read,0,0)==1);
    read=D(2,u,2,0); complete(&requests[0],0,234);
    assert(D(3,10,0,0)==read && D(4,read,0,0)==2 && D(6,read,0,0)==234 && D(9,read,0,0)==1);
    assert(D(10,u,0,0)==1 && D(11,0,0,0)==0);
    s=D(0,1,1,0); read=D(2,s,4,0); cancel_race=1;
    assert(!D(8,read,0,0) && D(13,0,0,0)==1168);
    complete(&requests[0],0,0);
    assert(D(3,0,0,0)==read && D(4,read,0,0)==1 && D(5,read,0,0)==0);
    assert(D(9,read,0,0)==1 && !D(2,s,4,0) && D(10,s,0,0)==1);
    cancel_race=0;
    puts("PASS cancellation completion/race, faulted sockets, zero-length UDP and TCP EOF, failed completion");

    for(unsigned i=0;i<SOCKETS;i++) {
        uint64_t t=D(0,100+i,1+i%2,0);
        assert(t && D(1,t,word(src),6) && D(2,t,6,0));
    }
    assert(D(11,0,0,0)==SOCKETS && D(12,0,0,0)==OPS && D(18,0,0,0)==OPS);
    assert(!D(0,999,1,0) && D(13,0,0,0)==1);
    assert(D(15,0,0,0)==SOCKETS && !nr && allocs==frees && ports==port_closes);
    assert(!D(11,0,0,0) && !D(12,0,0,0) && !D(18,0,0,0));
    assert(D(10,s,0,0)==INVALID && D(4,read,0,0)==INVALID);
    uint64_t fresh=D(0,1,1,0);
    assert(fresh!=s && fresh && D(15,0,0,0)==1 && D(15,0,0,0)==0);
    assert(allocs==frees && ports==port_closes);
    puts("PASS 32 socket/64 operation limits, close-all drains before freeing, stale tokens and port recreation");

    test_jobs(d);
    test_families(d);
    /* Simulate a noncompliant provider which does not post cancellation.
     * The runtime must not free or close the completion port prematurely. */
    s=D(0,2,1,0); read=D(2,s,4,0);
    close_no_packet=1;
    unsigned before=frees, before_port=port_closes;
    assert(D(15,0,0,0)==CLEANUP && frees==before && port_closes==before_port && nr==1);
    /* Fatal process exit in real STL; manually retire only for fixture. */
    complete(&requests[0],0,OP_ABORTED);
    assert(D(3,0,0,0)==read && D(9,read,0,0)==1);
    assert(allocs==frees);
    puts("PASS stuck-provider fatal path retains OS-owned storage");
    munmap(blob,(size_t)n);
    return 0;
}

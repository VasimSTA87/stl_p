/*
 * Native x64 IOCP runtime. Every OS call uses the Win64 ABI. Owner-only,
 * with private operation storage that remains valid until the OS packet
 * has been dequeued. No callback or CRT dependency.
 */
#include <stdint.h>
#include <stddef.h>

#define WIN __attribute__((ms_abi))
#define ENTRY __attribute__((ms_abi,used,section(".text.stl_entry")))
#define SOCKETS 32u
#define OPS 64u
#define CAP 1048576u
#define SOCKET_TAG UINT64_C(0xd000000000000000)
#define OP_TAG UINT64_C(0xd800000000000000)
#define SEQ_MAX UINT64_C(0x07ffffffffffffff)
#define INVALID (UINT64_MAX-1)
#define CLEANUP (UINT64_MAX-2)
#define INVARIANT (UINT64_MAX-3)
#define FAIL UINT64_MAX
#define IO_PENDING 997u
#define OP_ABORTED 995u
#define WAIT_TIMEOUT 258u

/* OVERLAPPED and WSABUF layouts on Win64. hEvent stays null, so every
 * successful operation (including synchronous initiation) queues a packet. */
typedef struct {
    uintptr_t internal, high;
    uint32_t offset, offset_high;
    void *event;
} Overlapped;
typedef struct Addr {
    int flags,family,type,protocol;
    size_t len;
    void *name;
    unsigned char *address;
    struct Addr *next;
} Addr;
typedef uint32_t (WIN *Worker)(void*);
typedef int (WIN *ConnectFn)(uint64_t,void*,int,void*,uint32_t,uint32_t*,Overlapped*);
typedef int (WIN *AcceptFn)(uint64_t,uint64_t,void*,uint32_t,uint32_t,uint32_t,uint32_t*,Overlapped*);
typedef struct { uint32_t len; void *ptr; } Buf;
typedef struct {
    void* (WIN *create_port)(uint64_t,void*,uintptr_t,uint32_t);
    int (WIN *dequeue)(void*,uint32_t*,uintptr_t*,Overlapped**,uint32_t);
    int (WIN *cancel)(uint64_t,Overlapped*);
    int (WIN *close_handle)(void*);
    uint32_t (WIN *last_error)(void);
    void* (WIN *alloc)(void*,size_t,uint32_t,uint32_t);
    int (WIN *release)(void*,size_t,uint32_t);
    int (WIN *send)(uint64_t,Buf*,uint32_t,uint32_t*,uint32_t,Overlapped*,void*);
    int (WIN *recv)(uint64_t,Buf*,uint32_t,uint32_t*,uint32_t*,Overlapped*,void*);
    int (WIN *peer)(uint64_t,void*,int*);
    int (WIN *close_socket)(uint64_t);
    int (WIN *wsa_error)(void);
    uint64_t (WIN *open_socket)(int,int,int,void*,uint32_t,uint32_t);
    int (WIN *bind_socket)(uint64_t,void*,int);
    int (WIN *listen_socket)(uint64_t,int);
    int (WIN *local)(uint64_t,void*,int*);
    int (WIN *setopt)(uint64_t,int,int,void*,int);
    int (WIN *ioctl)(uint64_t,uint32_t,void*,uint32_t,void*,uint32_t,uint32_t*,void*,void*);
    int (WIN *resolve)(const uint16_t*,void*,Addr*,Addr**);
    void (WIN *free_addr)(Addr*);
    void* (WIN *thread)(void*,size_t,Worker,void*,uint32_t,void*);
    uint32_t (WIN *join)(void*,uint32_t);
    int (WIN *post)(void*,uint32_t,uintptr_t,Overlapped*);
    int (WIN *send_to)(uint64_t,Buf*,uint32_t,uint32_t*,uint32_t,void*,int,Overlapped*,void*);
    int (WIN *recv_from)(uint64_t,Buf*,uint32_t,uint32_t*,uint32_t*,void*,int*,Overlapped*,void*);
} Api;
typedef struct { uint64_t count; const unsigned char *dest; } SendArgs;
/* Socket kinds 1/2 connected, 3/7 TCP listeners, 4 reserved child,
 * 5/6 unconnected UDP IPv4/IPv6. */
typedef struct {
    uint64_t token, handle;
    uint32_t kind, fault;
} Socket;
typedef struct {
    Overlapped ov;
    Buf buf;
    uint64_t token;
    Socket *socket;
    uint32_t kind, status, bytes, error, flags, capacity;
    int addrlen;
    unsigned char addr[28];
    unsigned char data[];
} Operation;
typedef uint64_t (WIN *TlsDispatch)(void*,uint64_t,uint64_t,uint64_t,uint64_t);
typedef struct { uint64_t world[42],token; } Session;
typedef struct {
    Api api;
    void *port;
    uint64_t seq;
    uint32_t error, domain;
    Socket sockets[SOCKETS];
    Operation *ops[OPS];
    TlsDispatch tls;
    const void *template_api;
    Session sessions[SOCKETS];
} World;

_Static_assert(sizeof(Overlapped)==32 && offsetof(Overlapped,event)==24, "Win64 OVERLAPPED");
_Static_assert(sizeof(Buf)==16 && offsetof(Buf,ptr)==8, "Win64 WSABUF");
_Static_assert(offsetof(Operation,ov)==0 && offsetof(Operation,data)==120, "operation storage");
_Static_assert(sizeof(Socket)==24 && sizeof(Api)==200 && offsetof(World,tls)==1504 && offsetof(World,template_api)==1512 && sizeof(World)==12528, "emitter world ABI");

static void err(World *w,uint32_t domain,uint32_t code) { w->domain=domain; w->error=code; }
static void we(World *w) { err(w,1,(uint32_t)w->api.wsa_error()); }
static void le(World *w) { err(w,2,w->api.last_error()); }
static void zero(void *p,size_t n) { unsigned char *b=p; while(n--) *b++=0; }
static void copy(void *p,const void *q,size_t n) {
    unsigned char *d=p; const unsigned char *s=q;
    while(n--) *d++=*s++;
}
static Socket *socket_for(World *w,uint64_t t) {
    if(!t) return 0;
    for(unsigned i=0;i<SOCKETS;i++) if(w->sockets[i].token==t) return &w->sockets[i];
    return 0;
}
static Operation *op_for(World *w,uint64_t t) {
    if(!t) return 0;
    for(unsigned i=0;i<OPS;i++) if(w->ops[i] && w->ops[i]->token==t) return w->ops[i];
    return 0;
}
static uint32_t socket_count(World *w) {
    uint32_t n=0; for(unsigned i=0;i<SOCKETS;i++) n+=w->sockets[i].token!=0; return n;
}
static uint32_t op_count(World *w,int pending_only) {
    uint32_t n=0;
    for(unsigned i=0;i<OPS;i++) if(w->ops[i] && (!pending_only || !w->ops[i]->status)) n++;
    return n;
}
static uint64_t close_unpublished(World *w,uint64_t h) {
    return w->api.close_socket(h)==0 ? 0 : CLEANUP;
}

static uint64_t associate(World *w,Socket *s,uint64_t h,uint64_t kind) {
    if(!w->port) {
        w->port=w->api.create_port(UINT64_MAX,0,0,1);
        if(!w->port) { le(w); return close_unpublished(w,h); }
    }
    uint64_t token=SOCKET_TAG|++w->seq;
    void *port=w->api.create_port(h,w->port,(uintptr_t)token,0);
    if(!port) { le(w); return close_unpublished(w,h); }
    if(port!=w->port) return INVARIANT;
    s->token=token; s->handle=h; s->kind=(uint32_t)kind; s->fault=0;
    return token;
}

/* Ownership has already transferred from the synchronous registry.
 * On every ordinary failure close the consumed raw socket. */
static uint64_t attach(World *w,uint64_t h,uint64_t kind) {
    Socket *s=0;
    for(unsigned i=0;i<SOCKETS;i++) if(!w->sockets[i].token) { s=&w->sockets[i]; break; }
    if(!s || w->seq==SEQ_MAX) { err(w,3,1); return close_unpublished(w,h); }
    if(kind!=1 && kind!=2) { err(w,3,2); return close_unpublished(w,h); }
    /* Only connected transport sockets. Accept IPv4 and IPv6. */
    uint64_t address[16]; int length=sizeof(address);
    if(w->api.peer(h,address,&length)!=0) { we(w); return close_unpublished(w,h); }
    return associate(w,s,h,kind);
}

static uint64_t start(World *w,Socket *s,uint32_t kind,const void *source,uint64_t capacity,int family,const unsigned char *dest) {
    if(capacity>CAP || (kind==2 && !capacity) || (kind==1 && capacity && !source)) return INVALID;
    if(family && ((s->kind!=5 && s->kind!=6) || (s->kind==6?23:2)!=family)) {
        err(w,3,9); return 0;
    }
    if(s->fault || (!family && s->kind>2)) { err(w,3,3); return 0; }
    unsigned slot=OPS;
    for(unsigned i=0;i<OPS;i++) {
        Operation *o=w->ops[i];
        if(!o && slot==OPS) slot=i;
        if(o && o->socket==s && o->kind==kind) { err(w,3,4); return 0; }
    }
    if(slot==OPS || w->seq==SEQ_MAX) { err(w,3,1); return 0; }
    Operation *o=w->api.alloc(0,sizeof(*o)+(size_t)capacity,0x3000,4);
    if(!o) { le(w); return 0; }
    zero(o,sizeof(*o));
    o->socket=s; o->kind=kind; o->capacity=(uint32_t)capacity; o->token=OP_TAG|++w->seq;
    o->buf.len=(uint32_t)capacity; o->buf.ptr=o->data;
    if(kind==1) copy(o->data,source,(size_t)capacity);
    /* Publish stable metadata before initiating I/O. The owner cannot
     * dequeue concurrently, and the OS can access only private storage. */
    w->ops[slot]=o;
    int result;
    if(family) {
        o->addrlen=family==23?28:16;
        if(kind==1) {
            copy(o->addr,dest,o->addrlen);
            result=w->api.send_to(s->handle,&o->buf,1,0,0,o->addr,o->addrlen,&o->ov,0);
        } else {
            result=w->api.recv_from(s->handle,&o->buf,1,0,&o->flags,o->addr,&o->addrlen,&o->ov,0);
        }
    } else result=kind==1 ? w->api.send(s->handle,&o->buf,1,0,0,&o->ov,0)
                      : w->api.recv(s->handle,&o->buf,1,0,&o->flags,&o->ov,0);
    if(result!=0) {
        uint32_t code=(uint32_t)w->api.wsa_error();
        if(code!=IO_PENDING) {
            /* The failed initiation does not generate a completion packet. */
            err(w,1,code);
            if(!w->api.release(o,0,0x8000)) return CLEANUP;
            w->ops[slot]=0; return 0;
        }
    }
    return o->token; /* immediate success still queues a completion */
}

/* Kinds 3 connect, 4 accept, 5 DNS. A child socket remains private
 * until taken. Releasing the operation closes an unclaimed child. */
typedef struct {
    Socket *child;
    Api *api;
    void *port,*thread;
    uint32_t result,discard,post_error,family;
    unsigned char address[128];
    uint16_t name[256];
    TlsDispatch dispatch;
    Session *session;
    uint32_t command,domain,transferred,fatal;
} Job;
_Static_assert(sizeof(Addr)==48 && offsetof(Addr,address)==32,"ADDRINFOW");
static Job *job(Operation *o) { return (Job*)(void*)o->data; }
static uint32_t WIN resolve_worker(void *arg) {
    Operation *o=arg;
    Job *j=job(o);
    Addr hints={0},*list=0;
    hints.family=(int)j->family; hints.type=1; hints.protocol=6;
    uint32_t e=(uint32_t)j->api->resolve(j->name,0,&hints,&list);
    if(!e) {
        e=11004;
        for(Addr *a=list;a;a=a->next) if(a->family==hints.family && a->address && a->len>=(j->family==23?28u:16u)) {
            if(j->family==23) {
                copy(j->address,a->address,28);
                j->address[2]=j->address[3]=0;
                e=0; break;
            }
            unsigned char *p=a->address+4;
            j->result=((uint32_t)p[0]<<24)|((uint32_t)p[1]<<16)|((uint32_t)p[2]<<8)|p[3];
            e=0; break;
        }
    }
    if(list) j->api->free_addr(list);
    /* The packet carries the error. The owner joins before reading data. */
    if(!j->api->post(j->port,e,0,&o->ov)) {
        uint32_t last=j->api->last_error();
        __atomic_store_n(&j->post_error,last?last:31,__ATOMIC_RELEASE);
    }
    return 0;
}

static Socket *vacant(World *w) {
    if(w->seq<SEQ_MAX)
        for(unsigned i=0;i<SOCKETS;i++) if(!w->sockets[i].token) return &w->sockets[i];
    err(w,3,1); return 0;
}
static uint64_t bind_endpoint(World *w,void *addr,int family,int backlog,int udp) {
    Socket *s=vacant(w);
    if(!s) return 0;
    uint64_t h=w->api.open_socket(family,udp?2:1,udp?17:6,0,0,0x81);
    if(h==FAIL) { we(w); return 0; }
    if(w->api.bind_socket(h,addr,family==23?28:16) || (backlog && w->api.listen_socket(h,backlog))) {
        we(w); return close_unpublished(w,h);
    }
    return associate(w,s,h,udp?(family==23?6:5):backlog?(family==23?7:3):4);
}
static uint64_t open_bound(World *w,uint32_t ip,uint16_t port,int backlog,int udp) {
    uint32_t addr[4]={2u|((uint32_t)__builtin_bswap16(port)<<16),__builtin_bswap32(ip),0,0};
    return bind_endpoint(w,addr,2,backlog,udp);
}
/* Convert sockaddr_in6 to a 24-byte STL endpoint, allowing unaligned output. */
static uint64_t endpoint6(const unsigned char *src,uint64_t out) {
    unsigned char *p=(unsigned char*)(uintptr_t)out;
    copy(p,src+8,16); p[16]=src[3]; p[17]=src[2]; p[18]=p[19]=0;
    copy(p+20,src+24,4); return 1;
}
static uint64_t abandon(World *w,Operation *o,int closing) {
    Job *j=job(o);
    if(j->child && !closing) {
        if(w->api.close_socket(j->child->handle)) return CLEANUP;
        zero(j->child,sizeof(Socket));
    }
    return 0;
}
static uint64_t submit_job(World *w,uint32_t kind,uint64_t a,uint64_t b,int family) {
    unsigned slot=OPS, dns=0;
    Socket *listener=0;
    if(kind==4) {
        listener=socket_for(w,a);
        if(!listener || (listener->kind!=3 && listener->kind!=7)) return INVALID;
        family=listener->kind==7?23:2;
    }
    for(unsigned i=0;i<OPS;i++) {
        Operation *old=w->ops[i];
        if(!old) slot=i;
        else if(old->kind==5) dns++;
        else if(listener && old->socket==listener) { err(w,3,4); return 0; }
    }
    if(slot==OPS || w->seq>=SEQ_MAX-1 || (kind==5 && dns>=8)) { err(w,3,1); return 0; }
    Operation *o=w->api.alloc(0,sizeof(*o)+sizeof(Job),0x3000,4);
    if(!o) { le(w); return 0; }
    zero(o,sizeof(*o)+sizeof(Job));
    Job *j=job(o);
    o->token=OP_TAG|++w->seq; o->kind=kind; j->family=(uint32_t)family;
    if(kind==5) {
        const uint16_t *host=(const uint16_t*)(uintptr_t)a;
        if(!host || !*host) { err(w,3,7); goto failed; }
        for(unsigned i=0;host[i];i++) {
            if(i>=255) { err(w,3,7); goto failed; }
            j->name[i]=host[i];
        }
        if(!w->port) w->port=w->api.create_port(FAIL,0,0,1);
        if(!w->port) { le(w); goto failed; }
        j->api=&w->api; j->port=w->port;
        j->thread=w->api.thread(0,0,resolve_worker,o,0,0);
        if(!j->thread) { le(w); goto failed; }
    } else {
        uint32_t id[4],n=0;
        void *fn=0;
        if(kind==3) {
            uint32_t any[7]={23};
            uint64_t t=family==23?bind_endpoint(w,any,23,0,0):open_bound(w,0,0,0,0);
            if(!t) goto failed;
            if(t==CLEANUP || t==INVARIANT) return t;
            o->socket=j->child=socket_for(w,t);
            id[0]=0x25a207b9; id[1]=0x4660ddf3; id[2]=0xe576e98e; id[3]=0x3e06748c;
        } else {
            o->socket=listener;
            Socket *child=vacant(w);
            if(!child) goto failed;
            uint64_t h=w->api.open_socket(family,1,6,0,0,0x81);
            if(h==FAIL) { we(w); goto failed; }
            child->token=SOCKET_TAG|++w->seq; child->handle=h; child->kind=4;
            j->child=child;
            id[0]=0xb5367df1; id[1]=0x11cfcbac; id[2]=0x8000ca95; id[3]=0x92a1485f;
        }
        uint64_t h=o->socket->handle;
        if(w->api.ioctl(h,0xc8000006u,id,16,&fn,8,&n,0,0)) { we(w); goto failed; }
        if(!fn || n!=8) { err(w,3,8); goto failed; }
        int ok;
        if(kind==3) {
            uint32_t dest[4]={2u|((uint32_t)__builtin_bswap16((uint16_t)b)<<16),__builtin_bswap32((uint32_t)a),0,0};
            if(family==23) copy(j->address,(void*)(uintptr_t)a,28);
            else copy(j->address,dest,16);
            ok=((ConnectFn)fn)(h,j->address,family==23?28:16,0,0,&o->flags,&o->ov);
        } else ok=((AcceptFn)fn)(h,j->child->handle,j->address,0,64,64,&o->flags,&o->ov);
        if(!ok) {
            uint32_t e=(uint32_t)w->api.wsa_error();
            if(e!=IO_PENDING) { err(w,1,e); goto failed; }
        }
    }
    w->ops[slot]=o; return o->token;
failed:
    if(abandon(w,o,0) || !w->api.release(o,0,0x8000)) return CLEANUP;
    return 0;
}

/* One private Schannel world per transport. Only its current worker may
 * mutate it. The owner reads results after joining the posted worker. */
static uint32_t WIN tls_worker(void *arg) {
    Operation *o=arg;
    Job *j=job(o);
    Session *t=j->session;
    uint64_t code=j->command;
    uint64_t a=o->kind==6 ? o->socket->handle : t->token;
    uint64_t b=o->kind==6 ? (uintptr_t)j->name : (uintptr_t)(j+1);
    uint64_t result=j->dispatch(t->world,code,a,b,o->capacity);
    if(result==CLEANUP || result==INVALID) j->fatal=1;
    else if(result==FAIL || result==INVARIANT || ((o->kind==6 || o->kind==9) && !result)) {
        j->result=(uint32_t)j->dispatch(t->world,6,0,0,0);
        j->domain=(uint32_t)j->dispatch(t->world,7,0,0,0);
        if(!j->result) { j->result=10; j->domain=4; }
    } else if(o->kind==6) t->token=result;
    else if(o->kind!=9) {
        if(result>o->capacity) j->fatal=1;
        else j->transferred=(uint32_t)result;
    }
    if(o->kind==9) t->token=0;
    if(!j->api->post(j->port,0,0,&o->ov)) {
        uint32_t last=j->api->last_error();
        __atomic_store_n(&j->post_error,last?last:31,__ATOMIC_RELEASE);
    }
    return 0;
}

static uint64_t tls_request(World *w,Socket *s,uint32_t op,uint64_t b,uint64_t c) {
    int upgrade=op==38 || op==39 || op==48 || op==49;
    if(!w->tls || !w->template_api || (upgrade?s->kind!=1:s->kind!=8)) {
        err(w,3,3); return 0;
    }
    unsigned slot=OPS;
    for(unsigned i=0;i<OPS;i++) {
        if(!w->ops[i]) slot=i;
        else if(w->ops[i]->socket==s) { err(w,3,4); return 0; }
    }
    Session *t=&w->sessions[s-w->sockets];
    if(s->fault || (!upgrade && !t->token)) { err(w,3,3); return 0; }
    if(op==41 || op==42) return w->tls(t->world,op==41?9:10,t->token,0,0);
    if(op==44) {
        if(!b || !c || b>INT32_MAX || c>INT32_MAX) { err(w,3,11); return 0; }
        uint64_t ok=w->tls(t->world,3,t->token,b,c);
        if(ok!=1) {
            if(ok==INVARIANT) err(w,3,3);
            else err(w,1,(uint32_t)w->tls(t->world,6,0,0,0));
            return 0;
        }
        return 1;
    }
    if(slot==OPS || w->seq==SEQ_MAX) { err(w,3,1); return 0; }
    uint64_t size=op==1?c:op==2?b:0;
    if(size>CAP || (op==2 && !size) || (op==1 && size && !b)) return INVALID;
    Operation *o=w->api.alloc(0,sizeof(*o)+sizeof(Job)+size,0x3000,4);
    if(!o) { le(w); return 0; }
    zero(o,sizeof(*o)+sizeof(Job));
    Job *j=job(o);
    o->socket=s; o->capacity=(uint32_t)size;
    o->kind=upgrade?6:op==1?7:op==2?8:9;
    o->token=OP_TAG|++w->seq;
    j->command=upgrade?(op>=48?op-36:op==39?11:0):op==1?2:op==2?1:4;
    j->session=t; j->api=&w->api; j->port=w->port; j->dispatch=w->tls;
    if(upgrade) {
        const uint16_t *name=(const uint16_t*)(uintptr_t)b;
        if(!name) { err(w,3,7); goto fail; }
        for(unsigned i=0;name[i];i++) {
            if(i>=253) { err(w,3,7); goto fail; }
            j->name[i]=name[i];
        }
        zero(t,sizeof(*t)); copy(t->world,w->template_api,192);
    }
    if(op==1) copy(j+1,(const void*)(uintptr_t)b,size);
    j->thread=w->api.thread(0,0,tls_worker,o,0,0);
    if(!j->thread) { le(w); goto fail; }
    s->kind=8; /* irreversible, even if the handshake subsequently fails */
    w->ops[slot]=o;
    return o->token;
fail:
    return w->api.release(o,0,0x8000)?0:CLEANUP;
}
static uint64_t drop_tls(World *w,Socket *s) {
    Session *t=&w->sessions[s-w->sockets];
    if(t->token && w->tls(t->world,8,0,0,0)!=1) return CLEANUP;
    zero(t,sizeof(*t)); zero(s,sizeof(*s)); return 1;
}

static uint64_t wait_one(World *w,uint32_t timeout,int closing) {
    if(!w->port || !op_count(w,1)) return 0;
    uint32_t bytes=0; uintptr_t key=0; Overlapped *ov=0;
    int ok;
    uint32_t error;
    /* A failed PostQueuedCompletionStatus has no packet. Check a separate
     * failure flag periodically so even an infinite wait can retire it. */
    for(;;) {
        int has_worker=0;
        for(unsigned i=0;i<OPS;i++) {
            Operation *q=w->ops[i];
            if(!q || q->status || q->kind<5) continue;
            has_worker=1;
            uint32_t e=__atomic_load_n(&job(q)->post_error,__ATOMIC_ACQUIRE);
            if(e) { ok=1; error=0; bytes=e; key=0; ov=&q->ov; goto ready; }
        }
        uint32_t slice=has_worker && timeout>500 ? 500 : timeout;
        ok=w->api.dequeue(w->port,&bytes,&key,&ov,slice);
        error=ok ? 0 : w->api.last_error();
        if(ok || ov || error!=WAIT_TIMEOUT || timeout==slice) break;
        if(timeout!=UINT32_MAX) timeout-=slice;
    }
ready:
    if(!ov) {
        if(ok) return INVARIANT;
        err(w,2,error); return 0;
    }
    /* Never trust or dereference a foreign OVERLAPPED pointer. */
    Operation *o=0;
    for(unsigned i=0;i<OPS;i++) if(w->ops[i] && &w->ops[i]->ov==ov) { o=w->ops[i]; break; }
    if(!o || o->status) return INVARIANT;
    if(o->kind>=5) {
        Job *j=job(o);
        if(key || !ok || w->api.join(j->thread,30000)!=0 || !w->api.close_handle(j->thread)) return CLEANUP;
        if(o->kind>=6) {
            if(j->fatal) return CLEANUP;
            if(bytes) { j->domain=3; j->result=bytes; }
            if(j->discard) { j->domain=3; j->result=OP_ABORTED; }
            o->error=j->result;
            o->status=j->discard?3:o->error?2:1;
            o->bytes=o->error?0:j->transferred;
            if(o->error || o->kind==9) o->socket->fault=1;
            return o->token;
        }
        o->error=j->discard ? OP_ABORTED : bytes;
        o->status=j->discard ? 3 : bytes ? 2 : 1;
        return o->token;
    }
    if(key!=o->socket->token || (ok && bytes>o->capacity)) return INVARIANT;
    if(ok && !closing && (o->kind==3 || o->kind==4)) {
        Socket *s=job(o)->child;
        int accept=o->kind==4;
        if(w->api.setopt(s->handle,0xffff,accept?0x700b:0x7010,
                         accept?&o->socket->handle:0,accept?8:0)) {
            ok=0; error=(uint32_t)w->api.wsa_error();
        } else if(accept && w->api.create_port(s->handle,w->port,s->token,0)!=w->port) {
            ok=0; error=w->api.last_error();
        }
    }
    if(ok && o->kind==2 && (o->socket->kind==5 || o->socket->kind==6)) {
        int six=o->socket->kind==6;
        if(o->addrlen!=(six?28:16) || o->addr[0]!=(six?23:2) || o->addr[1]) return INVARIANT;
    }
    o->bytes=ok ? bytes : 0;
    o->error=error;
    o->status=ok ? 1 : error==OP_ABORTED ? 3 : 2;
    if(!ok && o->kind<=2 && !(o->kind==2 && o->socket->kind>=5 &&
        (error==234 || error==10040))) o->socket->fault=1;
    return o->token;
}

static uint64_t release_op(World *w,Operation *o,int closing) {
    if(!o->status) { err(w,3,5); return 0; }
    if(o->kind>=3 && abandon(w,o,closing)) return CLEANUP;
    for(unsigned i=0;i<OPS;i++) if(w->ops[i]==o) {
        if(!w->api.release(o,0,0x8000)) return CLEANUP;
        w->ops[i]=0; return 1;
    }
    return INVARIANT;
}

static uint64_t close_one(World *w,Socket *s) {
    for(unsigned i=0;i<OPS;i++) if(w->ops[i] && w->ops[i]->socket==s) { err(w,3,5); return 0; }
    if(s->kind==8) return drop_tls(w,s);
    if(w->api.close_socket(s->handle)!=0) { we(w); return 0; }
    zero(s,sizeof(*s)); return 1;
}

/* Closing a socket initiates cancellation, but does not end the OS's
 * ownership of outstanding OVERLAPPED storage. Drain every completion
 * before releasing any pending operation or destroying the port. */
static uint64_t close_all(World *w) {
    uint32_t closed=socket_count(w);
    for(unsigned i=0;i<SOCKETS;i++) if(w->sockets[i].token) {
        if(w->sockets[i].kind==8) continue; /* worker still owns the transport */
        if(w->api.close_socket(w->sockets[i].handle)!=0) return CLEANUP;
        w->sockets[i].fault=1;
    }
    while(op_count(w,1)) {
        uint64_t t=wait_one(w,30000,1);
        if(t==INVARIANT || t==CLEANUP) return t;
        if(!t) return CLEANUP; /* fatal; no early free on timeout */
    }
    for(unsigned i=0;i<OPS;i++) if(w->ops[i]) {
        uint64_t r=release_op(w,w->ops[i],1);
        if(r!=1) return r;
    }
    for(unsigned i=0;i<SOCKETS;i++)
        if(w->sockets[i].kind==8 && drop_tls(w,&w->sockets[i])!=1) return CLEANUP;
    zero(w->sockets,sizeof(w->sockets));
    if(w->port) {
        if(!w->api.close_handle(w->port)) return CLEANUP;
        w->port=0;
    }
    err(w,0,0);
    return closed;
}

/* Dispatcher args: world, op, a, b, c. Query operations preserve cached
 * errors. Operation status/bytes/error are based solely on dequeued packets. */
ENTRY uint64_t stl_async_dispatch(World *w,uint32_t op,uint64_t a,uint64_t b,uint64_t c) {
    if(op==47) {
        if(!a || !b || b>OPS || c>UINT32_MAX) return INVALID;
        err(w,0,0);
        uint32_t n=0;
        while(n<b) {
            uint64_t t=wait_one(w,n?0:(uint32_t)c,0);
            if(t==INVARIANT || t==CLEANUP || t==INVALID) return t;
            if(!t) {
                if(n && w->domain==2 && w->error==WAIT_TIMEOUT) err(w,0,0);
                break;
            }
            copy((unsigned char*)(uintptr_t)a+8*n,&t,8);
            n++;
        }
        return n;
    }
    if(op==11) return socket_count(w);
    if(op==12) return op_count(w,0);
    if(op==13) return w->error;
    if(op==14) return w->domain;
    if(op==18) return op_count(w,1);
    if(op==0 || op==1 || op==2 || op==3 || (op>=7 && op<=10) || op==15) err(w,0,0);
    if(op>=19 && op<=24) err(w,0,0);
    if(op==19) return submit_job(w,5,a,0,2);
    if(op==20) return submit_job(w,3,a,b,2);
    if(op==21) return b>65535 || !c || c>INT32_MAX ? INVALID : open_bound(w,(uint32_t)a,(uint16_t)b,(int)c,0);
    if(op==22) return submit_job(w,4,a,0,2);
    if(op==23) {
        Socket *s=socket_for(w,a); if(!s || (s->kind!=3 && s->kind!=7 && s->kind!=5 && s->kind!=6)) return INVALID;
        uint16_t addr[14]; int len=s->kind==7 || s->kind==6 ? 28 : 16;
        if(w->api.local(s->handle,addr,&len)) { we(w); return FAIL; }
        return __builtin_bswap16(addr[1]);
    }
    if(op>=26 && op<=34) err(w,0,0);
    if(op==26) return submit_job(w,5,a,0,23);
    if(op==28) return submit_job(w,3,a,0,23);
    if(op==29) return !b || b>INT32_MAX ? INVALID : bind_endpoint(w,(void*)(uintptr_t)a,23,(int)b,0);
    if(op==30) return open_bound(w,(uint32_t)a,(uint16_t)b,0,1);
    if(op==31) return bind_endpoint(w,(void*)(uintptr_t)a,23,0,1);
    if(op==32 || op==33 || op==34) {
        Socket *s=socket_for(w,a);
        if(!s || s->kind==4) return INVALID;
        if(op==34) return start(w,s,2,0,b,s->kind==6?23:2,0);
        const SendArgs *args=(const SendArgs*)(uintptr_t)c;
        return start(w,s,1,(void*)(uintptr_t)b,args->count,op==33?23:2,args->dest);
    }
    if(op==0) return attach(w,a,b);
    if(op==3) return a<=UINT32_MAX ? wait_one(w,(uint32_t)a,0) : INVALID;
    if(op==15) return close_all(w);
    if((op>=38 && op<=42) || (op>=44 && op<=46) || op==48 || op==49) {
        Socket *s=socket_for(w,a); if(!s) return INVALID;
        err(w,0,0);
        return tls_request(w,s,op==45?1:op==46?2:op,b,c);
    }
    if(op==1 || op==2 || op==10) {
        Socket *s=socket_for(w,a); if(!s) return INVALID;
        if(s->kind==4) return INVALID;
        if(op==10) return close_one(w,s);
        if(s->kind==8) return tls_request(w,s,op,b,c);
        return start(w,s,op==1?1:2,op==1?(const void*)(uintptr_t)b:0,op==1?c:b,0,0);
    }
    Operation *o=op_for(w,a); if(!o) return INVALID;
    switch(op) {
    case 4: return o->status;
    case 5: return o->bytes;
    case 6: return o->error;
    case 7:
        if((o->kind!=2 && o->kind!=8) || o->status!=1) { err(w,3,3); return FAIL; }
        if(c<o->bytes) { err(w,3,6); return FAIL; }
        if(c>CAP || (o->bytes && !b)) return INVALID;
        copy((void*)(uintptr_t)b,o->kind==8?(void*)(job(o)+1):(void*)o->data,o->bytes); return o->bytes;
    case 8:
        if(o->status) { err(w,3,3); return 0; }
        /* Cancellation can race with successful completion. Do not
         * resubmit I/O on this socket after requesting cancellation. */
        if(o->kind>=5) { job(o)->discard=1; return 1; }
        if(o->kind<=2) o->socket->fault=1;
        if(!w->api.cancel(o->socket->handle,&o->ov)) { le(w); return 0; }
        return 1;
    case 9: return release_op(w,o,0);
    case 16: return o->kind>=3 && o->kind<=5 ? 0 : o->socket->token;
    case 43: return o->kind>=6 && o->status ? job(o)->domain : 0;
    case 24: {
        if((o->kind!=3 && o->kind!=4) || o->status!=1 || !job(o)->child) { err(w,3,3); return 0; }
        Socket *s=job(o)->child; s->kind=1; job(o)->child=0;
        if(o->kind==3) o->socket=0;
        return s->token;
    }
    case 25: return o->kind==5 && o->status==1 && job(o)->family==2 ? job(o)->result : FAIL;
    case 27:
        if(o->kind==5 && o->status==1 && job(o)->family==23) return endpoint6(job(o)->address,b);
        err(w,3,3); return 0;
    case 35: case 36: case 37:
        if(o->kind!=2 || o->status!=1 || (o->socket->kind!=5 && o->socket->kind!=6)) return op==37?0:FAIL;
        if(op==36) return ((uint32_t)o->addr[2]<<8)|o->addr[3];
        if(op==37) return o->socket->kind==6 ? endpoint6(o->addr,b) : 0;
        if(o->socket->kind!=5) return FAIL;
        return ((uint32_t)o->addr[4]<<24)|((uint32_t)o->addr[5]<<16)|((uint32_t)o->addr[6]<<8)|o->addr[7];
    case 17: return o->kind;
    default: return INVALID;
    }
}

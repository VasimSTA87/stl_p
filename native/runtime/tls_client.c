/*
 * STL native Windows x64 TLS client and server, compiled freestanding into a
 * position-independent text blob. No CRT or external runtime dependency.
 * All OS calls are indirect through the import table supplied by X64Emitter.
 * The Windows layout is explicit; tests use the same compiled source.
 */
#include <stdint.h>
#include <stddef.h>

#if !defined(__x86_64__) || !defined(__GNUC__)
#error x86-64 GCC-compatible compiler required for this runtime
#endif
#define WIN __attribute__((ms_abi))
#define ENTRY __attribute__((ms_abi, used, section(".text.stl_entry")))
#define CAP 65536u
#define LIMIT 16u
#define TAG UINT64_C(0xf000000000000000)
#define SEQ_MAX UINT64_C(0x0ffffffffffffffb)
#define FAIL UINT64_MAX
#define INVALID (UINT64_MAX-1)
#define CLEANUP (UINT64_MAX-2)
#define STATE (UINT64_MAX-3)
#define SEC_OK 0u
#define CONTINUE 0x00090312u
#define EXPIRED 0x00090317u
#define INCOMPLETE 0x80090318u
#define BUF_EMPTY 0u
#define BUF_DATA 1u
#define BUF_TOKEN 2u
#define BUF_EXTRA 5u
#define BUF_TRAILER 6u
#define BUF_HEADER 7u
#define BUF_ALERT 17u
#define REQUEST_FLAGS 0x0000c19cu /* stream, extended error, alloc, supplied creds, confidentiality, sequence, replay */
#define REQUIRED_FLAGS 0x00008010u /* stream + confidentiality */
#define SERVER_FLAGS 0x1811cu /* ASC_REQ_STREAM, EXTENDED_ERROR, ALLOCATE_MEMORY, confidentiality, sequence, replay */
#define SERVER_REQUIRED 0x10010u
#define TLS12 0x800u
#define TLS13 0x2000u
#define RENEGOTIATE 0x00090321u
#define CRED_FLAGS 0x00400430u /* strong crypto, revocation except root, auto validation, no default cert */
#define DISABLED_PROTOCOLS 0x33ffu /* old protocols + TLS 1.3 (client and server) */

typedef uint32_t Status;
typedef struct { uint64_t lo, hi; } Handle;
typedef struct { uint32_t len, type; void *ptr; } Buffer;
typedef struct { uint32_t version, count; Buffer *buffers; } Desc;
typedef struct { uint32_t header, trailer, max, buffers, block; } Sizes;
typedef struct { uint32_t protocol, cipher, cipher_bits, hash, hash_bits, exchange, exchange_bits; } Info;
typedef struct {
    uint32_t alpn_count; void *alpn; uint32_t disabled, crypto_count;
    void *crypto; uint32_t flags;
} Params;
typedef struct {
    uint32_t version, format, count; void *certs, *roots;
    uint32_t mapper_count; void *mappers;
    uint32_t lifespan, flags, params_count; Params *params;
} Credentials;

/* Prefix of CERT_CONTEXT and CRYPT_HASH_BLOB, Windows x64. */
typedef struct { uint32_t encoding; void *bytes; uint32_t size; void *info; } Certificate;
typedef struct { uint32_t size; unsigned char *bytes; } HashBlob;
_Static_assert(offsetof(Certificate,info)==24 && offsetof(HashBlob,bytes)==8,"Crypt32 ABI");

typedef struct {
    Status (WIN *acquire)(void*,const uint16_t*,uint32_t,void*,Credentials*,void*,void*,Handle*,int64_t*);
    Status (WIN *init)(Handle*,Handle*,const uint16_t*,uint32_t,uint32_t,uint32_t,Desc*,uint32_t,Handle*,Desc*,uint32_t*,int64_t*);
    Status (WIN *free_buffer)(void*);
    Status (WIN *delete_context)(Handle*);
    Status (WIN *free_credentials)(Handle*);
    Status (WIN *query)(Handle*,uint32_t,void*);
    Status (WIN *encrypt)(Handle*,uint32_t,Desc*,uint32_t);
    Status (WIN *decrypt)(Handle*,Desc*,uint32_t,uint32_t*);
    Status (WIN *control)(Handle*,Desc*);
    int (WIN *send)(uint64_t,const void*,int,int);
    int (WIN *recv)(uint64_t,void*,int,int);
    int (WIN *close)(uint64_t);
    int (WIN *wsa_error)(void);
    int (WIN *ioctl)(uint64_t,uint32_t,uint32_t*);
    int (WIN *setopt)(uint64_t,int,int,const void*,int);
    void* (WIN *alloc)(void*,size_t,uint32_t,uint32_t);
    int (WIN *release)(void*,size_t,uint32_t);
    uint32_t (WIN *last_error)(void);
    Status (WIN *accept_ctx)(Handle*,Handle*,Desc*,uint32_t,uint32_t,Handle*,Desc*,uint32_t*,int64_t*);
    void* (WIN *open_store)(uintptr_t,const uint16_t*);
    Certificate* (WIN *find_cert)(void*,uint32_t,uint32_t,uint32_t,const HashBlob*,void*);
    int (WIN *free_cert)(Certificate*);
    int (WIN *close_store)(void*,uint32_t);
    int (WIN *verify_time)(void*,void*);
} Api;

typedef struct {
    uint64_t token, socket;
    Handle cred, ctx;
    Certificate *certificate; /* non-null for inbound sessions */
    Sizes sizes;
    uint32_t rxlen, plainlen, plainpos, state, protocol;
    uint16_t name[254];
    unsigned char rx[CAP], tx[CAP], plain[CAP];
} Connection;

typedef struct {
    Api api;
    uint64_t seq;
    uint32_t error, domain;
    Connection *live[LIMIT];
} World;

_Static_assert(sizeof(Handle)==16 && sizeof(Buffer)==16 && sizeof(Desc)==16, "SSPI x64 ABI");
_Static_assert(sizeof(Sizes)==20 && sizeof(Info)==28, "attributes ABI");
_Static_assert(sizeof(Params)==40 && offsetof(Params,disabled)==16, "TLS_PARAMETERS x64 ABI");
_Static_assert(sizeof(Credentials)==72 && offsetof(Credentials,flags)==52 && offsetof(Credentials,params)==64, "SCH_CREDENTIALS x64 ABI");
_Static_assert(sizeof(Api)==192 && sizeof(World)==336 && offsetof(World,live)==208, "emitter world ABI");

/* Error domains: 0 success, 1 Winsock, 2 SSPI, 3 Win32, 4 STL guard.
 * State: 0 handshaking, 1 established, 2 verified close_notify, 3 faulted.
 */
static void error(World *w,uint32_t domain,uint32_t code) { w->domain=domain; w->error=code; }
static void sspi(World *w,Status status) { error(w,2,status); }
static void wsa(World *w) { error(w,1,(uint32_t)w->api.wsa_error()); }
static void zero(void *p,size_t n) { unsigned char *d=p; while(n--) *d++=0; }
static void copy(void *p,const void *q,size_t n) {
    /* All callers either use disjoint buffers or move the encrypted tail left. */
    unsigned char *d=p; const unsigned char *s=q;
    while(n--) *d++=*s++;
}
static int valid(const Handle *h) { return h->lo!=UINT64_MAX && h->hi!=UINT64_MAX; }
static int inside(const unsigned char *base,uint32_t size,const void *ptr,uint32_t n) {
    uintptr_t a=(uintptr_t)base,b=(uintptr_t)ptr;
    return b>=a && b-a<=size && n<=size-(b-a);
}
static int send_all(World *w,Connection *c,const void *p,uint32_t count) {
    const unsigned char *b=p;
    while(count) {
        int n=w->api.send(c->socket,b,(int)count,0);
        if(n<0) { wsa(w); return 0; }
        if(!n || (uint32_t)n>count) { error(w,4,2); return 0; }
        b+=n; count-=(uint32_t)n;
    }
    return 1;
}
static int receive_more(World *w,Connection *c) {
    if(c->rxlen>=CAP) { error(w,4,3); return 0; }
    uint32_t cap=CAP-c->rxlen;
    int n=w->api.recv(c->socket,c->rx+c->rxlen,(int)cap,0);
    if(n<0) { wsa(w); return 0; }
    if(!n) { error(w,4,1); return 0; } /* never call bare TCP EOF clean TLS EOF */
    if((uint32_t)n>cap) { error(w,4,4); return 0; }
    c->rxlen+=(uint32_t)n;
    return 1;
}
static int keep_extra(World *w,Connection *c,Buffer *b,uint32_t count) {
    uint32_t extra=0; int seen=0;
    for(uint32_t i=0;i<count;i++) if(b[i].type==BUF_EXTRA) {
        if(seen++ || b[i].len>c->rxlen) { error(w,4,4); return 0; }
        extra=b[i].len;
    }
    /* Schannel documents cbBuffer bytes of unprocessed trailing input.
     * Do not dereference the EXTRA pvBuffer, which may be unspecified. */
    if(extra) copy(c->rx,c->rx+c->rxlen-extra,extra);
    c->rxlen=extra;
    return 1;
}
static int configure(World *w,Connection *c,uint32_t send,uint32_t receive) {
    if(!send || !receive || send>INT32_MAX || receive>INT32_MAX) { error(w,4,6); return 0; }
    if(w->api.setopt(c->socket,0xffff,0x1005,&send,4)!=0) { wsa(w); return 0; }
    if(w->api.setopt(c->socket,0xffff,0x1006,&receive,4)!=0) { wsa(w); return 0; }
    return 1;
}
static int store_name(World *w,Connection *c,const uint16_t *name) {
    /* DNS names/Punycode or IPv4 certificate names. IPv6 transport is
     * supported by passing the DNS name used in certificate validation. */
    for(uint32_t i=0;i<254;i++) {
        uint16_t ch=name[i];
        if(!ch) {
            if(!i) break;
            c->name[i]=0; return 1;
        }
        if(ch!='.' && ch!='-' && !(ch>='a'&&ch<='z') &&
           !(ch>='A'&&ch<='Z') && !(ch>='0'&&ch<='9')) break;
        c->name[i]=ch;
    }
    error(w,4,5); return 0;
}
/* Return -1 on a fatal resource-release error, 0 on failed send, 1 ok.
 * The token supplied by Schannel is always freed, even on failure. */
static int output(World *w,Connection *c,Buffer *b,int transmit) {
    int ok=1;
    if((b->len && !b->ptr) || (b[1].len && !b[1].ptr)) { error(w,4,4); ok=0; }
    if(b->ptr && b->ptr==b[1].ptr) { error(w,4,4); ok=0; b[1].ptr=0; }
    if(ok && transmit && b->len) {
        if(b->type!=BUF_TOKEN || b->len>CAP) { error(w,4,4); ok=0; }
        else ok=send_all(w,c,b->ptr,b->len);
    }
    int freed=1;
    if(b->ptr && w->api.free_buffer(b->ptr)!=SEC_OK) freed=0;
    if(b[1].ptr && w->api.free_buffer(b[1].ptr)!=SEC_OK) freed=0;
    return freed?ok:-1;
}
/* A Windows store identifier only. Schannel retains control of the key. */
static int lookup(World *w,const uint16_t *id,Certificate **result) {
    unsigned char bytes[20]={0};
    for(unsigned i=0;i<40;i++) {
        unsigned ch=id[i],lower=ch|32u,v;
        if(ch>='0' && ch<='9') v=ch-'0';
        else if(lower>='a' && lower<='f') v=lower-'a'+10;
        else { error(w,4,11); return 0; }
        bytes[i/2]=(unsigned char)((bytes[i/2]<<4)|v);
    }
    if(id[40]) { error(w,4,11); return 0; }
    static const uint16_t my[]={'M','Y',0};
    void *store=w->api.open_store(0,my);
    if(!store) { error(w,3,w->api.last_error()); return 0; }
    HashBlob hash={20,bytes};
    *result=w->api.find_cert(store,0x10001,0,0x10000,&hash,0);
    if(!*result) error(w,3,w->api.last_error());
    if(!w->api.close_store(store,0)) return -1;
    if(!*result) return 0;
    int when=w->api.verify_time(0,(*result)->info);
    if(when) { error(w,4,when<0?12:13); return 0; }
    return 1;
}
static int acquire(World *w,Handle *handle,Certificate *cert,uint32_t protocol) {
    /* Windows 10 1809+ modern SCH_CREDENTIALS. Each entry point requires one specific protocol. */
    Params params; Credentials cred;
    zero(&params,sizeof params); zero(&cred,sizeof cred);
    params.disabled=protocol==TLS13?0x0fffu:DISABLED_PROTOCOLS;
    cred.version=5; cred.flags=CRED_FLAGS; cred.params_count=1; cred.params=&params;
    static const uint16_t package[]={'M','i','c','r','o','s','o','f','t',' ','U','n','i','f','i','e','d',' ','S','e','c','u','r','i','t','y',' ','P','r','o','t','o','c','o','l',' ','P','r','o','v','i','d','e','r',0};
    int64_t expiry=0;
    if(cert) {
        cred.count=1; cred.certs=&cert;
        cred.flags=0x00400000u;
    }
    Status st=w->api.acquire(0,package,cert?1:2,0,&cred,0,0,handle,&expiry);
    if(st!=SEC_OK) { sspi(w,st); return 0; }
    return 1;
}
static uint64_t ready(World *w,const uint16_t *id,uint32_t protocol) {
    Handle h={UINT64_MAX,UINT64_MAX};
    Certificate *cert=0;
    int ok=lookup(w,id,&cert);
    if(ok==1) {
        ok=acquire(w,&h,cert,protocol);
        if(ok && w->api.free_credentials(&h)!=SEC_OK) ok=-1;
    }
    if(cert && !w->api.free_cert(cert)) return CLEANUP;
    if(ok==1) error(w,0,0);
    return ok<0?CLEANUP:(uint64_t)ok;
}
static int handshake(World *w,Connection *c,uint32_t protocol,int resume) {
    int server=c->certificate!=0;
    int64_t expiry=0;
    Status st;
    if(!resume && !acquire(w,&c->cred,c->certificate,protocol)) return 0;
    int first=!resume;
    for(unsigned step=0;step<128;step++) {
        if((server || !first) && !c->rxlen && !(resume && step==0) && !receive_more(w,c)) return 0;
        Buffer in[2]={{c->rxlen,BUF_TOKEN,c->rx},{0,BUF_EMPTY,0}};
        Buffer out[2]={{0,BUF_TOKEN,0},{0,BUF_ALERT,0}};
        Desc input={0,2,in}, outdesc={0,2,out};
        uint32_t attrs=0;
        if(server) st=w->api.accept_ctx(&c->cred,first?0:&c->ctx,&input,SERVER_FLAGS,0,
                                        &c->ctx,&outdesc,&attrs,&expiry);
        else st=w->api.init(&c->cred,first?0:&c->ctx,c->name,REQUEST_FLAGS,0,0,
                       first?0:&input,0,&c->ctx,&outdesc,&attrs,&expiry);
        int sent=output(w,c,out,st==SEC_OK || st==CONTINUE);
        if(sent<0) return -1;
        if(!sent) return 0;
        if(st==INCOMPLETE && (server || !first)) {
            if(!receive_more(w,c)) return 0;
            continue;
        }
        if(st!=SEC_OK && st!=CONTINUE) { sspi(w,st); return 0; }
        if(!valid(&c->ctx)) { error(w,4,4); return 0; }
        if((server || !first) && !keep_extra(w,c,in,2)) return 0;
        first=0;
        if(st==SEC_OK) {
            uint32_t required=server?SERVER_REQUIRED:REQUIRED_FLAGS;
            if((attrs&required)!=required) { error(w,4,7); return 0; }
            Info info; zero(&info,sizeof info);
            st=w->api.query(&c->ctx,0x5a,&info); /* SECPKG_ATTR_CONNECTION_INFO */
            if(st!=SEC_OK) { sspi(w,st); return 0; }
            if(info.protocol!=(server?protocol>>1:protocol) || info.cipher_bits<128) { error(w,4,7); return 0; }
            st=w->api.query(&c->ctx,4,&c->sizes); /* SECPKG_ATTR_STREAM_SIZES */
            if(st!=SEC_OK) { sspi(w,st); return 0; }
            if(!c->sizes.max || c->sizes.buffers!=4 || c->sizes.header>CAP ||
               c->sizes.trailer>CAP-c->sizes.header || c->sizes.max>CAP-c->sizes.header-c->sizes.trailer) {
                error(w,4,4); return 0;
            }
            c->protocol=protocol /* normalized for both roles */; c->state=1;
            return 1;
        }
    }
    error(w,4,8); return 0;
}
static int release_connection(World *w,Connection *c) {
    int ok=1;
    if(valid(&c->ctx) && w->api.delete_context(&c->ctx)!=SEC_OK) ok=0;
    if(valid(&c->cred) && w->api.free_credentials(&c->cred)!=SEC_OK) ok=0;
    if(c->certificate && !w->api.free_cert(c->certificate)) ok=0;
    if(w->api.close(c->socket)!=0) ok=0;
    /* No key material or application data should retain lifetime in STL. */
    if(!w->api.release(c,0,0x8000)) ok=0; /* MEM_RELEASE */
    return ok;
}
static uint64_t open_tls(World *w,uint64_t socket,const uint16_t *name,uint32_t protocol,int server) {
    unsigned i;
    for(i=0;i<LIMIT && w->live[i];i++) {}
    if(i==LIMIT || w->seq==SEQ_MAX) {
        error(w,4,9);
        return w->api.close(socket)==0?0:CLEANUP;
    }
    Connection *c=w->api.alloc(0,sizeof(Connection),0x3000,4);
    if(!c) {
        error(w,3,w->api.last_error());
        return w->api.close(socket)==0?0:CLEANUP;
    }
    /* VirtualAlloc commits zero-filled pages. CredHandle/CtxtHandle have
     * a separate invalid sentinel, not zero (zero can be a valid handle). */
    c->socket=socket;
    c->cred.lo=c->cred.hi=c->ctx.lo=c->ctx.hi=UINT64_MAX;
    uint32_t blocking=0;
    int result=0;
    int selected=server?lookup(w,name,&c->certificate):store_name(w,c,name);
    if(selected<0) result=-1;
    if(selected==1) {
        if(w->api.ioctl(socket,0x8004667e,&blocking)!=0) wsa(w);
        else if(configure(w,c,10000,10000)) result=handshake(w,c,protocol,0);
    }
    if(result!=1) {
        if(!release_connection(w,c) || result<0) return CLEANUP;
        return 0;
    }
    c->token=TAG|++w->seq; w->live[i]=c; error(w,0,0);
    return c->token;
}
static uint64_t write_tls(World *w,Connection *c,const unsigned char *p,uint32_t total) {
    if(c->state!=1) return STATE;
    uint32_t left=total;
    while(left) {
        uint32_t n=left<c->sizes.max?left:c->sizes.max;
        unsigned char *data=c->tx+c->sizes.header,*tail=data+n;
        copy(data,p,n);
        Buffer b[4]={{c->sizes.header,BUF_HEADER,c->tx},{n,BUF_DATA,data},
            {c->sizes.trailer,BUF_TRAILER,tail},{0,BUF_EMPTY,0}};
        Desc d={0,4,b};
        Status st=w->api.encrypt(&c->ctx,0,&d,0);
        if(st!=SEC_OK) { sspi(w,st); goto failed; }
        if(b[0].type!=BUF_HEADER || b[1].type!=BUF_DATA || b[2].type!=BUF_TRAILER ||
           b[0].ptr!=c->tx || b[1].ptr!=data || b[2].ptr!=tail ||
           b[0].len>c->sizes.header || b[1].len!=n || b[2].len>c->sizes.trailer ||
           !b[0].len || !send_all(w,c,b[0].ptr,b[0].len) ||
           !send_all(w,c,b[1].ptr,b[1].len) || !send_all(w,c,b[2].ptr,b[2].len)) {
            if(!w->domain) error(w,4,4);
            goto failed;
        }
        p+=n; left-=n;
    }
    error(w,0,0); return total;
failed:
    c->state=3; return FAIL;
}
static uint64_t read_tls(World *w,Connection *c,unsigned char *p,uint32_t cap) {
    if(c->state==2) return 0;
    if(c->state!=1) return STATE;
    for(unsigned step=0;step<128;step++) {
        if(c->plainpos<c->plainlen) {
            uint32_t left=c->plainlen-c->plainpos,n=cap<left?cap:left;
            copy(p,c->plain+c->plainpos,n); c->plainpos+=n;
            error(w,0,0); return n;
        }
        c->plainpos=c->plainlen=0;
        if(!c->rxlen && !receive_more(w,c)) goto failed;
        Buffer b[4]={{c->rxlen,BUF_DATA,c->rx},{0,BUF_EMPTY,0},{0,BUF_EMPTY,0},{0,BUF_EMPTY,0}};
        Desc d={0,4,b};
        Status st=w->api.decrypt(&c->ctx,&d,0,0);
        if(st==INCOMPLETE) {
            if(!receive_more(w,c)) goto failed;
            continue;
        }
        if(st==EXPIRED) {
            c->rxlen=0; c->state=2; error(w,0,0); return 0;
        }
        /* TLS 1.3 uses this status for post-handshake messages. Feed
         * only the retained EXTRA suffix back through the existing context.
         * TLS 1.2 renegotiation and unexpected plaintext are rejected. */
        if(st==RENEGOTIATE && c->protocol==TLS13) {
            for(unsigned i=0;i<4;i++) if(b[i].type==BUF_DATA && b[i].len) {
                error(w,4,4); goto failed;
            }
            if(!keep_extra(w,c,b,4)) goto failed;
            int result=handshake(w,c,TLS13,1);
            if(result<0) return CLEANUP;
            if(!result) goto failed;
            continue;
        }
        if(st!=SEC_OK) { sspi(w,st); goto failed; }
        uint32_t before=c->rxlen;
        int seen=0;
        for(unsigned i=0;i<4;i++) if(b[i].type==BUF_DATA) {
            if(seen++ || b[i].len>CAP || (b[i].len && !inside(c->rx,before,b[i].ptr,b[i].len))) {
                error(w,4,4); goto failed;
            }
            if(b[i].len) copy(c->plain,b[i].ptr,b[i].len);
            c->plainlen=b[i].len;
        }
        if(!keep_extra(w,c,b,4)) goto failed;
        if(c->rxlen>=before) { error(w,4,2); goto failed; }
        if(c->plainlen) {
            uint32_t n=cap<c->plainlen?cap:c->plainlen;
            copy(p,c->plain,n); c->plainpos=n; error(w,0,0); return n;
        }
    }
    error(w,4,8);
failed:
    c->state=3; c->plainlen=c->plainpos=0; return FAIL;
}
static int shutdown_tls(World *w,Connection *c) {
    if(c->state==3) return 1; /* a failed context cannot emit a reliable alert */
    uint32_t command=1; /* SCHANNEL_SHUTDOWN */
    Buffer b={4,BUF_TOKEN,&command}; Desc input={0,1,&b};
    Status st=w->api.control(&c->ctx,&input);
    if(st!=SEC_OK) { sspi(w,st); return 0; }
    Buffer out[2]={{0,BUF_TOKEN,0},{0,BUF_ALERT,0}}; Desc result={0,2,out};
    uint32_t attrs=0; int64_t expiry=0;
    if(c->certificate) st=w->api.accept_ctx(&c->cred,&c->ctx,0,SERVER_FLAGS,0,&c->ctx,&result,&attrs,&expiry);
    else st=w->api.init(&c->cred,&c->ctx,c->name,REQUEST_FLAGS,0,0,0,0,&c->ctx,&result,&attrs,&expiry);
    int sent=output(w,c,out,st==SEC_OK || st==EXPIRED);
    if(sent<0) return -1;
    if(st!=SEC_OK && st!=EXPIRED) { sspi(w,st); return 0; }
    return sent;
}
static uint64_t close_index(World *w,unsigned i,int graceful) {
    Connection *c=w->live[i];
    int result=graceful?shutdown_tls(w,c):1;
    w->live[i]=0;
    if(!release_connection(w,c) || result<0) return CLEANUP;
    return (uint64_t)result;
}

/* Emitter ABI: RCX=world, RDX=operation, R8/R9/a stack word=args.
 * Critical cleanup and invalid state have distinct reserved results. */
ENTRY uint64_t stl_tls_dispatch(World *w,uint64_t op,uint64_t a,uint64_t b,uint64_t c) {
    if(op==0 || (op>=11 && op<=13))
        return open_tls(w,a,(const uint16_t*)(uintptr_t)b,op&1?TLS13:TLS12,op>=12);
    if(op==14 || op==15) return ready(w,(const uint16_t*)(uintptr_t)a,op==15?TLS13:TLS12);
    if(op==6) return w->error;
    if(op==7) return w->domain;
    if(op==5 || op==8) {
        uint64_t count=0;
        for(unsigned i=0;i<LIMIT;i++) if(w->live[i]) {
            if(op==8 && close_index(w,i,0)==CLEANUP) return CLEANUP;
            count++;
        }
        if(op==8) error(w,0,0);
        return count;
    }
    unsigned i;
    if((a>>60)!=15) return INVALID;
    for(i=0;i<LIMIT;i++) if(w->live[i] && w->live[i]->token==a) break;
    if(i==LIMIT) return INVALID;
    Connection *r=w->live[i];
    if(op==16) return r->certificate!=0;
    if(op==9) return r->protocol;
    if(op==10) return r->plainlen-r->plainpos;
    error(w,0,0);
    if(op==4) return close_index(w,i,1);
    if(op==3) {
        if(r->state!=1) return STATE;
        if(b>INT32_MAX || c>INT32_MAX) return INVALID;
        return configure(w,r,(uint32_t)b,(uint32_t)c);
    }
    if(c>INT32_MAX || (c && !b)) return INVALID;
    if(op==1 && c) return read_tls(w,r,(unsigned char*)(uintptr_t)b,(uint32_t)c);
    if(op==2) return write_tls(w,r,(const unsigned char*)(uintptr_t)b,(uint32_t)c);
    return INVALID;
}

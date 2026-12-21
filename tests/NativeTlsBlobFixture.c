/* Execute the exact checked-in TLS runtime bytes under Linux x86-64 using
 * Win64 ABI mock SSPI/WinSock/VirtualAlloc functions. The record encoding
 * in this fixture is deliberately synthetic, never a TLS implementation.
 */
#define _GNU_SOURCE
#include <assert.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include "../native/runtime/tls_client.c"

typedef uint64_t (WIN *Dispatch)(World*,uint64_t,uint64_t,uint64_t,uint64_t);
static unsigned want13, downgrade;
static unsigned allocs, releases, closes, credentials_freed, contexts_deleted, tokens_freed;
static unsigned init_calls, shutdown_called, fault_mode, send_fail, free_fail, decrypt_fault;
static uint64_t expected_socket;
static unsigned char wire[CAP], incoming[CAP];
static size_t wire_size,input_size,input_pos;
static uint16_t host[]={'e','x','a','m','p','l','e','.','c','o','m',0};
static uint16_t bad_host[]={'h','t','t','p',':','/',0};
static uint64_t word(const void *p) { return (uint64_t)(uintptr_t)p; }

static void token(Buffer *out,const char *text) {
    assert(out->type==BUF_TOKEN && out->len==0 && !out->ptr);
    size_t n=strlen(text);
    out->ptr=malloc(n); assert(out->ptr);
    memcpy(out->ptr,text,n); out->len=(uint32_t)n;
}
static int WIN fake_send(uint64_t s,const void *p,int n,int flags) {
    assert(s==expected_socket && !flags && n>0);
    if(send_fail) return -1;
    if(n>2) n=2; /* partial writes */
    assert(wire_size+(size_t)n<sizeof wire);
    memcpy(wire+wire_size,p,(size_t)n); wire_size+=(size_t)n; return n;
}
static int WIN fake_recv(uint64_t s,void *p,int n,int flags) {
    assert(s==expected_socket && !flags && n>0);
    size_t len=input_size-input_pos;
    if(!len) return 0;
    if(!input_pos) len=1; /* fragment the first server handshake */
    if(len>(size_t)n) len=(size_t)n;
    memcpy(p,incoming+input_pos,len); input_pos+=len; return (int)len;
}
static int WIN fake_close(uint64_t s) { assert(s==expected_socket); closes++; return 0; }
static int WIN fake_wsa(void) { return 10054; }
static uint32_t WIN fake_last_error(void) { return 8; }
static int WIN fake_ioctl(uint64_t s,uint32_t cmd,uint32_t *flag) {
    assert(s==expected_socket && cmd==0x8004667e && *flag==0); return 0;
}
static int WIN fake_setopt(uint64_t s,int level,int opt,const void *value,int len) {
    assert(s==expected_socket && level==0xffff && (opt==0x1005 || opt==0x1006) && len==4);
    uint32_t v=*(const uint32_t*)value; assert(v==10000 || v==1234 || v==5678); return 0;
}
static void* WIN fake_alloc(void *a,size_t n,uint32_t type,uint32_t protect) {
    assert(!a && n==sizeof(Connection) && type==0x3000 && protect==4);
    if(fault_mode==4) return NULL;
    allocs++; return calloc(1,n);
}
static int WIN fake_release(void *p,size_t n,uint32_t type) {
    assert(p && !n && type==0x8000); releases++; free(p); return 1;
}
static Certificate leaf;
static int cert_live,store_live,bad_time,missing;
static void *WIN fake_store(uintptr_t h,const uint16_t *name) {
    assert(!h && name[0]=='M' && name[1]=='Y' && !name[2] && !store_live);
    store_live=1; return &store_live;
}
static Certificate *WIN fake_find(void *store,uint32_t enc,uint32_t flags,uint32_t type,const HashBlob *hash,void *prev) {
    assert(store==&store_live && store_live && enc==0x10001 && !flags && type==0x10000 && !prev);
    assert(hash->size==20 && !cert_live);
    for(int i=0;i<20;i++) assert(hash->bytes[i]==0xab);
    if(missing) return NULL;
    cert_live=1; leaf.info=&leaf; return &leaf;
}
static int WIN fake_free_cert(Certificate *c) {
    assert(c==&leaf && cert_live && !store_live); cert_live=0; return 1;
}
static int WIN fake_close_store(void *s,uint32_t flags) {
    assert(s==&store_live && store_live && !flags); store_live=0; return 1;
}
static int WIN fake_time(void *now,void *info) {
    assert(!now && info==&leaf && cert_live); return bad_time;
}
static Status WIN fake_accept(Handle *cred,Handle *ctx,Desc *in,uint32_t flags,uint32_t rep,
    Handle *next,Desc *out,uint32_t *attrs,int64_t *expiry) {
    assert(cred->hi==0x8765432112345678ULL && cert_live && flags==0x1811c && !rep && expiry);
    assert(out->count==2 && out->buffers[1].type==BUF_ALERT);
    if(shutdown_called) {
        assert(ctx && ctx==next && !in);
        token(out->buffers,"CN"); shutdown_called=0; return EXPIRED;
    }
    assert(in && in->count==2 && in->buffers[0].type==BUF_TOKEN);
    Buffer *b=in->buffers;
    if(b->len<2) return INCOMPLETE;
    assert(!memcmp(b->ptr,ctx?"CF":"CH",2));
    if(b->len>2) b[1]=(Buffer){b->len-2,BUF_EXTRA,0};
    if(!ctx) {
        next->lo=0xdeadbeefcafebabeULL; next->hi=0;
        token(out->buffers,"SH"); return CONTINUE;
    }
    assert(ctx==next);
    *attrs=0x10010; return SEC_OK;
}
static Status WIN fake_acquire(void *principal,const uint16_t *pkg,uint32_t usage,
    void *logon,Credentials *cred,void *fn,void *arg,Handle *handle,int64_t *expiry) {
    assert(!principal && pkg[0]=='M' && pkg[8]=='t' && usage==(cert_live?1u:2u) && !logon && !fn && !arg && expiry);
    assert(cred->version==5 && !cred->format && cred->count==(uint32_t)cert_live && !cred->roots);
    if(cert_live) assert(*(Certificate**)cred->certs==&leaf);
    else assert(!cred->certs);
    assert(cred->flags==(cert_live?0x400000u:0x400430u) && cred->params_count==1 && cred->params);
    assert(cred->params->disabled==(want13?0xfff:0x33ff) && !cred->params->flags && !cred->params->alpn_count);
    assert(handle->lo==UINT64_MAX && handle->hi==UINT64_MAX);
    if(fault_mode==5) return 0x80090304;
    handle->lo=0; handle->hi=0x8765432112345678ULL;
    return SEC_OK;
}
static Status WIN fake_init(Handle *cred,Handle *ctx,const uint16_t *name,uint32_t flags,
    uint32_t reserved,uint32_t drep,Desc *in,uint32_t reserved2,Handle *outctx,
    Desc *out,uint32_t *attrs,int64_t *expiry) {
    assert(cred->lo==0 && cred->hi==0x8765432112345678ULL && name &&
           !memcmp(name,host,sizeof host) && flags==0xc19c && !reserved && !drep && !reserved2 && expiry);
    assert(out->version==0 && out->count==2 && out->buffers[1].type==BUF_ALERT && !out->buffers[1].ptr && !out->buffers[1].len && attrs);
    init_calls++;
    if(shutdown_called) {
        assert(ctx==outctx && !in);
        token(out->buffers,"CN"); shutdown_called=0; return EXPIRED;
    }
    if(!ctx) {
        assert(!in && outctx->lo==UINT64_MAX && outctx->hi==UINT64_MAX);
        outctx->lo=0xdeadbeefcafebabeULL; outctx->hi=0;
        token(out->buffers,"CH"); return CONTINUE;
    }
    assert(ctx==outctx && ctx->lo==0xdeadbeefcafebabeULL && ctx->hi==0);
    assert(in && in->version==0 && in->count==2 && in->buffers[0].type==BUF_TOKEN && in->buffers[1].type==BUF_EMPTY);
    if(in->buffers[0].len<2) return INCOMPLETE;
    assert(!memcmp(in->buffers[0].ptr,"SH",2));
    if(fault_mode==1) {
        token(out->buffers,"fatal");
        out->buffers[1].ptr=malloc(2); assert(out->buffers[1].ptr); out->buffers[1].len=2;
        return 0x80090325;
    }
    if(in->buffers[0].len>2) {
        in->buffers[1].type=BUF_EXTRA; in->buffers[1].len=in->buffers[0].len-2;
        in->buffers[1].ptr=NULL; /* cbBuffer, not pointer, governs the tail */
    }
    *attrs=REQUIRED_FLAGS; return SEC_OK;
}
static Status WIN fake_free_buffer(void *p) { assert(p); tokens_freed++; free(p); return free_fail?1:SEC_OK; }
static Status WIN fake_delete(Handle *h) { assert(h->lo==0xdeadbeefcafebabeULL && h->hi==0); contexts_deleted++; return SEC_OK; }
static Status WIN fake_free_cred(Handle *h) { assert(h->lo==0 && h->hi==0x8765432112345678ULL); credentials_freed++; return SEC_OK; }
static Status WIN fake_query(Handle *ctx,uint32_t attr,void *out) {
    assert(ctx->lo==0xdeadbeefcafebabeULL);
    if(attr==0x5a) {
        Info *i=out;
        i->protocol=fault_mode==2?0x80:want13 && !downgrade?TLS13:TLS12; if(cert_live) i->protocol>>=1; i->cipher_bits=fault_mode==3?64:128;
    } else {
        assert(attr==4);
        *(Sizes*)out=(Sizes){2,1,4,4,1};
    }
    return SEC_OK;
}
static Status WIN fake_encrypt(Handle *ctx,uint32_t qop,Desc *d,uint32_t sequence) {
    assert(ctx->lo==0xdeadbeefcafebabeULL && !qop && !sequence && d->version==0 && d->count==4);
    Buffer *b=d->buffers;
    assert(b[0].type==BUF_HEADER && b[0].len==2 && b[1].type==BUF_DATA && b[1].len<=4 &&
           b[2].type==BUF_TRAILER && b[2].len==1 && b[3].type==BUF_EMPTY);
    unsigned char *h=b[0].ptr,*p=b[1].ptr,*t=b[2].ptr;
    assert(p==h+2 && t==p+b[1].len);
    h[0]='E'; h[1]=(unsigned char)b[1].len; *t='T';
    for(uint32_t i=0;i<b[1].len;i++) p[i]^=0xa5;
    return SEC_OK;
}
static Status WIN fake_decrypt(Handle *ctx,Desc *d,uint32_t sequence,uint32_t *qop) {
    assert(ctx->lo==0xdeadbeefcafebabeULL && !sequence && !qop && d->version==0 && d->count==4);
    Buffer *b=d->buffers;
    assert(b[0].type==BUF_DATA && b[1].type==BUF_EMPTY && b[2].type==BUF_EMPTY && b[3].type==BUF_EMPTY);
    uint32_t len=b[0].len; unsigned char *p=b[0].ptr;
    if(len<2) return INCOMPLETE;
    if(p[0]=='Q') return EXPIRED;
    if(p[0]=='R' && want13) {
        b[0]=(Buffer){len-2,BUF_EXTRA,p+2}; return RENEGOTIATE;
    }
    if(p[0]=='R') return 0x00090321; /* renegotiation */
    if(p[0]=='I') return 0x8009030f; /* integrity failure */
    assert(p[0]=='D');
    uint32_t n=p[1];
    if(len<2+n) return INCOMPLETE;
    b[0]=(Buffer){2,BUF_HEADER,p};
    b[1]=(Buffer){n,BUF_DATA,p+2};
    if(decrypt_fault) b[1].ptr=wire; /* unexpected output pointer must be rejected */
    for(uint32_t i=0;i<n;i++) p[2+i]^=0xa5;
    if(len>2+n) b[2]=(Buffer){len-2-n,BUF_EXTRA,NULL};
    return SEC_OK;
}
static Status WIN fake_control(Handle *ctx,Desc *d) {
    assert(ctx->lo==0xdeadbeefcafebabeULL && d->version==0 && d->count==1);
    assert(d->buffers[0].type==BUF_TOKEN && d->buffers[0].len==4 && *(uint32_t*)d->buffers[0].ptr==1);
    shutdown_called=1; return SEC_OK;
}
static void reset(const unsigned char *data,size_t len,uint64_t socket) {
    assert(len<=sizeof incoming);
    memcpy(incoming,data,len); input_size=len; input_pos=0; expected_socket=socket;
    wire_size=0; init_calls=0; shutdown_called=0; fault_mode=0; send_fail=free_fail=decrypt_fault=0;
}
static uint64_t open_good(Dispatch run,World *w,const unsigned char *bytes,size_t n) {
    reset(bytes,n,0); /* SOCKET value 0 is valid */
    uint64_t t=run(w,0,0,word(host),0);
    assert((t>>60)==15 && init_calls==3 && !w->domain && wire_size==2 && !memcmp(wire,"CH",2));
    return t;
}
int main(int argc,char **argv) {
    assert(argc==2);
    FILE *f=fopen(argv[1],"rb"); assert(f);
    assert(!fseek(f,0,SEEK_END)); long size=ftell(f); assert(size>0);
    rewind(f);
    void *code=mmap(NULL,(size_t)size,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);
    assert(code!=MAP_FAILED && fread(code,1,(size_t)size,f)==(size_t)size);
    fclose(f); assert(!mprotect(code,(size_t)size,PROT_READ|PROT_EXEC));
    Dispatch run=(Dispatch)code;
    World w={.api={fake_acquire,fake_init,fake_free_buffer,fake_delete,fake_free_cred,
        fake_query,fake_encrypt,fake_decrypt,fake_control,fake_send,fake_recv,
        fake_close,fake_wsa,fake_ioctl,fake_setopt,fake_alloc,fake_release,fake_last_error,
        fake_accept,fake_store,fake_find,fake_free_cert,fake_close_store,fake_time}};
    const unsigned char server[]={'S','H','D',3,'a'^0xa5,'b'^0xa5,'c'^0xa5,'D',1,'d'^0xa5,'Q',0};
    uint64_t t=open_good(run,&w,server,sizeof server);
    assert(run(&w,5,0,0,0)==1 && run(&w,9,t,0,0)==TLS12);
    assert(run(&w,3,t,1234,5678)==1);
    const unsigned char msg[]="123456789";
    assert(run(&w,2,t,word(msg),9)==9);
    assert(wire_size==2+9+3*3 && wire[2]=='E' && wire[3]==4 && wire[4]==('1'^0xa5) && wire[8]=='T');
    unsigned char out[8]={0};
    assert(run(&w,1,t,word(out),1)==1 && out[0]=='a' && run(&w,10,t,0,0)==2);
    assert(run(&w,1,t,word(out+1),7)==2 && !memcmp(out,"abc",3));
    assert(run(&w,1,t,word(out+3),5)==1 && !memcmp(out,"abcd",4));
    assert(run(&w,1,t,word(out),8)==0 && run(&w,1,t,word(out),8)==0);
    assert(run(&w,2,t,word(msg),1)==STATE);
    assert(run(&w,4,t,0,0)==1 && !memcmp(wire+wire_size-2,"CN",2));
    assert(run(&w,4,t,0,0)==INVALID && run(&w,4,0xe000000000000001ULL,0,0)==INVALID);
    assert(allocs==1 && releases==1 && closes==1 && credentials_freed==1 && contexts_deleted==1 && tokens_freed==2);
    puts("PASS exact TLS blob: Win64 ABI, split handshake, EXTRA, partial writes, buffered plaintext and close_notify");

    const unsigned char hello[]={'S','H'};
    want13=1;
    const unsigned char ticket[]={'S','H','R',0,'S','H','D',1,42^0xa5,'Q',0};
    reset(ticket,sizeof ticket,88);
    t=run(&w,11,88,word(host),0);
    assert(t && run(&w,9,t,0,0)==TLS13 && run(&w,1,t,word(out),1)==1 && out[0]==42);
    assert(run(&w,4,t,0,0)==1);
    downgrade=1; reset(hello,sizeof hello,88);
    assert(run(&w,11,88,word(host),0)==0 && w.domain==4 && w.error==7);
    want13=downgrade=0;
    puts("PASS TLS 1.3 protocol policy, post-handshake re-entry and downgrade rejection");
    const uint32_t domain[]={0,2,4,4,3,2};
    const uint32_t errs[]={0,0x80090325,7,7,8,0x80090304};
    for(unsigned mode=1;mode<=5;mode++) {
        reset(hello,sizeof hello,0x123456788abcdef0ULL); fault_mode=mode;
        assert(run(&w,0,expected_socket,word(host),0)==0);
        assert(run(&w,5,0,0,0)==0 && run(&w,7,0,0,0)==domain[mode] && run(&w,6,0,0,0)==errs[mode]);
    }
    reset(hello,sizeof hello,0); assert(run(&w,0,0,word(bad_host),0)==0 && w.domain==4 && w.error==5);
    t=open_good(run,&w,hello,sizeof hello);
    assert(run(&w,1,t,word(out),8)==FAIL && w.domain==4 && w.error==1);
    assert(run(&w,1,t,word(out),8)==STATE && run(&w,4,t,0,0)==1);
    const unsigned char bad_records[][4]={{'S','H','R',0},{'S','H','I',0}};
    for(unsigned i=0;i<2;i++) {
        t=open_good(run,&w,bad_records[i],4);
        assert(run(&w,1,t,word(out),8)==FAIL && w.domain==2);
        assert(w.error==(i?0x8009030f:0x00090321) && run(&w,4,t,0,0)==1);
    }
    t=open_good(run,&w,server,sizeof server); decrypt_fault=1;
    assert(run(&w,1,t,word(out),8)==FAIL && w.domain==4 && w.error==4 && run(&w,4,t,0,0)==1);
    t=open_good(run,&w,hello,sizeof hello); send_fail=1;
    assert(run(&w,2,t,word(msg),1)==FAIL && w.domain==1 && w.error==10054);
    assert(run(&w,2,t,word(msg),1)==STATE && run(&w,4,t,0,0)==1);
    reset(hello,sizeof hello,0); free_fail=1;
    assert(run(&w,0,0,word(host),0)==CLEANUP);
    puts("PASS error domains, validation policy, no downgrade, auth rejection, truncated stream, renegotiation, cleanup");

    for(unsigned i=0;i<LIMIT;i++) { uint64_t x=open_good(run,&w,hello,sizeof hello); assert(x!=t); t=x; }
    reset(hello,sizeof hello,0);
    assert(run(&w,0,0,word(host),0)==0 && w.domain==4 && w.error==9 && run(&w,5,0,0,0)==LIMIT);
    assert(run(&w,8,0,0,0)==LIMIT && run(&w,5,0,0,0)==0 && allocs==releases && run(&w,4,t,0,0)==INVALID);
    puts("PASS distinct TLS tokens, full 16-slot registry, consumption on failure, close-all");
    uint16_t id[42]={0};
    for(int i=0;i<40;i++) id[i]=i%2?'B':'a';
    reset(hello,sizeof hello,9);
    unsigned before=closes;
    assert(!run(&w,14,word(host),0,0) && w.domain==4 && w.error==11);
    id[40]='a'; assert(!run(&w,15,word(id),0,0) && w.error==11); id[40]=0;
    id[39]='z'; assert(!run(&w,12,9,word(id),0) && w.error==11); id[39]='b';
    missing=1; assert(!run(&w,14,word(id),0,0) && w.domain==3 && w.error==8); missing=0;
    bad_time=-1; assert(!run(&w,14,word(id),0,0) && w.error==12);
    bad_time=1; assert(!run(&w,14,word(id),0,0) && w.error==13); bad_time=0;
    fault_mode=5; assert(!run(&w,12,9,word(id),0) && w.domain==2 && !cert_live);
    assert(closes==before+2 && !wire_size && !input_pos);
    const unsigned char peer[]={'C','H','C','F','D',1,'x'^0xa5};
    for(unsigned version=0;version<=1;version++) {
        want13=version;
        reset(peer,sizeof peer,9);
        assert(run(&w,14+version,word(id),0,0)==1 && !cert_live && !w.domain);
        t=run(&w,12+version,9,word(id),0);
        assert((t>>60)==15 && cert_live && run(&w,16,t,0,0)==1);
        assert(run(&w,9,t,0,0)==(version?TLS13:TLS12));
        assert(run(&w,1,t,word(out),8)==1 && *out=='x');
        assert(run(&w,4,t,0,0)==1 && !cert_live && !store_live);
        assert(wire_size==4 && !memcmp(wire,"SHCN",4));
    }
    reset(peer,sizeof peer,9); downgrade=1;
    assert(!run(&w,13,9,word(id),0) && w.domain==4 && w.error==7);
    assert(!cert_live && !store_live && allocs==releases && !run(&w,5,0,0,0));
    puts("PASS inbound TLS 1.2/1.3, store selection, time, credential failure, fragmented hello, extra, shutdown, downgrade");
    assert(!munmap(code,(size_t)size));
    return 0;
}

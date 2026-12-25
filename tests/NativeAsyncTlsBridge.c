/* Run both generated blobs, with worker execution on a separate pthread.
 * Gate execution until dequeue to expose lifetime bugs deterministically. */
#define main async_fixture_main
#include "NativeAsyncBlobFixture.c"
#undef main
#include <pthread.h>
extern const void *provider(uint64_t,int,int);
extern void verify_provider(void);
extern void verify_write(void);
int WIN transport_close(uint64_t h) { return fake_close_socket(h); }
static pthread_t thread;
static Worker work;
static void *argument;
static int pending, running;
static void *run_worker(void *arg) { assert(!work(arg)); return NULL; }
static void *WIN spawn(void *sec,size_t stack,Worker fn,void *arg,uint32_t flags,void *id) {
    assert(!sec && !stack && fn && arg && !flags && !id && !pending);
    pending=1; work=fn; argument=arg; return arg;
}
static int WIN collect(void *p,uint32_t *bytes,uintptr_t *key,Overlapped **ov,uint32_t timeout) {
    if(pending) {
        pending=0;
        assert(!pthread_create(&thread,NULL,run_worker,argument));
        assert(!pthread_join(thread,NULL)); running=1;
    }
    return fake_dequeue(p,bytes,key,ov,timeout);
}
static uint32_t WIN joined(void *h,uint32_t timeout) {
    assert(running && h==argument && timeout==30000); running=0; return 0;
}
static void *load_blob(const char *path) {
    FILE *f=fopen(path,"rb"); assert(f); assert(!fseek(f,0,SEEK_END));
    long n=ftell(f); assert(n>0); rewind(f);
    void *mem=mmap(0,n,PROT_READ|PROT_WRITE,MAP_PRIVATE|MAP_ANONYMOUS,-1,0);
    assert(mem!=MAP_FAILED && fread(mem,1,n,f)==(size_t)n);
    fclose(f); assert(!mprotect(mem,n,PROT_READ|PROT_EXEC)); return mem;
}
int main(int argc,char **argv) {
    assert(argc==3);
    Dispatch d=(Dispatch)load_blob(argv[1]);
    World w=new_world();
    w.tls=(TlsDispatch)load_blob(argv[2]);
    w.api.thread=spawn; w.api.post=post_job; w.api.join=joined;
    w.api.close_handle=close_job; w.api.dequeue=collect;
#define D31(op,a,b,c) d(&w,op,a,b,c)
    for(unsigned i=0;i<8;i++) {
        uint16_t host[]={'e','x','a','m','p','l','e','.','c','o','m',0};
        uint64_t h=i?UINT64_C(0x1234567800000000)+i:0;
        w.template_api=provider(h,i>=6?i-4:i==1,i==2);
        uint64_t s=D31(0,h,1,0);
        assert(s && !D31(45,s,0,0));
        uint16_t id[41]={0};
        for(int k=0;k<40;k++) id[k]=k%2?'b':'A';
        uint64_t op=D31(i>=6?i+42:i==1?39:38,s,word(i>=6?id:host),0);
        id[0]='?';
        host[0]='?';
        assert(op && D31(17,op,0,0)==6 && !D31(10,s,0,0));
        assert(!D31(1,s,0,0) && !D31(46,s,1,0));
        if(i==3) assert(D31(8,op,0,0));
        if(i==4) { assert(D31(15,0,0,0)==1); continue; }
        assert(D31(3,5000,0,0)==op && D31(16,op,0,0)==s);
        if(i==2 || i==3) {
            assert(D31(4,op,0,0)==i && D31(43,op,0,0)==i);
            assert(D31(6,op,0,0)==(i==2?0x80090325u:995u));
            assert(D31(9,op,0,0)==1 && !D31(1,s,0,0) && !D31(2,s,1,0));
            assert(D31(10,s,0,0)==1); continue;
        }
        assert(D31(4,op,0,0)==1 && D31(9,op,0,0)==1);
        assert(D31(41,s,0,0)==((i==1 || i==7)?8192:2048) && D31(44,s,1234,5678)==1);
        char data[]="abc";
        op=D31(45,s,word(data),3); memset(data,0,3);
        assert(op && D31(3,100,0,0)==op && D31(5,op,0,0)==3);
        verify_write();
        assert(D31(9,op,0,0)==1);
        op=D31(46,s,1,0);
        if(i==5) { assert(D31(15,0,0,0)==1); continue; }
        assert(D31(3,100,0,0)==op && D31(7,op,word(data),1)==1 && data[0]=='a');
        assert(D31(9,op,0,0)==1 && D31(42,s,0,0)==2);
        op=D31(2,s,2,0);
        assert(D31(3,100,0,0)==op && D31(7,op,word(data+1),2)==2 && !memcmp(data,"abc",3));
        assert(D31(9,op,0,0)==1);
        op=D31(40,s,0,0);
        assert(D31(3,100,0,0)==op && D31(4,op,0,0)==1 && D31(9,op,0,0)==1);
        assert(!D31(1,s,0,0) && D31(10,s,0,0)==1);
    }
    assert(!D31(15,0,0,0) && !nr && !pending && !running && closes==8);
    assert(allocs==frees && ports==port_closes);
    verify_provider();
    puts("PASS paired TLS/IOCP machine code, worker handoff, private buffers, protocol, auth rejection, discard, shutdown and cleanup");
}

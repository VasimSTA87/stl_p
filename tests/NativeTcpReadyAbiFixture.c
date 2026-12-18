/* Independent Linux x86-64 Win64-ABI mirror fixture.
   No generated PE or C# compiler is executed. All socket traffic is local. */
#define _POSIX_C_SOURCE 200809L
#include <arpa/inet.h>
#include <assert.h>
#include <errno.h>
#include <fcntl.h>
#include <netdb.h>
#include <netinet/tcp.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <unistd.h>
#define ABI __attribute__((ms_abi))
#define TAG UINT64_C(0x1234567800000000)
typedef struct { uint64_t handle; uint32_t mask, ready; } record;
typedef struct { uint32_t count,padding; uint64_t sockets[64]; } win_set;
typedef struct { int32_t sec,usec; } win_time;
typedef struct info {
    int32_t flags,family,type,protocol;
    uint64_t len;
    uint16_t *canon;
    struct sockaddr_in *addr;
    struct info *next;
} info;
_Static_assert(sizeof(record)==16 && sizeof(win_set)==520 && sizeof(win_time)==8, "Win64 layouts");
_Static_assert(sizeof(info)==48 && offsetof(info,addr)==32 && offsetof(info,next)==40, "ADDRINFOW layout");
extern int64_t mirror_poll(record*,uint64_t,uint64_t);
extern int64_t mirror_resolve(const uint16_t*,uint32_t*,uint64_t);
extern int64_t mirror_control(uint64_t,int,int);
extern int mirror_last_error(void);
static int sockets[64], fail_select, freed, error_calls, expected_ms;
static int fd(uint64_t h) {
    assert((h & UINT64_C(0xffffffff00000000))==TAG && (uint32_t)h<64);
    return sockets[(uint32_t)h];
}
ABI int fake_error(void) { ++error_calls; return errno; }
static void build_set(win_set *w,fd_set *p,int *max) {
    FD_ZERO(p);
    if (!w) return;
    assert(w->count>0 && w->count<=64 && !w->padding);
    for (unsigned i=0;i<w->count;i++) {
        int f=fd(w->sockets[i]);
        assert(f>=0 && f<FD_SETSIZE);
        FD_SET(f,p);
        if(f>*max) *max=f;
    }
}
static void reduce(win_set *w,fd_set *p) {
    if (!w) return;
    unsigned n=0;
    for (unsigned i=0;i<w->count;i++)
        if(FD_ISSET(fd(w->sockets[i]),p)) w->sockets[n++]=w->sockets[i];
    w->count=n;
}
ABI int fake_select(int ignored,win_set *read,win_set *write,win_set *except,win_time *t) {
    assert(!ignored && (read || write || except));
    if (expected_ms<0) assert(!t);
    else assert(t && t->sec==expected_ms/1000 && t->usec==expected_ms%1000*1000);
    if (fail_select) { errno=EIO; return -1; }
    fd_set r,w,e;
    int max=-1;
    build_set(read,&r,&max); build_set(write,&w,&max); build_set(except,&e,&max);
    struct timeval tv={t?t->sec:0,t?t->usec:0};
    int n=select(max+1,read?&r:NULL,write?&w:NULL,except?&e:NULL,t?&tv:NULL);
    if (n>=0) { reduce(read,&r); reduce(write,&w); reduce(except,&e); }
    return n;
}
ABI int fake_isset(uint64_t h,const win_set *s) {
    assert(s->count<=64);
    for (unsigned i=0;i<s->count;i++) if(s->sockets[i]==h) return 1;
    return 0;
}
ABI int fake_ioctl(uint64_t h,uint32_t op,uint32_t *value) {
    assert(op==0x8004667eU || op==0x4004667fU);
    if (op==0x8004667eU) {
        assert(*value<=1);
        int mode=fcntl(fd(h),F_GETFL);
        return fcntl(fd(h),F_SETFL,*value?mode|O_NONBLOCK:mode&~O_NONBLOCK);
    }
    int n=0;
    int r=ioctl(fd(h),FIONREAD,&n);
    if (!r) *value=(uint32_t)n;
    return r;
}
ABI int fake_getopt(uint64_t h,int level,int opt,int *value,uint32_t *len) {
    assert(level==0xffff && opt==0x1007 && *len==4);
    return getsockopt(fd(h),SOL_SOCKET,SO_ERROR,value,len);
}
ABI int fake_setopt(uint64_t h,int level,int opt,uint32_t *value,int len) {
    assert(len==4 && *value<=1);
    assert((level==6 && opt==1) || (level==0xffff && opt==8));
    int native_level=level==6?IPPROTO_TCP:SOL_SOCKET;
    int native_opt=level==6?TCP_NODELAY:SO_KEEPALIVE;
    return setsockopt(fd(h),native_level,native_opt,value,(socklen_t)len);
}
static info *entry(int family,uint32_t addr,int valid) {
    info *n=calloc(1,sizeof(*n));
    assert(n);
    n->family=family;
    if(valid) {
        n->len=16;
        n->addr=calloc(1,16);
        assert(n->addr);
        n->addr->sin_family=AF_INET;
        n->addr->sin_addr.s_addr=htonl(addr);
    }
    return n;
}
ABI int fake_resolve(const uint16_t *host,const uint16_t *service,const info *hints,info **out) {
    assert(host && !service && hints->family==2 && hints->type==1 && hints->protocol==6);
    assert(!hints->flags && !hints->len && !hints->canon && !hints->addr && !hints->next && !*out);
    if (host[0]=='!') return 11001;
    if (host[0]=='?') { *out=entry(23,0,0); return 0; }
    if (host[0]=='*') {
        *out=entry(23,0,0); /* malformed/unusable nodes must be skipped */
        (*out)->next=entry(2,0,0);
        (*out)->next->next=entry(2,0xffffffffU,1);
        (*out)->next->next->next=entry(2,0,1);
        (*out)->next->next->next->next=entry(2,0x01020304U,1);
        return 0;
    }
    char text[64];
    unsigned i=0;
    while(host[i]) { assert(i<sizeof(text)-1 && host[i]<128); text[i]=(char)host[i]; i++; }
    text[i]=0;
    struct addrinfo ai={0},*actual=NULL;
    ai.ai_family=AF_INET; ai.ai_socktype=SOCK_STREAM; ai.ai_protocol=IPPROTO_TCP; ai.ai_flags=AI_NUMERICHOST;
    assert(!getaddrinfo(text,NULL,&ai,&actual));
    *out=entry(2,ntohl(((struct sockaddr_in*)actual->ai_addr)->sin_addr.s_addr),1);
    freeaddrinfo(actual);
    return 0;
}
ABI void fake_free(info *n) {
    ++freed;
    while(n) { info *next=n->next; free(n->addr); free(n); n=next; }
}
int main(void) {
    int server=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);
    struct sockaddr_in addr={0};
    addr.sin_family=AF_INET; addr.sin_addr.s_addr=htonl(INADDR_LOOPBACK);
    assert(server>=0 && !bind(server,(struct sockaddr*)&addr,sizeof(addr)) && !listen(server,8));
    socklen_t len=sizeof(addr);
    assert(!getsockname(server,(struct sockaddr*)&addr,&len));
    int client=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);
    assert(client>=0 && !connect(client,(struct sockaddr*)&addr,sizeof(addr)));
    int peer=accept(server,NULL,NULL);
    assert(peer>=0);
    sockets[0]=peer; sockets[1]=client;
    assert(mirror_control(TAG,0,0)==1 && (fcntl(peer,F_GETFL)&O_NONBLOCK));
    assert(mirror_control(TAG|1,3,1)==1 && mirror_control(TAG|1,4,1)==1);
    assert(mirror_control(TAG|1,2,0)==0);
    assert(mirror_control(TAG,1,0)==0);
    record rows[2]={{TAG,1,99},{TAG|1,2,99}};
    expected_ms=0;
    assert(mirror_poll(rows,2,0)==1 && rows[0].ready==0 && rows[1].ready==2);
    rows[1].mask=1; expected_ms=15;
    assert(mirror_poll(rows,2,15)==0 && rows[0].ready==0 && rows[1].ready==0);
    char value='Q';
    assert(send(client,&value,1,0)==1);
    rows[0].mask=3; rows[1].mask=2;
    // A long timeout must be translated to seconds plus microseconds, but
    // actual ready descriptors make this call return immediately.
    expected_ms=2501;
    assert(mirror_poll(rows,2,2501)==2 && rows[0].ready==3 && rows[1].ready==2);
    assert(rows[0].handle==TAG && rows[0].mask==3);
    assert(mirror_control(TAG,1,0)==1 && recv(peer,&value,1,0)==1 && value=='Q');
    expected_ms=-1;
    assert(mirror_poll(rows,2,UINT32_MAX)==2 && rows[0].ready==2);
    fail_select=1; expected_ms=0;
    rows[0].ready=99; rows[1].ready=98;
    assert(mirror_poll(rows,2,0)==-1 && mirror_last_error()==EIO);
    assert(rows[0].ready==99 && rows[1].ready==98);
    fail_select=0;
    rows[1].handle=TAG;
    assert(mirror_poll(rows,2,0)==-1);
    rows[1].handle=TAG|1;
    rows[1].mask=8;
    assert(mirror_poll(rows,2,0)==-1);
    assert(shutdown(client,SHUT_WR)==0);
    rows[0].mask=1; rows[1].mask=2;
    expected_ms=1000;
    assert(mirror_poll(rows,2,1000)==2 && rows[0].ready==1 && recv(peer,&value,1,0)==0);
    assert(mirror_control(TAG,0,1)==1 && !(fcntl(peer,F_GETFL)&O_NONBLOCK));
    close(peer); close(client); close(server);

    // Max-size Winsock fd_set, not POSIX fd_set bitmaps. Every socket has
    // writable data; the mirror must return 64 unique records, not overflow.
    record many[64];
    int opposite[64];
    for (int i=0;i<64;i++) {
        int pair[2];
        assert(socketpair(AF_UNIX,SOCK_STREAM,0,pair)==0);
        sockets[i]=pair[0]; opposite[i]=pair[1];
        many[i]=(record){TAG|(uint64_t)i,2,99};
    }
    expected_ms=0;
    assert(mirror_poll(many,64,0)==64);
    for (int i=0;i<64;i++) { assert(many[i].ready==2); close(sockets[i]); close(opposite[i]); }

    const uint16_t numeric[]={'1','2','7','.','0','.','0','.','1',0};
    const uint16_t multiple[]={'*',0}, invalid[]={'!',0}, none[]={'?',0};
    uint32_t result[4]={0,0,0,0xfeedcafe};
    assert(mirror_resolve(numeric,result,1)==1 && result[0]==0x7f000001U && freed==1);
    assert(mirror_resolve(multiple,result,2)==2 && result[0]==UINT32_MAX && result[1]==0 && freed==2);
    assert(mirror_resolve(multiple,result,3)==3 && result[2]==0x01020304 && result[3]==0xfeedcafe && freed==3);
    int old_calls=error_calls;
    assert(mirror_resolve(invalid,result,3)==-1 && mirror_last_error()==11001 && freed==3 && error_calls==old_calls);
    assert(mirror_resolve(none,result,3)==-1 && mirror_last_error()==11004 && freed==4);
    puts("PASS readiness ABI mirror: real TCP, masks, Win64 fd_set/timeval, 64 sockets, nonblocking/options, DNS list, error and capacity handling");
    return 0;
}

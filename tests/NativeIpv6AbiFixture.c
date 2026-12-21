/* Linux IPv6 integration of handwritten Win64 ABI mirror. No Windows PE. */
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <assert.h>
#include <errno.h>
#include <netdb.h>
#include <poll.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>
#define ABI __attribute__((ms_abi))
#define TAG UINT64_C(0x1234567800000000)
#define TOKEN UINT64_C(0xc000000000000000)
typedef struct { unsigned char ip[16]; uint16_t port, reserved; uint32_t scope; } Endpoint;
typedef struct { uint16_t family, port; uint32_t flow; unsigned char ip[16]; uint32_t scope; } WinAddr;
typedef struct { uint64_t token, handle; uint32_t kind, valid, ipv4, port, family, padding; Endpoint sender; } Slot;
_Static_assert(sizeof(WinAddr)==28 && offsetof(WinAddr,scope)==24,"Windows sockaddr_in6");
_Static_assert(sizeof(Endpoint)==24 && offsetof(Endpoint,scope)==20,"endpoint");
_Static_assert(sizeof(Slot)==64 && offsetof(Slot,family)==32 && offsetof(Slot,sender)==40,"registry");
Slot slots[64];
static int zero_fd=-1, used_zero, bad_address;
extern uint64_t mirror_open6(int);
extern int mirror_v6only(uint64_t,int);
extern int mirror_bind6(uint64_t,const Endpoint*), mirror_local6(uint64_t,Endpoint*);
extern int mirror_send6(uint64_t,const void*,int,const Endpoint*);
extern int mirror_recv6(uint64_t,void*,int,Endpoint*);
extern Slot *mirror_find6(uint64_t,int,int);
extern int mirror_mark6(Slot*,uint64_t*);

static int fdof(uint64_t h) {
    if(!h) { assert(zero_fd>=0); return zero_fd; }
    assert((h & UINT64_C(0xffffffff00000000))==TAG);
    return (int)(uint32_t)h;
}
static uint64_t wrap(int fd) {
    if(fd<0) return UINT64_MAX;
    if(!used_zero) { used_zero=1; zero_fd=fd; return 0; }
    return TAG|(uint32_t)fd;
}
static struct sockaddr_in6 linuxaddr(const WinAddr *a,int len) {
    assert(len==28 && a->family==23 && !a->flow);
    struct sockaddr_in6 result={.sin6_family=AF_INET6,.sin6_port=a->port,.sin6_scope_id=a->scope};
    memcpy(&result.sin6_addr,a->ip,16);
    return result;
}
static void winaddr(WinAddr *out,const struct sockaddr_in6 *a,int *n) {
    assert(*n==28 && a->sin6_family==AF_INET6);
    *out=(WinAddr){.family=23,.port=a->sin6_port,.flow=a->sin6_flowinfo,.scope=a->sin6_scope_id};
    memcpy(out->ip,&a->sin6_addr,16); *n=bad_address?16:28;
}
ABI uint64_t fake_open6(int family,int kind,int proto,void *info,uint32_t group,uint32_t flags) {
    assert(family==23 && ((kind==2 && proto==17)||(kind==1 && proto==6)) && !info && !group && flags==0x81);
    int fd=socket(AF_INET6,kind==2?SOCK_DGRAM:SOCK_STREAM,proto);
    if(fd>=0) { int yes=1; assert(!setsockopt(fd,IPPROTO_IPV6,IPV6_V6ONLY,&yes,sizeof(yes))); }
    return wrap(fd);
}
ABI int fake_bind6(uint64_t h,const WinAddr *a,int len) {
    struct sockaddr_in6 p=linuxaddr(a,len);
    return bind(fdof(h),(const struct sockaddr*)&p,sizeof(p));
}
ABI int fake_local6(uint64_t h,WinAddr *a,int *len) {
    struct sockaddr_in6 p={0}; socklen_t n=sizeof(p);
    int r=getsockname(fdof(h),(struct sockaddr*)&p,&n);
    if(!r) winaddr(a,&p,len);
    return r;
}
ABI int fake_v6only(uint64_t h,int level,int opt,const int *value,int len) {
    assert(level==41 && opt==27 && len==4 && (*value==0||*value==1));
    return setsockopt(fdof(h),IPPROTO_IPV6,IPV6_V6ONLY,value,sizeof(*value));
}
ABI int fake_send6(uint64_t h,const void *p,int count,int flags,const WinAddr *a,int len) {
    assert(!flags && count>=0);
    struct sockaddr_in6 to=linuxaddr(a,len);
    return (int)sendto(fdof(h),p,(size_t)count,0,(const struct sockaddr*)&to,sizeof(to));
}
ABI int fake_recv6(uint64_t h,void *p,int count,int flags,WinAddr *a,int *len) {
    assert(!flags && count>0 && *len==28);
    struct sockaddr_in6 from={0}; socklen_t n=sizeof(from);
    int r=(int)recvfrom(fdof(h),p,(size_t)count,MSG_TRUNC|MSG_DONTWAIT,(struct sockaddr*)&from,&n);
    if(r>count) { errno=EMSGSIZE; return -1; }
    if(r>=0) winaddr(a,&from,len);
    return r;
}
static void ready(int fd) { struct pollfd p={fd,POLLIN,0}; assert(poll(&p,1,2000)==1 && (p.revents&POLLIN)); }
static Endpoint endpoint(const char *text,uint16_t port,uint32_t scope) {
    Endpoint p={.port=port,.scope=scope}; assert(inet_pton(AF_INET6,text,p.ip)==1); return p;
}
int main(void) {
    uint64_t a=mirror_open6(2), b=mirror_open6(2);
    assert(a==0 && b!=UINT64_MAX && b>UINT32_MAX);
    Endpoint local=endpoint("::1",0,0), at=local, bt=local, from={0}, prev;
    assert(!mirror_bind6(a,&local) && !mirror_bind6(b,&local));
    assert(!mirror_local6(a,&at) && !mirror_local6(b,&bt));
    assert(at.port && bt.port && !at.reserved && !bt.reserved);
    assert(!memcmp(at.ip,local.ip,16) && !memcmp(bt.ip,local.ip,16));
    unsigned char p[4]={0,1,2,255}, q[4]={0};
    assert(mirror_recv6(b,q,4,&from)==-1 && errno==EAGAIN);
    assert(mirror_send6(a,p,4,&bt)==4);
    ready(fdof(b)); assert(mirror_recv6(b,q,4,&from)==4 && !memcmp(p,q,4));
    assert(!memcmp(&from,&at,sizeof(at)));
    assert(mirror_send6(a,p,0,&bt)==0);
    ready(fdof(b)); assert(mirror_recv6(b,q,4,&from)==0 && !memcmp(&from,&at,sizeof(at)));
    prev=from;
    assert(mirror_send6(a,p,4,&bt)==4);
    ready(fdof(b)); assert(mirror_recv6(b,q,1,&from)==-1 && errno==EMSGSIZE);
    assert(!memcmp(&from,&prev,sizeof(prev)));
    bad_address=1;
    assert(mirror_send6(a,p,1,&bt)==1);
    ready(fdof(b)); assert(mirror_recv6(b,q,4,&from)==-2 && !memcmp(&from,&prev,sizeof(prev)));
    bad_address=0;
    close(fdof(a)); close(fdof(b));
    puts("PASS real IPv6 datagrams, 5th/6th Win64 arguments, empty/truncated receives, full and zero handles");

    uint64_t server=mirror_open6(1);
    Endpoint any=endpoint("::",0,0);
    assert(server!=UINT64_MAX && !mirror_v6only(server,0) && !mirror_bind6(server,&any));
    assert(!listen(fdof(server),2) && !mirror_local6(server,&any) && any.port);
    int c=socket(AF_INET,SOCK_STREAM,0);
    struct sockaddr_in v4={.sin_family=AF_INET,.sin_port=htons(any.port),.sin_addr={htonl(INADDR_LOOPBACK)}};
    assert(c>=0 && !connect(c,(struct sockaddr*)&v4,sizeof(v4)));
    ready(fdof(server));
    struct sockaddr_in6 peer={0}; socklen_t n=sizeof(peer);
    int accepted=accept(fdof(server),(struct sockaddr*)&peer,&n);
    assert(accepted>=0 && IN6_IS_ADDR_V4MAPPED(&peer.sin6_addr));
    assert(send(c,p,4,0)==4); ready(accepted); assert(recv(accepted,q,4,MSG_WAITALL)==4 && !memcmp(p,q,4));
    close(c); close(accepted); close(fdof(server));
    struct addrinfo hints={.ai_family=AF_INET6,.ai_socktype=SOCK_STREAM,.ai_protocol=IPPROTO_TCP}, *head=NULL;
    assert(!getaddrinfo("::1",NULL,&hints,&head) && head && head->ai_addrlen>=28);
    assert(IN6_IS_ADDR_LOOPBACK(&((struct sockaddr_in6*)head->ai_addr)->sin6_addr));
    freeaddrinfo(head);
    puts("PASS real IPv4-to-IPv6 dual-stack TCP and numeric IPv6 resolution");

    uint64_t seen=0;
    for(unsigned i=0;i<64;i++) {
        slots[i].token=TOKEN|(i+1); slots[i].kind=i%2+1; slots[i].family=i%3?23:2;
        assert(mirror_find6(slots[i].token,0,0)==slots+i);
        assert(!mirror_find6(slots[i].token | UINT64_C(0x2000000000000000),0,0));
        assert(mirror_find6(slots[i].token,slots[i].kind,slots[i].family)==slots+i);
        assert(!mirror_find6(slots[i].token,3-slots[i].kind,0));
        assert(!mirror_find6(slots[i].token,0,slots[i].family==2?23:2));
        assert(mirror_mark6(slots+i,&seen) && !mirror_mark6(slots+i,&seen));
    }
    assert(seen==UINT64_MAX);
    uint64_t old=slots[63].token; memset(slots+63,0,sizeof(Slot));
    slots[63].token=TOKEN|65; assert(!mirror_find6(old,0,0) && mirror_find6(TOKEN|65,0,0)==slots+63);
    puts("PASS IPv4/IPv6 registry family and protocol guards, 64-slot duplicate check and stale token");
}

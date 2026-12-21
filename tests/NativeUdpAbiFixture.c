/* Linux/GCC test of the handwritten ABI and registry mirror, not a Windows PE. */
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <assert.h>
#include <errno.h>
#include <poll.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>

#define ABI __attribute__((ms_abi))
#define IP UINT32_C(0x7f000001)
#define TAG UINT64_C(0x1234567800000000)
#define TOKEN UINT64_C(0xc000000000000000)
typedef struct { uint64_t token, handle; uint32_t kind, valid, ip, port; } Slot;
_Static_assert(sizeof(Slot)==32 && offsetof(Slot,kind)==16 &&
               offsetof(Slot,valid)==20 && offsetof(Slot,ip)==24 &&
               offsetof(Slot,port)==28,"registry layout");
Slot slots[64];
uint64_t tcp_live,udp_live;
int udp_error;
static int zero_fd=-1, used_zero, fail_close, malformed;
static uint64_t seq;
extern int mirror_udp_sendto(Slot*,const void*,uint32_t,uint32_t,uint32_t);
extern int mirror_udp_recvfrom(Slot*,void*,uint32_t);
extern Slot *mirror_lookup(uint64_t,uint32_t);
extern int mirror_mark(Slot*,uint64_t*), mirror_udp_close_slot(Slot*);

static int fdof(uint64_t h) {
    if (!h) { assert(zero_fd>=0); return zero_fd; }
    assert((h & UINT64_C(0xffffffff00000000))==TAG);
    return (int)(uint32_t)h;
}
static Slot *open_slot(uint32_t kind) {
    for (unsigned i=0;i<64;i++) if (!slots[i].token) {
        int fd=socket(AF_INET,kind==2?SOCK_DGRAM:SOCK_STREAM,0);
        assert(fd>=0);
        uint64_t h=TAG|(uint32_t)fd;
        if (!used_zero) { used_zero=1; zero_fd=fd; h=0; }
        slots[i]=(Slot){.token=TOKEN|++seq,.handle=h,.kind=kind};
        if(kind==2) udp_live++; else tcp_live++;
        return slots+i;
    }
    return NULL;
}
static uint16_t bind_local(Slot *s) {
    struct sockaddr_in a={.sin_family=AF_INET,.sin_addr={htonl(IP)}};
    socklen_t n=sizeof(a);
    assert(!bind(fdof(s->handle),(struct sockaddr*)&a,n));
    assert(!getsockname(fdof(s->handle),(struct sockaddr*)&a,&n));
    return ntohs(a.sin_port);
}
static void ready(Slot *s) {
    struct pollfd p={fdof(s->handle),POLLIN,0};
    assert(poll(&p,1,2000)==1 && (p.revents&POLLIN));
}
ABI int fake_sendto(uint64_t h,const void *buf,int len,int flags,
                    const struct sockaddr_in *a,int alen) {
    assert(!flags && len>=0 && len<=65507 && alen==16);
    assert(a->sin_family==AF_INET && ntohl(a->sin_addr.s_addr)==IP);
    for (unsigned i=0;i<8;i++) assert(!a->sin_zero[i]);
    return (int)sendto(fdof(h),buf,(size_t)len,0,(const struct sockaddr*)a,16);
}
ABI int fake_recvfrom(uint64_t h,void *buf,int len,int flags,
                      struct sockaddr_in *a,int *alen) {
    assert(!flags && len>0 && *alen==16);
    socklen_t n=(socklen_t)*alen;
    int got=(int)recvfrom(fdof(h),buf,(size_t)len,MSG_TRUNC|MSG_DONTWAIT,(struct sockaddr*)a,&n);
    *alen=(int)n;
    if (got>len) { errno=EMSGSIZE; return -1; } /* Winsock truncation */
    if (got>=0 && malformed) *alen=8;
    return got;
}
ABI int fake_error(void) { return errno==EAGAIN?10035:errno==EMSGSIZE?10040:errno; }
ABI int fake_close(uint64_t h) {
    if(fail_close) { errno=EIO; return -1; }
    int r=close(fdof(h)); if(!h && !r) zero_fd=-1; return r;
}
static unsigned close_all(uint32_t kind) {
    unsigned n=0;
    for(unsigned i=0;i<64;i++) if(slots[i].token && (!kind || slots[i].kind==kind)) {
        assert(mirror_udp_close_slot(slots+i)); n++;
    }
    return n;
}
int main(void) {
    Slot *a=open_slot(2),*b=open_slot(2),*t=open_slot(1);
    assert(!a->handle && b->handle>UINT32_MAX && udp_live==2 && tcp_live==1);
    uint16_t ap=bind_local(a),bp=bind_local(b);
    assert(ap && bp);
    unsigned char p[4]={165,1,2,3},q[4]={0};
    assert(mirror_udp_recvfrom(b,q,4)==-1 && udp_error==10035 && !b->valid);
    assert(mirror_udp_sendto(a,p,4,IP,bp)==4 && !udp_error);
    ready(b);
    assert(mirror_udp_recvfrom(b,q,4)==4 && !memcmp(p,q,4));
    assert(b->valid && b->ip==IP && b->port==ap && !udp_error);
    assert(mirror_udp_sendto(a,p,0,IP,bp)==0);
    ready(b);
    assert(mirror_udp_recvfrom(b,q,4)==0 && b->valid && b->port==ap);
    assert(mirror_udp_sendto(a,p,4,IP,bp)==4);
    ready(b);
    assert(mirror_udp_recvfrom(b,q,1)==-1 && udp_error==10040 && !b->valid);
    assert(mirror_udp_recvfrom(b,q,4)==-1 && udp_error==10035 && !b->valid);
    assert(mirror_udp_sendto(a,p,1,IP,bp)==1);
    ready(b);
    malformed=1;
    assert(mirror_udp_recvfrom(b,q,4)==-2 && !b->valid);
    malformed=0;
    puts("PASS Win64 sendto/recvfrom ABI, 64-bit/zero SOCKET, byte order, empty/truncated datagrams and sender invalidation");

    assert(mirror_lookup(a->token,2)==a && mirror_lookup(a->token,0)==a);
    assert(!mirror_lookup(a->token | UINT64_C(0x2000000000000000),0));
    assert(!mirror_lookup(a->token,1) && !mirror_lookup(t->token,2) && !mirror_lookup(0,0));
    uint64_t old=a->token;
    fail_close=1;
    assert(!mirror_udp_close_slot(a) && a->token==old && udp_live==2);
    fail_close=0;
    assert(mirror_udp_close_slot(a) && !mirror_lookup(old,0) && udp_live==1);
    Slot *next=open_slot(2);
    assert(a==next && next->token!=old && !next->valid && !next->ip && !next->port);
    for(unsigned i=3;i<64;i++) assert(open_slot(i%2?1:2));
    assert(tcp_live+udp_live==64 && !open_slot(2));
    uint64_t seen=0;
    for(unsigned i=0;i<64;i++) {
        assert(mirror_lookup(slots[i].token,0)==slots+i);
        assert(mirror_mark(slots+i,&seen) && !mirror_mark(slots+i,&seen));
    }
    assert(seen==UINT64_MAX);
    uint64_t tc=tcp_live,uc=udp_live;
    assert(close_all(1)==tc && tcp_live==0 && udp_live==uc);
    assert(close_all(2)==uc && !udp_live && !tcp_live);
    assert(open_slot(1) && open_slot(2) && close_all(0)==2);
    puts("PASS mixed 64-slot registry, kind checks, slot 63, duplicate detection, stale tokens and selective cleanup");
}

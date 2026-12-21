#define _GNU_SOURCE
/* Linux x86-64: Win64 shims validate WinSock layouts and translate IPv4
 * options into real local POSIX multicast. IPv6 source filter calls are
 * checked structurally (mock), not claimed as tested on WinSock. */
#include <arpa/inet.h>
#include <assert.h>
#include <errno.h>
#include <net/if.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>

#define ABI __attribute__((ms_abi))
#define TAG UINT64_C(0x1234567800000000)
#define MOCK UINT64_C(0x8765432112345678)
typedef struct { uint32_t group, source, local; } WinMreqSource;
typedef struct { unsigned char group[16]; uint32_t index; } WinMreq6;
typedef struct {
    uint16_t family, port;
    uint32_t flow;
    unsigned char addr[16];
    uint32_t scope;
    unsigned char padding[100];
} WinStorage6;
typedef struct {
    uint32_t interface, padding;
    WinStorage6 group, source;
} WinGroupSource6;
_Static_assert(sizeof(WinMreqSource)==12 && sizeof(WinMreq6)==20, "membership layout");
_Static_assert(sizeof(WinStorage6)==128 && sizeof(WinGroupSource6)==264, "source filter layout");
static uint32_t mock_value, mock_option;
static unsigned mock_calls;
extern int mirror_multicast_set(uint64_t,int,int,const void*,uint64_t);
extern int mirror_multicast_get(uint64_t,int,int,void*,uint32_t*);

static int fd_of(uint64_t s) {
    assert((s & UINT64_C(0xffffffff00000000))==TAG);
    return (int)(uint32_t)s;
}
static int is_zero(const unsigned char *p,size_t n) {
    for(size_t i=0;i<n;i++) if(p[i]) return 0;
    return 1;
}
ABI int fake_multicast_set(uint64_t s, int level, int option, const void *p, int len) {
    if(s==MOCK) {
        assert(level==41);
        mock_calls++;
        if(option==12 || option==13) {
            const WinMreq6 *m=p;
            assert(len==20 && m->group[0]==0xff && m->group[15]==0x26 && m->index==77);
        } else if(option>=43 && option<=46) {
            const WinGroupSource6 *m=p;
            assert(len==264 && m->interface==77 && !m->padding);
            assert(m->group.family==23 && m->source.family==23 && !m->group.port && !m->source.port);
            assert(!m->group.flow && !m->source.flow && m->group.scope==77 && m->source.scope==77);
            assert(m->group.addr[0]==0xff && m->group.addr[15]==0x26 && m->source.addr[0]==0xfe);
            assert(is_zero(m->group.padding,100) && is_zero(m->source.padding,100));
        } else {
            assert(len==4 && (option==9 || option==10 || option==11));
            memcpy(&mock_value,p,4); mock_option=(uint32_t)option;
        }
        return 0;
    }
    int fd=fd_of(s);
    if(level==0xffff) {
        assert(option==4 && len==4);
        return setsockopt(fd,SOL_SOCKET,SO_REUSEADDR,p,len);
    }
    assert(level==0);
    switch(option) {
        case 9: assert(len==4); return setsockopt(fd,IPPROTO_IP,IP_MULTICAST_IF,p,len);
        case 10: assert(len==4); return setsockopt(fd,IPPROTO_IP,IP_MULTICAST_TTL,p,len);
        case 11: assert(len==4); return setsockopt(fd,IPPROTO_IP,IP_MULTICAST_LOOP,p,len);
        case 12: case 13:
            assert(len==8);
            return setsockopt(fd,IPPROTO_IP,option==12?IP_ADD_MEMBERSHIP:IP_DROP_MEMBERSHIP,p,len);
        case 15: case 16: case 17: case 18: {
            static const int linux_options[]={IP_ADD_SOURCE_MEMBERSHIP,IP_DROP_SOURCE_MEMBERSHIP,IP_BLOCK_SOURCE,IP_UNBLOCK_SOURCE};
            const WinMreqSource *m=p;
            assert(len==12);
            struct ip_mreq_source linux_mreq={.imr_multiaddr.s_addr=m->group,
                .imr_sourceaddr.s_addr=m->source,.imr_interface.s_addr=m->local};
            return setsockopt(fd,IPPROTO_IP,linux_options[option-15],&linux_mreq,sizeof linux_mreq);
        }
        default: assert(0); return -1;
    }
}
ABI int fake_multicast_get(uint64_t s,int level,int option,void *p,uint32_t *len) {
    assert(*len==4);
    if(s==MOCK) {
        assert(level==41 && (uint32_t)option==mock_option);
        memcpy(p,&mock_value,4);
        return 0;
    }
    assert(level==0 && option==10);
    socklen_t size=*len;
    int result=getsockopt(fd_of(s),IPPROTO_IP,IP_MULTICAST_TTL,p,&size);
    *len=size;
    return result;
}

static uint64_t open_udp(void) {
    int fd=socket(AF_INET,SOCK_DGRAM,0);
    assert(fd>=0);
    return TAG|(uint32_t)fd;
}
static void read_packet(uint64_t receiver, unsigned char expected) {
    struct pollfd p={.fd=fd_of(receiver),.events=POLLIN};
    assert(poll(&p,1,1000)==1 && (p.revents&POLLIN));
    unsigned char ch=0;
    assert(recv(p.fd,&ch,1,0)==1 && ch==expected);
}
static void no_packet(uint64_t receiver) {
    struct pollfd p={.fd=fd_of(receiver),.events=POLLIN};
    assert(poll(&p,1,100)==0);
}
static void send_packet(uint64_t tx, struct sockaddr_in *destination, unsigned char ch) {
    assert(sendto(fd_of(tx),&ch,1,0,(struct sockaddr*)destination,sizeof *destination)==1);
}
int main(void) {
    WinMreq6 m6={.group={0xff,2},.index=77}; m6.group[15]=0x26;
    assert(!mirror_multicast_set(MOCK,41,12,&m6,20));
    assert(!mirror_multicast_set(MOCK,41,13,&m6,20));
    WinGroupSource6 gs={.interface=77,.group={.family=23,.scope=77},.source={.family=23,.scope=77}};
    memcpy(gs.group.addr,m6.group,16); gs.source.addr[0]=0xfe; gs.source.addr[1]=0x80; gs.source.addr[15]=1;
    for(int op=43;op<=46;op++) assert(!mirror_multicast_set(MOCK,41,op,&gs,264));
    uint32_t setting=77, result=0, length=4;
    assert(!mirror_multicast_set(MOCK,41,9,&setting,4));
    assert(!mirror_multicast_get(MOCK,41,9,&result,&length) && result==77 && length==4);
    assert(mock_calls==7);
    puts("PASS Win64 multicast ABI mirror: full handle, 20/264-byte IPv6 requests, option/length arguments");

    uint64_t a=open_udp(), b=open_udp(), tx=open_udp();
    uint32_t one=1, ttl=0, iface=htonl(INADDR_LOOPBACK);
    assert(!mirror_multicast_set(a,0xffff,4,&one,4) && !mirror_multicast_set(b,0xffff,4,&one,4));
    assert(!mirror_multicast_set(tx,0,9,&iface,4) && !mirror_multicast_set(tx,0,10,&ttl,4));
    assert(!mirror_multicast_set(tx,0,11,&one,4));
    result=123; length=4;
    assert(!mirror_multicast_get(tx,0,10,&result,&length) && result==0 && length==4);
    struct sockaddr_in endpoint={.sin_family=AF_INET};
    socklen_t size=sizeof endpoint;
    assert(bind(fd_of(a),(struct sockaddr*)&endpoint,size)==0);
    assert(getsockname(fd_of(a),(struct sockaddr*)&endpoint,&size)==0);
    assert(bind(fd_of(b),(struct sockaddr*)&endpoint,size)==0);
    endpoint.sin_addr.s_addr=inet_addr("239.255.27.26");
    struct {uint32_t group,local;} membership={endpoint.sin_addr.s_addr,iface};
    assert(!mirror_multicast_set(a,0,12,&membership,8) && !mirror_multicast_set(b,0,12,&membership,8));
    send_packet(tx,&endpoint,42); read_packet(a,42); read_packet(b,42);
    WinMreqSource filter={.group=membership.group,.source=iface,.local=iface};
    assert(!mirror_multicast_set(a,0,17,&filter,12));
    send_packet(tx,&endpoint,43); read_packet(b,43); no_packet(a);
    assert(!mirror_multicast_set(a,0,18,&filter,12));
    send_packet(tx,&endpoint,44); read_packet(a,44); read_packet(b,44);
    assert(!mirror_multicast_set(a,0,13,&membership,8));
    assert(!mirror_multicast_set(a,0,15,&filter,12));
    send_packet(tx,&endpoint,45); read_packet(a,45); read_packet(b,45);
    assert(!mirror_multicast_set(a,0,16,&filter,12));
    assert(mirror_multicast_set(a,0,16,&filter,12)==-1);
    assert(!mirror_multicast_set(b,0,13,&membership,8));
    send_packet(tx,&endpoint,46); no_packet(a); no_packet(b);
    close(fd_of(a)); close(fd_of(b)); close(fd_of(tx));
    puts("PASS real local IPv4 multicast: shared port, TTL, fan-out, block/unblock, source join/leave, OS error");
    return 0;
}

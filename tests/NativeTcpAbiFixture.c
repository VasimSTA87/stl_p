/* Native host integration of the Win64 argument/return mirror.
   This uses POSIX loopback sockets via ms_abi shims, not Windows or STL. */
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <assert.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>
#define ABI __attribute__((ms_abi))
#define TAG UINT64_C(0x1234567800000000)
#define IP UINT32_C(0x7f000001)
extern uint64_t mirror_open(void), mirror_accept(uint64_t), mirror_count(void);
extern int mirror_address(uint64_t,uint32_t,uint16_t,int);
extern int mirror_control(uint64_t,uint32_t,int), mirror_timeout(uint64_t,uint32_t,int);
extern int64_t mirror_endpoint(uint64_t,int,int), mirror_io(uint64_t,void*,uint32_t,int);
extern int mirror_close(uint64_t), mirror_error(void);

static int zero_fd=-1, zero_used, fail_open, fail_close;
static uint64_t wrap(int fd) {
    if (fd<0) return UINT64_MAX;
    if (!zero_used) { zero_used=1; zero_fd=fd; return 0; }
    return TAG | (uint32_t)fd;
}
static int fdof(uint64_t handle) {
    if (!handle) { assert(zero_fd>=0); return zero_fd; }
    assert((handle & UINT64_C(0xffffffff00000000))==TAG);
    return (int)(uint32_t)handle;
}
ABI uint64_t fake_open(int family,int kind,int protocol,void *info,uint32_t group,uint32_t flags) {
    assert(family==2 && kind==1 && protocol==6 && !info && !group && flags==0x81);
    if (fail_open) { errno=EMFILE; return UINT64_MAX; }
    return wrap(socket(AF_INET,SOCK_STREAM|SOCK_CLOEXEC,IPPROTO_TCP));
}
ABI uint64_t fake_accept(uint64_t s, void *addr,void *len) {
    assert(!addr && !len);
    return wrap(accept4(fdof(s),NULL,NULL,SOCK_CLOEXEC));
}
static void checkaddr(const struct sockaddr_in *addr,int len) {
    assert(sizeof(*addr)==16 && len==16 && addr->sin_family==AF_INET);
    assert(ntohl(addr->sin_addr.s_addr)==IP);
    for (int i=0;i<8;i++) assert(!addr->sin_zero[i]);
}
ABI int fake_bind(uint64_t s,const struct sockaddr_in *addr,int len) {
    checkaddr(addr,len);
    return bind(fdof(s),(const struct sockaddr*)addr,(socklen_t)len);
}
ABI int fake_connect(uint64_t s,const struct sockaddr_in *addr,int len) {
    checkaddr(addr,len);
    return connect(fdof(s),(const struct sockaddr*)addr,(socklen_t)len);
}
ABI int fake_listen(uint64_t s,int backlog) {
    assert(backlog==4);
    return listen(fdof(s),backlog);
}
ABI int fake_shutdown(uint64_t s,int direction) {
    assert(direction==1);
    return shutdown(fdof(s),direction);
}
ABI int fake_setopt(uint64_t s,int level,int opt,const uint32_t *value,int len) {
    assert(level==0xffff && len==4 && (opt==0x1005 || opt==0x1006));
    struct timeval t={*value/1000,(*value%1000)*1000};
    return setsockopt(fdof(s),SOL_SOCKET,opt==0x1005?SO_SNDTIMEO:SO_RCVTIMEO,&t,sizeof(t));
}
ABI int fake_local(uint64_t s,struct sockaddr_in *addr,uint32_t *len) {
    assert(*len==16);
    return getsockname(fdof(s),(struct sockaddr*)addr,len);
}
ABI int fake_peer(uint64_t s,struct sockaddr_in *addr,uint32_t *len) {
    assert(*len==16);
    return getpeername(fdof(s),(struct sockaddr*)addr,len);
}
ABI int fake_send(uint64_t s,const void *p,int count,int flags) {
    assert(flags==0 && count>0);
    return (int)send(fdof(s),p,(size_t)count,MSG_NOSIGNAL);
}
ABI int fake_recv(uint64_t s,void *p,int count,int flags) {
    assert(flags==0 && count>0);
    return (int)recv(fdof(s),p,(size_t)count,0);
}
ABI int fake_close(uint64_t s) {
    if (fail_close) { errno=EIO; return -1; }
    int r=close(fdof(s));
    if (!r && !s) zero_fd=-1;
    return r;
}
ABI int fake_error(void) { return errno; }

int main(void) {
    assert(!mirror_count());
    fail_open=1;
    assert(!mirror_open() && mirror_error()==EMFILE && mirror_count()==0);
    fail_open=0;
    uint64_t server=mirror_open();
    assert(server==UINT64_C(0xc000000000000001) && !mirror_error());
    assert(!mirror_close(server | UINT64_C(0x2000000000000000)));
    assert(mirror_address(server,IP,0,0) && mirror_control(server,4,0));
    int64_t port=mirror_endpoint(server,0,1);
    assert(port>0 && port<=65535 && mirror_endpoint(server,0,0)==IP);
    uint64_t client=mirror_open();
    assert(client>server && mirror_endpoint(client,1,1)==-1 && mirror_error()!=0);
    assert(mirror_address(client,IP,(uint16_t)port,1) && !mirror_error());
    uint64_t peer=mirror_accept(server);
    assert(peer>client && mirror_count()==3);
    assert(mirror_endpoint(client,1,1)==port && mirror_endpoint(peer,1,0)==IP);
    assert(mirror_endpoint(peer,1,1)==mirror_endpoint(client,0,1));
    assert(mirror_timeout(client,1000,0) && mirror_timeout(peer,50,1));
    unsigned char a[256], b[256];
    for (unsigned i=0;i<sizeof(a);i++) a[i]=(unsigned char)i;
    size_t sent=0, received=0;
    while (sent<sizeof(a)) {
        int64_t n=mirror_io(client,a+sent,(uint32_t)(sizeof(a)-sent),1);
        assert(n>0);
        sent+=(size_t)n;
    }
    while (received<sizeof(b)) {
        int64_t n=mirror_io(peer,b+received,(uint32_t)(sizeof(b)-received),0);
        assert(n>0);
        received+=(size_t)n;
    }
    assert(!memcmp(a,b,sizeof(a)));
    assert(mirror_io(peer,b,1,0)==-1 && mirror_error()!=0);
    assert(mirror_control(client,1,1) && mirror_io(peer,b,1,0)==0 && !mirror_error());
    fail_close=1;
    assert(!mirror_close(peer) && mirror_count()==3 && mirror_error()==EIO);
    fail_close=0;
    assert(mirror_close(peer) && !mirror_error() && !mirror_close(peer));
    assert(mirror_close(client) && mirror_close(server) && mirror_count()==0);
    uint64_t slots[64], last=peer;
    for (int i=0;i<64;i++) {
        slots[i]=mirror_open();
        assert(slots[i]>last);
        last=slots[i];
    }
    assert(mirror_count()==64 && !mirror_open());
    for (int i=0;i<64;i++) {
        assert(mirror_close(slots[i]) && mirror_endpoint(slots[i],0,0)==-1);
        uint64_t r=mirror_open();
        assert(r>last);
        last=r;
        assert(mirror_close(r));
    }
    assert(!mirror_count() && !mirror_close(UINT64_C(0x8000000000000001)));
    puts("PASS TCP ABI mirror: 256 binary bytes, byte order, full/zero handles, 5/6 argument calls, timeout, EOF, errors and 64 slots");
    return 0;
}

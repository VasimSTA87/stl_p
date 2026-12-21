/* Independent Win64 ABI mirror with mocked WinHTTP API calls; Linux x86-64. */
#include <assert.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#define MS __attribute__((ms_abi))
static const uint64_t session = UINT64_C(0x1234567887654321);
static const uint64_t connection = UINT64_C(0x2345678998765432);
static const uint64_t request = UINT64_C(0x3456789aa9876543);
static const uint16_t method[] = {'P','O','S','T',0}, path[] = {'/',0};
static const unsigned char body[] = {0,1,2,3,4,5,255};
static unsigned calls, tls_mode, write_mode, sent, target;

MS uint64_t fake_open_request(uint64_t handle, const uint16_t *verb,
    const uint16_t *url, const void *version, const void *referrer,
    const void *accept, uint32_t flags) {
    assert(handle == connection && verb == method && url == path);
    assert(!version && !referrer && !accept && flags == 0x00800000);
    return request;
}
MS int fake_set_option(uint64_t handle, uint32_t option, uint32_t *value, uint32_t size) {
    assert(handle == session && option == 84 && size == 4);
    assert(*value == (calls++ ? 0x0800u : 0x2800u));
    return tls_mode == 0 || (tls_mode == 1 && *value == 0x0800u);
}
MS int fake_send(uint64_t handle, const void *headers, uint32_t header_len,
    const void *optional, uint32_t optional_len, uint32_t total_len, uintptr_t context) {
    assert(handle == request && !headers && !header_len && !optional && !optional_len && !context);
    assert(total_len == target);
    sent = 0;
    return write_mode != 3;
}
MS int fake_write(uint64_t handle, const unsigned char *p, uint32_t size, uint32_t *written) {
    assert(handle == request && p == body+sent && size == target-sent && *written == 0);
    if (write_mode == 1) return 1; /* successful call without progress */
    if (write_mode == 2) return 0;
    if (write_mode == 4) { *written = size+1; return 1; }
    *written = size > 2 ? 2 : size;
    sent += *written;
    return 1;
}
MS int fake_receive(uint64_t handle, void *reserved) {
    assert(handle == request && !reserved && sent == target);
    return 1;
}
MS int fake_query(uint64_t handle, uint32_t level, const void *name,
    uint32_t *buffer, uint32_t *size, uint32_t *index) {
    assert(handle == request && level == 0x20000013 && !name && *size == 4 && !index);
    *buffer = 201;
    return 1;
}
extern uint64_t mirror_open_request(uint64_t, const uint16_t*, const uint16_t*);
extern int mirror_tls(uint64_t);
extern int mirror_send(uint64_t,const unsigned char*,uint64_t);

int main(void) {
    assert(mirror_open_request(connection,method,path) == request);
    for(tls_mode=0; tls_mode<3; tls_mode++) {
        calls=0;
        assert(mirror_tls(session) == (tls_mode != 2));
        assert(calls == (tls_mode == 0 ? 1u : 2u));
    }
    target=sizeof body;
    write_mode=0; assert(mirror_send(request,body,target)==201 && sent==target);
    write_mode=1; assert(mirror_send(request,body,target)==-29 && sent==0);
    write_mode=2; assert(mirror_send(request,body,target)==-1);
    write_mode=3; assert(mirror_send(request,body,target)==-1);
    write_mode=4; assert(mirror_send(request,body,target)==-1);
    target=0; write_mode=0; assert(mirror_send(request,NULL,0)==201);
    puts("PASS HTTPS Win64 ABI mirror: secure flag, TLS fallback, 7 arguments, partial writes, errors, empty body, status");
    return 0;
}

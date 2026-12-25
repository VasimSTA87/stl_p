/* Reuse the deterministic Schannel provider in a separate translation unit. */
#define main tls_fixture_main
#include "NativeTlsBlobFixture.c"
#undef main

extern int WIN transport_close(uint64_t);
static int WIN shared_close(uint64_t h) {
    assert(!fake_close(h));
    return transport_close(h);
}
const void *provider(uint64_t h,int is13,int reject) {
    static Api api={fake_acquire,fake_init,fake_free_buffer,fake_delete,fake_free_cred,
        fake_query,fake_encrypt,fake_decrypt,fake_control,fake_send,fake_recv,
        shared_close,fake_wsa,fake_ioctl,fake_setopt,fake_alloc,fake_release,fake_last_error,
        fake_accept,fake_store,fake_find,fake_free_cert,fake_close_store,fake_time};
    static const unsigned char data[]={'S','H','D',3,'a'^0xa5,'b'^0xa5,'c'^0xa5,'Q',0};
    reset(data,sizeof data,h);
    if(is13>=2) {
        const unsigned char peer[]={'C','H','C','F','D',3,'a'^0xa5,'b'^0xa5,'c'^0xa5,'Q',0};
        reset(peer,sizeof peer,h);
    }
    want13=is13&1; fault_mode=reject;
    return &api;
}
void verify_provider(void) { assert(allocs==releases && !cert_live && !store_live); }
void verify_write(void) { assert(wire_size>=7 && wire[2]=='E' && wire[4]==('a'^0xa5)); }

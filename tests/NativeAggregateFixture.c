/* C ABI fixture: build as x64 DLL with MSVC, or as a Linux shared object
   with GCC for the independent ms_abi machine-code checks. */
#include <stdint.h>
#if defined(_WIN32)
#define API __declspec(dllexport)
#else
#define API __attribute__((ms_abi, visibility("default")))
#endif
typedef struct { uint8_t v; } A1;
typedef struct { uint16_t v; } A2;
typedef struct { uint8_t bytes[3]; } A3;
typedef struct { float v; } A4;
typedef union { uint64_t v; double d; } A8;
typedef struct { uint64_t x, y, z; } A24;

API A1 turn1(A1 a) { a.v ^= UINT8_C(0xA5); return a; }
API A2 turn2(A2 a) { a.v ^= UINT16_C(0xA55A); return a; }
API A3 turn3(A3 a) {
    uint8_t t = a.bytes[0]; a.bytes[0] = a.bytes[2]; a.bytes[2] = t; return a;
}
API A4 turn4(A4 a) { a.v += 1.5f; return a; }
API A8 turn8(A8 a) { a.v ^= UINT64_C(0xFEDCBA9876543210); return a; }

API A24 mix24(A24 a, double b, uint64_t c, float d, A2 e, uint64_t f) {
    A24 result = { a.x + (uint64_t)b, a.y + c + e.v, a.z + (uint64_t)d + f };
    return result;
}
/* Explicitly force a write to the callee's value copy. */
API uint64_t snapshot24(A24 a, uint64_t b) {
    volatile A24 *p = &a;
    uint64_t old = p->x;
    p->x = 777;
    return old + b;
}
API uint64_t mixed(uint64_t a, double b, A3 c, float d, A8 e, uint64_t f) {
    return a + (uint64_t)b + c.bytes[1] + (uint64_t)d + e.v + f;
}
API A24 mix11(double a, uint64_t b, float c, uint64_t d, uint64_t e,
    uint64_t f, uint64_t g, uint64_t h, uint64_t i, uint64_t j, A2 k) {
    A24 v = { (uint64_t)a + b + (uint64_t)c, d + e + f + g, h + i + j + k.v };
    return v;
}
API A2 mix12(uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e,
    uint64_t f, uint64_t g, uint64_t h, uint64_t i, uint64_t j, uint64_t k, A2 l) {
    A2 v = { (uint16_t)(a+b+c+d+e+f+g+h+i+j+k+l.v) }; return v;
}

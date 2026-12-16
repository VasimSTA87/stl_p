#include <stdint.h>
#if defined(_WIN32)
#define API __declspec(dllexport)
#else
#define API __attribute__((ms_abi, visibility("default")))
#endif
#define ECHO(T, N) API T echo_##N(T n) { return n; }
ECHO(int8_t, i8)
ECHO(uint8_t, u8)
ECHO(int16_t, i16)
ECHO(uint16_t, u16)
ECHO(int32_t, i32)
ECHO(uint32_t, u32)
ECHO(int64_t, i64)
ECHO(uint64_t, u64)
ECHO(float, f32)
ECHO(double, f64)
API uint64_t mixed(int8_t a, float b, uint16_t c, double d, uint64_t e, float f) {
    return a == -128 && b == 1.5f && c == 65535 && d == -2.25 && f == 3.5f ? e : 0;
}
API uint64_t mutate(uint8_t *p, uint32_t n) {
    uint64_t total = 0;
    for (uint32_t i = 0; i < n; i++) { total += p[i]; p[i] = (uint8_t)(255 - p[i]); }
    return total;
}
API void fill(uint8_t *p, uint32_t n) { for (uint32_t i = 0; i < n; i++) p[i] = (uint8_t)(i + 10); }

/* Freestanding text codec. No allocator, OS API, or external symbols.
 * Win64 ABI: packed STL uint8 array, output pointer (or NULL for sizing),
 * output capacity, target encoding ID. UINT64_MAX means invalid input.
 * IDs: 1 ASCII, 2 UTF-8, 3 UTF-16LE, 4 UTF-32LE,
 *      5 Windows-1251, 6 Windows-1252, 7 KOI8-U.
 */
typedef unsigned char u8;
typedef unsigned int u32;
typedef unsigned long long u64;
#define BAD ((u32)0xffffffffU)
#define ERROR ((u64)-1)
#include "text_codec_tables.h"

static int scalar(u32 c) {
    return c <= 0x10ffffU && !(c >= 0xd800U && c <= 0xdfffU);
}

static u32 take(const u8 *p, u64 n, u64 *pos, u32 enc) {
    u64 i = *pos;
    u32 c, a, b, width, minimum;
    if (i >= n) return BAD;
    a = p[i++];
    if (enc == 1) {
        if (a > 127) return BAD;
        c = a;
    } else if (enc == 2) {
        if (a < 0x80) { c = a; width = 0; minimum = 0; }
        else if (a >= 0xc2 && a < 0xe0) { c = a & 31; width = 1; minimum = 0x80; }
        else if (a >= 0xe0 && a < 0xf0) { c = a & 15; width = 2; minimum = 0x800; }
        else if (a >= 0xf0 && a <= 0xf4) { c = a & 7; width = 3; minimum = 0x10000; }
        else return BAD;
        if (n - i < width) return BAD;
        while (width--) {
            b = p[i++];
            if ((b & 0xc0) != 0x80) return BAD;
            c = (c << 6) | (b & 63);
        }
        if (c < minimum) return BAD;
    } else if (enc == 3) {
        if (n - i < 1) return BAD;
        c = a | ((u32)p[i++] << 8);
        if (c >= 0xd800 && c <= 0xdbff) {
            if (n - i < 2) return BAD;
            b = p[i] | ((u32)p[i+1] << 8); i += 2;
            if (b < 0xdc00 || b > 0xdfff) return BAD;
            c = 0x10000 + ((c - 0xd800) << 10) + b - 0xdc00;
        }
    } else if (enc == 4) {
        if (n - i < 3) return BAD;
        c = a | ((u32)p[i] << 8) | ((u32)p[i+1] << 16) | ((u32)p[i+2] << 24); i += 3;
    } else if (enc >= 5 && enc <= 7) {
        c = single_byte[enc - 5][a];
    } else return BAD;
    if (!scalar(c)) return BAD;
    *pos = i;
    return c;
}

static u32 put(u32 c, u32 enc, u8 *b) {
    u32 i, a;
    if (enc == 1) {
        if (c > 127) return 0;
        b[0] = (u8)c; return 1;
    }
    if (enc == 2) {
        if (c < 0x80) { b[0] = (u8)c; return 1; }
        if (c < 0x800) { b[0] = (u8)(0xc0 | c >> 6); b[1] = (u8)(0x80 | (c & 63)); return 2; }
        if (c < 0x10000) {
            b[0] = (u8)(0xe0 | c >> 12); b[1] = (u8)(0x80 | ((c >> 6) & 63));
            b[2] = (u8)(0x80 | (c & 63)); return 3;
        }
        b[0] = (u8)(0xf0 | c >> 18); b[1] = (u8)(0x80 | ((c >> 12) & 63));
        b[2] = (u8)(0x80 | ((c >> 6) & 63)); b[3] = (u8)(0x80 | (c & 63)); return 4;
    }
    if (enc == 3) {
        if (c < 0x10000) { b[0] = (u8)c; b[1] = (u8)(c >> 8); return 2; }
        c -= 0x10000; a = 0xd800 + (c >> 10); c = 0xdc00 + (c & 1023);
        b[0] = (u8)a; b[1] = (u8)(a >> 8); b[2] = (u8)c; b[3] = (u8)(c >> 8); return 4;
    }
    if (enc == 4) {
        b[0] = (u8)c; b[1] = (u8)(c >> 8); b[2] = (u8)(c >> 16); b[3] = (u8)(c >> 24); return 4;
    }
    if (enc >= 5 && enc <= 7) {
        for (i = 0; i < 256; ++i) if (single_byte[enc - 5][i] == c) { b[0]=(u8)i; return 1; }
    }
    return 0;
}

__attribute__((ms_abi, section(".text.entry")))
u64 stl_transcode(const u8 *object, u8 *dst, u64 capacity, u64 encoding) {
    u64 length, i = 0, count = 0;
    u32 src, c, width, j;
    u8 bytes[4];
    if (!object || encoding < 1 || encoding > 7 || object[8] != 6) return ERROR;
    src = object[9];
    if (src < 1 || src > 7) return ERROR;
    length = *(const u64 *)object;
    if (length > 10000000ULL) return ERROR;
    while (i < length) {
        c = take(object + 16, length, &i, src);
        if (c == BAD) return ERROR;
        width = put(c, (u32)encoding, bytes);
        if (!width || count > capacity || width > capacity - count) return ERROR;
        if (dst) for (j = 0; j < width; ++j) dst[count+j] = bytes[j];
        count += width;
    }
    return count;
}

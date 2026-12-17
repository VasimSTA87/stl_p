#!/usr/bin/env python3
"""Linux x86-64 component test, not an STL end-to-end test.
Exercises the new result-normalization opcodes and positional Win64 ABI loads
against a GCC ms_abi DLL-equivalent, plus the packed byte copy loop.
"""
import ctypes as C
import mmap
import pathlib
import platform
import random
import struct
import subprocess
import tempfile

assert platform.system() == 'Linux' and platform.machine() == 'x86_64'
ROOT = pathlib.Path(__file__).resolve().parent
MASK = (1 << 64) - 1
p32 = lambda n: struct.pack('<I', n)
p64 = lambda n: struct.pack('<Q', n & MASK)
hexbytes = bytes.fromhex
maps = []

def executable(code, restype, *argtypes):
    m = mmap.mmap(-1, len(code), prot=mmap.PROT_READ | mmap.PROT_WRITE | mmap.PROT_EXEC)
    m.write(code)
    maps.append(m)
    return C.CFUNCTYPE(restype, *argtypes)(C.addressof(C.c_char.from_buffer(m)))

# The wrapper uses a SysV entry, but the actual call uses Windows x64 ABI.
# The argument words are copied to the same shadow/stack positions as ForeignCall.
# The normalization bytes match X64Emitter.ForeignCall.
NORMAL = dict(i8='48 0f be c0', u8='0f b6 c0', i16='48 0f bf c0', u16='0f b7 c0',
              i32='48 63 c0', u32='89 c0', i64='', u64='')

def wrapper(target, kinds, result):
    # Save the input pointer in r10; reserve shadow space, two stack arguments,
    # and six local slots with the stack aligned to 16 before call.
    code = bytearray(hexbytes('49 89 fa 48 81 ec') + p32(136))
    for i in range(len(kinds)):
        code += hexbytes('49 8b 82') + p32(i * 8)
        code += hexbytes('48 89 84 24') + p32(64 + i * 8)
    for i in range(4, len(kinds)):
        code += hexbytes('48 8b 84 24') + p32(64 + i * 8)
        code += hexbytes('48 89 84 24') + p32(i * 8)
    for i, kind in enumerate(kinds[:4]):
        if kind in ('f32', 'f64'):
            code += bytes([0xF3 if kind == 'f32' else 0xF2, 0x0F, 0x10, 0x84 + 8*i, 0x24])
        else:
            code += hexbytes(['48 8b 8c 24', '48 8b 94 24', '4c 8b 84 24', '4c 8b 8c 24'][i])
        code += p32(64 + i * 8)
    code += hexbytes('49 bb') + p64(target) + hexbytes('41 ff d3')
    if result in NORMAL:
        code += hexbytes(NORMAL[result]) + hexbytes('66 48 0f 6e c0')
    elif result == 'f32':
        code += hexbytes('f3 0f 5a c0')
    # Return the internal XMM0 payload as a raw SysV uint64 result.
    code += hexbytes('66 48 0f 7e c0 48 81 c4') + p32(136) + hexbytes('c3')
    return executable(code, C.c_uint64, C.POINTER(C.c_uint64))

def address(obj):
    return C.cast(obj, C.c_void_p).value

def invoke(fn, *words):
    return fn((C.c_uint64 * len(words))(*(w & MASK for w in words)))

def floatword(x, kind):
    return int.from_bytes(struct.pack('<f' if kind == 'f32' else '<d', x), 'little')

def copy_function(copy_in):
    code = bytearray(hexbytes('48 89 fa 49 89 f1 4c 8b 02 48 83 c2 10'))
    loop = len(code)
    code += hexbytes('4d 85 c0 0f 84')
    branch = len(code); code += p32(0)
    code += hexbytes('8a 02 41 88 01' if copy_in else '41 8a 01 88 02')
    code += hexbytes('48 83 c2 01 49 ff c1 49 ff c8 e9')
    code += p32((loop - (len(code) + 4)) & 0xffffffff)
    struct.pack_into('<i', code, branch, len(code) - branch - 4)
    code += hexbytes('c3')
    return executable(code, None, C.c_void_p, C.c_void_p)

rng = random.Random(812)
count = 0
with tempfile.TemporaryDirectory() as tmp:
    lib = pathlib.Path(tmp) / 'typed.so'
    subprocess.run(['gcc', '-shared', '-fPIC', '-O2', str(ROOT / 'typed_ffi.c'), '-o', str(lib)], check=True)
    dll = C.CDLL(str(lib))
    for kind in NORMAL:
        bits = int(kind[1:]); signed = kind[0] == 'i'
        lo = -(1 << (bits-1)) if signed else 0
        hi = (1 << (bits-1))-1 if signed else (1 << bits)-1
        fn = wrapper(address(getattr(dll, 'echo_'+kind)), [kind], kind)
        for n in [lo, hi, 0, 1] + [rng.randint(lo, hi) for _ in range(1000)]:
            assert invoke(fn, n) == n & MASK, (kind, n)
            count += 1
        if bits < 64:
            # Callee deliberately leaves non-value upper RAX bits dirty.
            stub = executable(hexbytes('48 b8') + p64(0xdeadbeefffffffff) + hexbytes('c3'), C.c_uint64)
            dirty = wrapper(address(stub), [], kind)
            assert invoke(dirty) == (MASK if signed else (1 << bits)-1)
            count += 1
    for kind in ('f32', 'f64'):
        fn = wrapper(address(getattr(dll, 'echo_'+kind)), [kind], kind)
        for x in [-0.0, 0.0, 1.5, -2.25] + [rng.uniform(-1e10, 1e10) for _ in range(1000)]:
            word = floatword(x, kind)
            expected = struct.unpack('<f', p32(word))[0] if kind == 'f32' else x
            assert invoke(fn, word) == floatword(expected, 'f64')
            count += 1
    mixed = wrapper(address(dll.mixed), ['i8','f32','u16','f64','u64','f32'], 'u64')
    for n in [0, MASK, 2**53+1] + [rng.getrandbits(64) for _ in range(1000)]:
        assert invoke(mixed, -128, floatword(1.5,'f32'), 65535, floatword(-2.25,'f64'), n, floatword(3.5,'f32')) == n
        count += 1
    mutate = wrapper(address(dll.mutate), ['u64','u32'], 'u64')
    copy_in, copy_back = copy_function(True), copy_function(False)
    for length in [1,2,3,7,8,9,63,64,65,255,256,4096]:
        raw = bytes(rng.randrange(256) for _ in range(length))
        array = C.create_string_buffer(p64(length)+p64(6)+raw+b'GUARD', 16+length+5)
        buf = C.create_string_buffer(length+5); buf[length:] = b'GUARD'
        copy_in(array, buf)
        assert buf.raw == raw+b'GUARD'
        assert invoke(mutate, C.addressof(buf), length) == sum(raw)
        copy_back(array, buf)
        assert array.raw == p64(length)+p64(6)+bytes(255-x for x in raw)+b'GUARD'
        assert buf.raw[-5:] == b'GUARD'
        count += 4
print(f'{count} x86-64 component checks passed')

#!/usr/bin/env python3
"""Isolated x86-64 opcode tests, not a C# / generated Windows PE test.

The operation bytes mirror X64Emitter's native sequences. A small SysV
adapter only moves test arguments into the emitter's scratch registers.
Executable mappings here belong to this test process and are released.
"""
import collections
import concurrent.futures
import ctypes as C
import mmap
import platform
import random
import struct
import threading

if platform.machine().lower() not in ("x86_64", "amd64") or platform.system() != "Linux":
    raise SystemExit("Requires Linux x86-64")

class Code:
    def __init__(self):
        self.data = bytearray()
        self.labels, self.fixups = {}, []

    def emit(self, hex_bytes):
        self.data.extend(bytes.fromhex(hex_bytes))

    def u32(self, n):
        self.data.extend(struct.pack("<I", n))

    def label(self, name):
        self.labels[name] = len(self.data)

    def jump(self, opcode, name):
        self.emit(opcode)
        self.fixups.append((len(self.data), name))
        self.u32(0)

    def finish(self):
        for pos, name in self.fixups:
            struct.pack_into("<i", self.data, pos, self.labels[name] - pos - 4)
        self.emit("c3")
        return bytes(self.data)

def prefix(width, locked=False):
    return ("f0 " if locked else "") + {8:"", 16:"66 ", 32:"", 64:"48 "}[width]

def normalize(code, width):
    code.emit({8:"0f b6 c0", 16:"0f b7 c0", 32:"89 c0", 64:""}[width])

def read(code, width):
    code.emit({8:"0f b6 01", 16:"0f b7 01", 32:"8b 01", 64:"48 8b 01"}[width])

def cmpxchg(code, width):
    code.emit(prefix(width, True) + ("0f b0 11" if width == 8 else "0f b1 11"))

def atomic_code(op, width):
    c = Code()
    c.emit("48 89 f9")  # SysV rdi -> rcx (address)
    if op == "load":
        c.emit("0f ae f0")
        read(c, width)
        c.emit("0f ae f0")
    elif op == "cas":
        c.emit("48 89 f0")  # rsi -> rax; rdx already replacement
        cmpxchg(c, width)
    elif op in ("store", "exchange"):
        c.emit("48 89 f2")  # value
        c.emit(prefix(width) + ("86 11" if width == 8 else "87 11"))
        c.emit("48 89 f0" if op == "store" else "48 89 d0")
    elif op in ("add", "sub"):
        c.emit("48 89 f2")
        if op == "sub":
            c.emit("48 f7 da")
        c.emit(prefix(width, True) + ("0f c0 11" if width == 8 else "0f c1 11"))
        c.emit("48 89 d0")
    else:
        c.emit("49 89 f0")  # r8 = operand
        read(c, width)
        c.label("retry")
        c.emit("48 89 c2")
        c.emit({"and":"4c 21 c2", "or":"4c 09 c2", "xor":"4c 31 c2"}[op])
        cmpxchg(c, width)
        c.jump("0f 85", "retry")
    normalize(c, width)
    return c.finish()

def bits_code(op, width):
    c = Code()
    c.emit("48 89 f8")  # SysV rdi -> rax
    if op == "pop":
        c.emit("31 c9")
        c.label("loop")
        c.emit("48 85 c0")
        c.jump("0f 84", "done")
        c.emit("48 8d 50 ff 48 21 d0 ff c1")
        c.jump("e9", "loop")
        c.label("done")
        c.emit("89 c8")
    elif op in ("clz", "ctz"):
        c.emit("48 85 c0")
        c.jump("0f 84", "empty")
        c.emit("48 0f bd c0" if op == "clz" else "48 0f bc c0")
        if op == "clz":
            c.emit("ba")
            c.u32(width - 1)
            c.emit("48 29 c2 48 89 d0")
        c.jump("e9", "done")
        c.label("empty")
        c.emit("b8")
        c.u32(width)
        c.label("done")
    elif op in ("rotl", "rotr"):
        c.emit("48 89 f1")  # SysV rsi -> rcx (count)
        c.emit(prefix(width) + ("d2 " if width == 8 else "d3 ") +
               ("c0" if op == "rotl" else "c8"))
        normalize(c, width)
    else:
        c.emit({8:"", 16:"66 c1 c8 08", 32:"0f c8", 64:"48 0f c8"}[width])
        normalize(c, width)
    return c.finish()

class Jit:
    def __init__(self, code, argc):
        self.mem = mmap.mmap(-1, mmap.PAGESIZE, prot=mmap.PROT_READ | mmap.PROT_WRITE)
        self.mem.write(code)
        pointer = C.addressof(C.c_char.from_buffer(self.mem))
        libc = C.CDLL(None, use_errno=True)
        libc.mprotect.argtypes = [C.c_void_p, C.c_size_t, C.c_int]
        libc.mprotect.restype = C.c_int
        if libc.mprotect(pointer, mmap.PAGESIZE, mmap.PROT_READ | mmap.PROT_EXEC):
            self.mem.close()
            raise OSError(C.get_errno(), "mprotect")
        self.fn = C.CFUNCTYPE(C.c_uint64, *([C.c_uint64] * argc))(pointer)

    def close(self):
        self.fn = None
        self.mem.close()

rng = random.Random(18)
checks = 0
concurrent_checks = 0
for w in (8, 16, 32, 64):
    mask = (1 << w) - 1
    word = C.c_uint64 * 3
    data = word(0x1122334455667788, 0xAABBCCDDEEFF0011, 0x8877665544332211)
    addr = C.addressof(data) + 8
    sentinel = int(data[1]) & ~mask
    atomic = {op: Jit(atomic_code(op, w), 3) for op in
              ("load", "store", "exchange", "cas", "add", "sub", "and", "or", "xor")}
    bits = {op: Jit(bits_code(op, w), 2) for op in
            ("pop", "clz", "ctz", "rotl", "rotr", "swap")}
    try:
        for i in range(1000):
            a = [0, 1, mask, mask-1, 1 << (w-1)][i] if i < 5 else rng.getrandbits(w)
            b = [mask, 0, 1, 1 << (w-1), mask][i] if i < 5 else rng.getrandbits(w)
            outcomes = {
                "load": (a, a), "store": (b, b), "exchange": (a, b),
                "cas": (a, b if i % 2 == 0 else a),
                "add": (a, (a+b)&mask), "sub": (a, (a-b)&mask),
                "and": (a, a&b), "or": (a, a|b), "xor": (a, a^b),
            }
            for op, (ret, new) in outcomes.items():
                data[1] = sentinel | a
                expected = a if i % 2 == 0 else a ^ 1
                args = (addr, expected, b) if op == "cas" else (addr, b, 0)
                got = atomic[op].fn(*args)
                assert (got, data[1]) == (ret, sentinel | new), (w, op, a, b, got, data[1])
                assert data[0] == 0x1122334455667788 and data[2] == 0x8877665544332211
                checks += 1

            count = [0, w, w+1, (1<<64)-1, w-1][i] if i < 5 else rng.getrandbits(64)
            n = count % w
            expected_bits = {
                "pop": bin(a).count("1"), "clz": w-a.bit_length(),
                "ctz": (a & -a).bit_length()-1 if a else w,
                "rotl": ((a << n) | (a >> (w-n))) & mask,
                "rotr": ((a >> n) | (a << (w-n))) & mask,
                "swap": int.from_bytes(a.to_bytes(w//8, "little"), "big"),
            }
            for op, want in expected_bits.items():
                got = bits[op].fn(a, count)
                assert got == want, (w, op, a, count, got, want)
                checks += 1

        # ctypes releases the GIL during these native calls. Check actual
        # concurrent add return history (including 8-bit wraparound).
        workers, rounds = 4, 3000
        data[1] = sentinel
        start = threading.Barrier(workers)
        def add_many(_):
            start.wait()
            return [atomic["add"].fn(addr, 1, 0) for _ in range(rounds)]
        with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
            observed = [x for group in pool.map(add_many, range(workers)) for x in group]
        assert collections.Counter(observed) == collections.Counter(i & mask for i in range(workers*rounds))
        assert data[1] == sentinel | ((workers*rounds)&mask)
        concurrent_checks += workers*rounds

        # Every XOR returns the preceding state. An even count of toggles of
        # the complete mask must alternate exactly between two old values.
        data[1] = sentinel
        start = threading.Barrier(workers)
        def xor_many(_):
            start.wait()
            return [atomic["xor"].fn(addr, mask, 0) for _ in range(rounds)]
        with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
            observed = [x for group in pool.map(xor_many, range(workers)) for x in group]
        assert collections.Counter(observed) == {0:workers*rounds//2, mask:workers*rounds//2}
        assert data[1] == sentinel
        concurrent_checks += workers*rounds
    finally:
        for f in [*atomic.values(), *bits.values()]:
            f.close()
print(f"PASS {checks} isolated opcode checks and {concurrent_checks} concurrent RMW operations")

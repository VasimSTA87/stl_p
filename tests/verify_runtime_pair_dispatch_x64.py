"""Standalone Linux x86-64 test of the emitter's raw pair-dispatch model.
This is not the C# compiler, its full arithmetic lowering, or a Windows PE test.
Run in repository root. The model extracts the existing slot/tag instructions,
checks both snapshots, and tests that scratch clearing preserves flags and bits.
"""
import ctypes
import mmap
import platform
import random
import re
import struct
from pathlib import Path

assert platform.machine().lower() in ('x86_64', 'amd64')
source = Path('STL/Compiler/Native/X64Emitter.cs').read_text()

def method(name):
    m = re.search(r'\b(?:void|int) ' + name + r'\([^\n]*\)\s*\{', source)
    assert m, name
    depth = 1
    for i in range(m.end(), len(source)):
        depth += (source[i] == '{') - (source[i] == '}')
        if depth == 0:
            return source[m.end():i]
    raise AssertionError(name)

def instruction(fragment):
    m = re.search(r'Emit\((0x[0-9A-Fa-f]+(?:\s*,\s*0x[0-9A-Fa-f]+)*)\)', fragment)
    assert m, fragment
    return bytes(int(x, 16) for x in m.group(1).split(','))

load = instruction(method('LoadSlot').split('return; }')[1])
store = instruction(method('StoreSlot').split('return; }')[1])
clear = instruction(method('ClearTemporariesSince'))
to_rax = instruction(method('ValueToRax'))
compare = method('CompareRaxConstant')
move_r10 = instruction(compare)
cmp_rax_r10 = instruction(compare.split('Int64(')[1])
assert 'JumpCondition(0x85, target)' in method('JumpIfTagDiffers')
assert 'rootEnd = SlotBase + peakSlots * 8' in method('EndFrame')
assert 'slots = first' in method('EmitScratchCase')

def dword(n): return struct.pack('<I', n)
def qword(n): return struct.pack('<Q', n)
# SysV: tagL, payloadL, tagR, payloadR, out[3].
# Reserve temporary slots, snapshot all inputs before dispatch.
b = bytearray(bytes.fromhex('48 83 ec 28'))
def add(x): b.extend(x)
def snapshot(reg, offset):
    add(bytes.fromhex('66 48 0f 6e') + bytes([reg]))
    add(store + dword(offset))
for reg, offset in [(0xc7, 0), (0xc6, 8), (0xc2, 16), (0xc1, 24)]:
    snapshot(reg, offset)
def branch_if_different(offset, tag):
    add(load + dword(offset) + to_rax + move_r10 + qword(tag) + cmp_rax_r10)
    add(b'\x0f\x85'); fix = len(b); add(b'\0'*4)
    return fix
def fix_branch(fix): struct.pack_into('<i', b, fix, len(b) - fix - 4)
def finish(value):
    add(b'\xb8'+dword(value)+bytes.fromhex('48 83 c4 28 c3'))

tags = [0] + list(range(5, 22))
for left in tags:
    lf = branch_if_different(0, left)
    for right in tags:
        rf = branch_if_different(16, right)
        # Preserve the successful CMP's flags across the emitter's scratch MOVs.
        add(load+dword(8)+store+dword(32)+clear+dword(32)+dword(0)+to_rax)
        add(bytes.fromhex('49 89 00')) # out[0] = raw L
        add(load+dword(24)+to_rax+bytes.fromhex('49 89 40 08')) # out[1] = raw R
        add(bytes.fromhex('0f 94 c0 0f b6 c0 49 89 40 10')) # out[2] = ZF
        finish((left<<8)|right)
        fix_branch(rf)
    finish(0xffffffff)
    fix_branch(lf)
finish(0xffffffff)
mem = mmap.mmap(-1, len(b), prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC)
mem.write(b)
fn = ctypes.CFUNCTYPE(ctypes.c_uint32, *([ctypes.c_uint64]*4), ctypes.POINTER(ctypes.c_uint64))(
    ctypes.addressof(ctypes.c_char.from_buffer(mem)))
rng = random.Random(87)
count = 0
for l in tags:
    for r in tags:
        for x,y in [(0,0), (2**64-1,2**63), (2**63,2**64-1), (1,0x3ff8000000000000)] + [(rng.getrandbits(64),rng.getrandbits(64)) for _ in range(16)]:
            out = (ctypes.c_uint64*3)()
            assert fn(l,x,r,y,out) == (l<<8)|r
            assert list(out) == [x,y,1], (l,r,x,y,list(out))
            count += 1
for bad in set(range(256))-set(tags):
    for good in tags:
        for l,r in [(bad,good),(good,bad)]:
            out = (ctypes.c_uint64*3)(11,22,33)
            assert fn(l,0,r,0,out) == 0xffffffff and list(out)==[11,22,33]
            count += 1
print(f'{count} raw pair-dispatch / snapshot / scratch-clear checks passed')

"""Component test for the tagged-cell machine instructions on Linux x86-64.
Not a test of the C# compiler, branch inference, conversions, or Windows PE.
Run from repository root: python3 tests/verify_runtime_numeric_tags_x64.py
"""
import ctypes
import mmap
import platform
import random
import re
import struct
from pathlib import Path

assert platform.machine().lower() in ('x86_64', 'amd64')
src = Path('STL/Compiler/Native/X64Emitter.cs').read_text()

def method(name):
    m = re.search(r'\b(?:void|int|PackedLocal) ' + name + r'\([^\n]*\)\s*\{', src)
    assert m, name
    depth = 1
    for i in range(m.end(), len(src)):
        depth += (src[i] == '{') - (src[i] == '}')
        if depth == 0:
            return src[m.end():i]
    raise AssertionError(name)

def instruction(fragment):
    m = re.search(r'Emit\((0x[0-9A-Fa-f]+(?:\s*,\s*0x[0-9A-Fa-f]+)*)\)', fragment)
    assert m, fragment
    return bytes(int(x, 16) for x in m.group(1).split(','))

# Extract the literal opcodes used by the current emitter, including the
# packed int64 payload, packed uint8 tag, and raw integer tag comparison.
lea = instruction(method('PackedLocalAddress'))
assert lea == bytes.fromhex('48 8d 84 24')
to_rax = instruction(method('ValueToRax'))
to_value = instruction(method('RaxToValue'))
read = method('ReadPackedElement')
read_payload = instruction(read.split('case 11: case 12:')[1])
read_tag = instruction(read.split('case 6:')[1])
write = method('WritePackedElement')
address_to_rdx = instruction(write)
write_payload = instruction(write.split('case 8:')[1])
write_tag = instruction(write.split('case 1:')[1])
compare = method('CompareRaxConstant')
move_r10 = instruction(compare)
cmp_rax_r10 = instruction(compare.split('Int64(')[1])
assert 'JumpCondition(0x85, target)' in method('JumpIfTagDiffers')

# SysV test function(tag, raw_payload, &matched_tag). Adapt the stack and
# argument locations, then run the emitter's raw read/write/compare opcodes.
b = bytearray(bytes.fromhex('48 83 ec 18 49 89 d3')) # reserve stack, save output pointer in r11

def add(x): b.extend(x)
def addr(offset): add(lea + struct.pack('<I', offset))
def store(offset, opcode):
    addr(offset); add(address_to_rdx + to_rax + opcode)
def load(offset, opcode):
    addr(offset); add(opcode + to_value)

add(bytes.fromhex('66 48 0f 6e c6')) # xmm0 = raw payload argument
store(0, write_payload)
add(bytes.fromhex('66 48 0f 6e c7')) # xmm0 = tag argument
store(8, write_tag)
# Number=0, the 17 explicit numeric kinds start at enum ordinal 5.
tags = [0] + list(range(5, 22))
for tag in tags:
    load(8, read_tag)
    add(to_rax + move_r10 + struct.pack('<Q', tag) + cmp_rax_r10)
    add(b'\x0f\x85'); fix = len(b); add(b'\0' * 4)
    load(0, read_payload); add(to_rax)
    add(bytes.fromhex('41 c6 03') + bytes([tag])) # matched tag
    add(bytes.fromhex('48 83 c4 18 c3'))
    struct.pack_into('<i', b, fix, len(b) - fix - 4)
add(bytes.fromhex('41 c6 03 ff 31 c0 48 83 c4 18 c3'))
mem = mmap.mmap(-1, len(b), prot=mmap.PROT_READ | mmap.PROT_WRITE | mmap.PROT_EXEC)
mem.write(b)
fn = ctypes.CFUNCTYPE(ctypes.c_uint64, ctypes.c_uint64, ctypes.c_uint64,
                      ctypes.POINTER(ctypes.c_uint8))(ctypes.addressof(ctypes.c_char.from_buffer(mem)))
rng = random.Random(87)
count = 0
for tag in range(256):
    for value in [0, 1, 127, 255, 2**63, 2**64-1, 0x8000000000000000, 0x3ff8000000000000] + [rng.getrandbits(64) for _ in range(32)]:
        matched = ctypes.c_uint8(254)
        actual = fn(tag, value, ctypes.byref(matched))
        assert (actual, matched.value) == ((value, tag) if tag in tags else (0, 255)), (tag, value)
        count += 1
print(f'{count} tagged-cell opcode checks passed')

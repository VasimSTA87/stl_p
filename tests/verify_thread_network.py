"""Exercise worker network instruction sequences on Linux x86-64.
Small SysV adapters replace Win64 stack loads and runtime failure handlers.
No sockets or Windows imports are required for this test.
"""
import ctypes as c
import mmap
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import re
import struct

root = Path(__file__).resolve().parents[1] / 'STL/Compiler/Native'
src = (root / 'X64Emitter.cs').read_text()
compiler = (root / 'NativeCompiler.cs').read_text()
assert 'WorkerBytes = 65536' in src and 'TcpCapacity = 64, TcpSlotSize = 64, TcpHeaderSize = 32' in src
assert 'EndWorkerNetwork(workerFree)' in compiler
assert 'if (privateNetwork) emitter.BeginWorkerNetwork(workerAlloc)' in compiler
assert 'Mark(workerNet ? workerFind : tcpFind)' in src
assert 'Mark(workerNet ? workerPoll : tcpPollRuntime)' in src
assert 'CallRaw(workerCloseAll)' in src
assert 'Emit(0x4C, 0x89, 0xBC, 0x24); Int32(savedNetworkRegister)' in src
assert 'Emit(0x4C, 0x8B, 0xBC, 0x24); Int32(savedNetworkRegister)' in src

def between(start, end):
    return src.split(start, 1)[1].split(end, 1)[0]

def literal(text):
    return b''.join(bytes(int(x.strip(), 0) for x in arg.split(','))
                    for arg in re.findall(r'\bEmit\(([^)]*)\);', text))

def u32(n):
    return struct.pack('<I', n)

pages = []
def machine(code, argc):
    page = mmap.mmap(-1, 8192, prot=mmap.PROT_READ | mmap.PROT_WRITE)
    page.write(code)
    base = c.addressof(c.c_char.from_buffer(page))
    assert len(code) < 4096
    assert c.CDLL(None).mprotect(c.c_void_p(base), 4096, 5) == 0
    pages.append(page)
    return c.CFUNCTYPE(c.c_uint64, *([c.c_uint64] * argc))(base)

# R15 is nonvolatile. Adapt RDI, RSI, RDX to private base, pointer, count.
prefix = bytes.fromhex('41574c8bff4889f14889d0')
suffix = bytes.fromhex('415fc3')
check = between('private void CheckNetworkRange(', 'private void SocketTableStart(')
body = check.split('LoadPointerRcx(address);',1)[1].split('LoadSlot(address);',1)[0]
code = bytearray(prefix)
jumps = []
for name, arg in re.findall(r'(Emit|Int32|RuntimeCheck)\(([^)]*)\);',body):
    if name == 'Emit':
        code.extend(literal('Emit('+arg+');'))
    elif name == 'Int32':
        code.extend(u32({'WorkerData':4128, 'WorkerBytes':65536}[arg]))
    else:
        code.extend([0x0f,int(arg.split(',')[0],0)^1])
        jumps.append(len(code))
        code.extend(u32(0))
code.extend(bytes.fromhex('b801000000') + suffix)
assert len(jumps)==2
for offset in jumps:
    code[offset:offset+4] = u32(len(code)-offset-4)
code.extend(bytes.fromhex('31c0') + suffix)
fits = machine(code,3)
for base in (0x10000,0x123456780000):
    for off in (-4128,-1,0,1,65534,65535,65536,65537):
        for count in (0,1,2,65535,65536,65537,2**64-1):
            assert fits(base,base+4128+off,count)==(0<=off<65536 and count<=65536-off)
    assert not fits(base,2**64-1,1) and not fits(base,0,0)

# Execute the actual publication sequence against a shared aligned counter
# in the second page. RCX points into a different registry for each worker.
publish = between('// One process-wide sequence', 'SocketCountChange(kind == 2')
before,after = publish.split('DataReference(TcpRegistry());')
code = bytearray(prefix + literal(before.split('Int32(1)')[0])+u32(1)+literal(before.split('Int32(1)')[1]))
code.extend(u32(4096-len(code)-4))
code.extend(literal(after))
code.extend(suffix)
issue = machine(code,2)
reset = machine(prefix + literal(between('private void ClearWorkerSocketError()', 'private void TcpClearError()')) + suffix,1)
tables = [c.create_string_buffer(4128) for _ in range(8)]
def exercise(i):
    base = c.addressof(tables[i])
    c.c_uint64.from_address(base+16).value = 0xFEEDFACE00000001
    ids = []
    for n in range(3000):
        slot = base+32+64*(n%64)
        token = issue(base,slot)
        assert c.c_uint64.from_address(slot).value == token
        ids.append(token)
    reset(base)
    assert c.c_uint64.from_address(base+16).value == 0xFEEDFACE00000000
    return ids

with ThreadPoolExecutor(max_workers=8) as pool:
    tokens = sorted(t for group in pool.map(exercise,range(8)) for t in group)
assert tokens == [(3<<62)+n for n in range(1,24001)]
print('PASS worker buffer bounds, isolated errors, 24000 concurrent x64 socket token allocations')

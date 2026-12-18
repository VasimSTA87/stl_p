"""Execute only the new raw buffer-check instruction sequence, on Linux x64.
No memory access is attempted at the supplied addresses. Not an STL runtime test.
"""
import ctypes, mmap, platform, random, struct
assert platform.machine().lower() in ('x86_64','amd64')
MASK=(1<<64)-1
code=bytearray();labels={};fix=[]
def emit(h):code.extend(bytes.fromhex(h))
def mark(l):labels[l]=len(code)
def j(cc,l):
    emit('0f '+cc);fix.append((len(code),l));code.extend(b'\0'*4)
# SysV arguments -> RCX and RDX, then original checks from CheckBinaryBuffer.
emit('48 89 f9 48 89 f2')
emit('48 85 c9');j('84','null')
emit('48 85 d2');j('84','ok')
emit('48 8d 44 11 ff 48 39 c8');j('83','ok')
emit('b8 02 00 00 00 c3')
mark('null');emit('b8 01 00 00 00 c3')
mark('ok');emit('31 c0 c3')
for pos,l in fix:struct.pack_into('<i',code,pos,labels[l]-pos-4)
rng=random.Random(12)
cases=[(0,0),(0,1),(1,0),(1,1),(MASK,0),(MASK,1),(MASK,2),(MASK-3,4),(MASK-3,5)]
cases.extend((rng.getrandbits(64),rng.getrandbits(64)) for _ in range(10000))
with mmap.mmap(-1,len(code),prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC) as mem:
    mem.write(code)
    f=ctypes.CFUNCTYPE(ctypes.c_uint64,ctypes.c_uint64,ctypes.c_uint64)(ctypes.addressof(ctypes.c_char.from_buffer(mem)))
    for address,count in cases:
        expected=1 if address==0 else (2 if count and address+count-1>MASK else 0)
        assert f(address,count)==expected,(address,count,expected)
print(f'PASS {len(cases)} isolated x64 buffer-check cases')

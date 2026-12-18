"""Independent ctypes layout oracle + isolated executable x64 index checks.
This is not an execution of the STL compiler or generated Windows PE.
"""
import ctypes as C
import mmap
import platform
import random
import struct

R = random.Random(15)
MAX = 2**64-1
scalar = [C.c_uint8, C.c_uint16, C.c_uint32, C.c_uint64,
          C.c_int8, C.c_int16, C.c_int32, C.c_int64, C.c_float, C.c_double]
cases = 0

def align(n, a):
    return (n+a-1) & ~(a-1)

# Store previously independently verified schemas and construct arrays/nesting.
pool = [(c, C.sizeof(c), C.alignment(c)) for c in scalar]
for i in range(6000):
    union = bool(R.getrandbits(1))
    pack = R.choice([1, 2, 4, 8])
    fields = [R.choice(pool) for _ in range(R.randint(1, 8))]
    counts = [R.randint(1, 6) for _ in fields]
    if sum(s*n for (_,s,_),n in zip(fields,counts)) > 64*1024:
        continue
    field_types = [('f'+str(j), c if n==1 else c*n)
                   for j, ((c,_,_),n) in enumerate(zip(fields,counts))]
    t = type('Layout'+str(i), (C.Union if union else C.Structure,),
             {'_pack_': pack, '_fields_': field_types})
    cursor, alignment = 0, 1
    for j, ((c,s,a),n) in enumerate(zip(fields,counts)):
        a = min(a,pack)
        off = 0 if union else align(cursor,a)
        assert getattr(t,'f'+str(j)).offset == off
        assert C.sizeof(field_types[j][1]) == s*n
        cursor = max(cursor,off+s*n)
        alignment = max(alignment,a)
        # Check actual element addresses for a selected index.
        obj=t()
        k=R.randrange(n)
        if n>1:
            arr=getattr(obj,'f'+str(j))
            assert C.addressof(arr)+k*C.sizeof(c)-C.addressof(obj) == off+k*s
        cases += 1
    size=align(cursor,alignment)
    assert C.alignment(t)==alignment and C.sizeof(t)==size
    if size<=4096:
        pool.append((t,size,alignment))
    cases+=1

if platform.machine().lower() not in ('x86_64','amd64'):
    raise SystemExit(f'PASS {cases} independent layout checks; x64 checks need x64')
# SysV shim: move the sole argument from RDI to RAX, perform the exact
# cmp rax,r10 / jb sequence emitted by CheckRawElementIndex, return 0/1.
for count in [1,2,4,17,65536,64*1024*1024]:
    code=bytes.fromhex('48 89 f8 49 ba')+struct.pack('<Q',count)+bytes.fromhex(
        '4c 39 d0 0f 82 03 00 00 00 31 c0 c3 b8 01 00 00 00 c3')
    with mmap.mmap(-1,len(code),prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC) as m:
        m.write(code)
        f=C.CFUNCTYPE(C.c_uint64,C.c_uint64)(C.addressof(C.c_char.from_buffer(m)))
        for index in [0,count-1,count,count+1,MAX]+[R.randrange(2*count) for _ in range(1000)]+[R.getrandbits(64) for _ in range(1000)]:
            assert f(index)==(index<count),(count,index)
            cases+=1
        del f

print(f'PASS {cases} independent composite-layout, element-offset and isolated x64 bounds checks')

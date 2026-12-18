"""Linux x86_64 independent Win64 ABI and bit-slice machine-code tests.

Compiles the portable C fixture with GCC ms_abi and executes isolated call
shims mirroring the emitter's register/stack MOV instructions. No C# compiler
or Windows PE is built. Requires GCC, Python 3 and x64 Linux.
"""
import ctypes as C
import mmap
import pathlib
import platform
import random
import struct
import subprocess
import tempfile

if platform.machine().lower() not in ('x86_64','amd64') or platform.system()!='Linux':
    raise SystemExit('Requires Linux x64')
R = random.Random(17)
MASK = (1 << 64) - 1
checks = 0
def run(b, argtypes=(), args=()):
    with mmap.mmap(-1,len(b),prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC) as m:
        m.write(b)
        f=C.CFUNCTYPE(C.c_uint64,*argtypes)(C.addressof(C.c_char.from_buffer(m)))
        result=f(*args)
        del f
        return result
def w32(n): return struct.pack('<I',n)
def w64(n): return struct.pack('<Q',n & MASK)
def float_word(n, single=False):
    return int.from_bytes(struct.pack('<f' if single else '<d', n), 'little')
def aligned(data):
    buf=C.create_string_buffer(len(data)+15)
    addr=(C.addressof(buf)+15)&~15
    C.memmove(addr,data,len(data))
    return buf,addr
def call_ms(lib,name,arguments,return_size=0):
    """arguments are prepared ABI words; type g/f/d. Large aggregates are
    supplied as private aligned pointers, just as in the emitter."""
    hidden = bool(return_size and return_size not in (1,2,4,8))
    keep=None
    if hidden:
        keep,out=aligned(bytes(return_size))
        arguments=[('g',out)]+arguments
    assert len(arguments)<=12
    # RSP aligned at call, first 96 bytes for 12 Win64 argument slots.
    b=bytearray(bytes.fromhex('48 81 ec')+w32(248))
    for i,(_,value) in enumerate(arguments):
        b+=bytes.fromhex('48 b8')+w64(value)+bytes.fromhex('48 89 84 24')+w32(112+8*i)
    for i in range(4,len(arguments)):
        b+=bytes.fromhex('48 8b 84 24')+w32(112+8*i)+bytes.fromhex('48 89 84 24')+w32(8*i)
    for i,(kind,_) in enumerate(arguments[:4]):
        slot=112+8*i
        if kind=='g':
            b+=bytes.fromhex(['48 8b 8c 24','48 8b 94 24','4c 8b 84 24','4c 8b 8c 24'][i])+w32(slot)
        else:
            b+=bytes([0xf3 if kind=='f' else 0xf2,0x0f,0x10,0x84+8*i,0x24])+w32(slot)
    b+=bytes.fromhex('48 b8')+w64(C.cast(getattr(lib,name),C.c_void_p).value)+bytes.fromhex('ff d0')
    b+=bytes.fromhex('48 81 c4')+w32(248)+bytes.fromhex('c3')
    result=run(b)
    if hidden:
        assert result==out
        return C.string_at(out,return_size)
    return result & ((1 << (return_size*8))-1) if return_size else result

with tempfile.TemporaryDirectory() as d:
    so=pathlib.Path(d)/'fixture.so'
    src=pathlib.Path(__file__).with_name('NativeAggregateFixture.c')
    subprocess.run(['gcc','-shared','-fPIC','-O2','-Wall','-Wextra','-Werror',str(src),'-o',str(so)],check=True)
    lib=C.CDLL(str(so))
    for _ in range(1000):
        x=R.getrandbits(8)
        assert call_ms(lib,'turn1',[('g',x)],1)==(x^0xa5); checks+=1
        x=R.getrandbits(16)
        assert call_ms(lib,'turn2',[('g',x)],2)==(x^0xa55a); checks+=1
        x=R.getrandbits(64)
        assert call_ms(lib,'turn8',[('g',x)],8)==(x^0xfedcba9876543210); checks+=1
        x=R.randrange(1000)/2
        assert call_ms(lib,'turn4',[('g',float_word(x,True))],4)==float_word(x+1.5,True); checks+=1
        data=bytes(R.randrange(256) for _ in range(3)); keep,p=aligned(data)
        assert call_ms(lib,'turn3',[('g',p)],3)==data[::-1]; checks+=1
        x,y,z=(R.randrange(10000) for _ in range(3))
        keep2,q=aligned(struct.pack('<QQQ',x,y,z))
        b,c,d,e,f=(R.randrange(1000) for _ in range(5))
        args=[('g',q),('d',float_word(b)),('g',c),('f',float_word(d,True)),('g',e),('g',f)]
        assert struct.unpack('<QQQ',call_ms(lib,'mix24',args,24))==(x+b,y+c+e,z+d+f); checks+=1
        assert call_ms(lib,'snapshot24',[('g',q),('g',c)])==x+c; checks+=1
        # Snapshot helper deliberately writes its value-copy, so use a new copy
        # for calls requiring the original value (the STL emitter does this).
        assert call_ms(lib,'mixed',[('g',x),('d',float_word(b)),('g',p),('f',float_word(d,True)),('g',e),('g',f)])==x+b+data[1]+d+e+f; checks+=1
        v=[R.randrange(1000) for _ in range(11)]
        args=[('d',float_word(v[0])),('g',v[1]),('f',float_word(v[2],True))]+[('g',n) for n in v[3:]]
        assert struct.unpack('<QQQ',call_ms(lib,'mix11',args,24))==(sum(v[:3]),sum(v[3:7]),sum(v[7:])); checks+=1
        vals=[R.randrange(1000) for _ in range(12)]
        assert call_ms(lib,'mix12',[('g',n) for n in vals],2)==sum(vals); checks+=1

# Isolated bit read/RMW instructions, with byte guards around each storage unit.
loads={8:'0f b6 07',16:'0f b7 07',32:'8b 07',64:'48 8b 07'}
stores={8:'88 07',16:'66 89 07',32:'89 07',64:'48 89 07'}
for storage in (8,16,32,64):
    n=storage//8
    for offset in range(storage):
        for width in range(1,storage-offset+1):
            mask=(1<<width)-1
            # Source memory in RDI, new value in RSI. Match emitter mask/shifts.
            load=bytes.fromhex(loads[storage])
            read=load
            if offset: read+=bytes([0x48,0xc1,0xe8,offset])
            if width<64: read+=bytes.fromhex('49 ba')+w64(mask)+bytes.fromhex('4c 21 d0')
            read+=b'\xc3'
            write=load+bytes.fromhex('49 ba')+w64(~(mask<<offset))+bytes.fromhex('4c 21 d0 48 89 f2')
            if offset: write+=bytes([0x48,0xc1,0xe2,offset])
            write+=bytes.fromhex('48 09 d0')+bytes.fromhex(stores[storage])+bytes.fromhex('48 89 f0 c3')
            old=R.getrandbits(storage); value=R.getrandbits(width)
            data=C.create_string_buffer(b'\xaa'+old.to_bytes(n,'little')+b'\xbb')
            addr=C.addressof(data)+1
            assert run(read,(C.c_uint64,),(addr,))==(old>>offset)&mask
            assert run(write,(C.c_uint64,C.c_uint64),(addr,value))==value
            expected=(old&~(mask<<offset))|(value<<offset)
            assert C.string_at(addr-1,n+2)==b'\xaa'+expected.to_bytes(n,'little')+b'\xbb'
            checks+=3
print(f'PASS {checks} isolated Win64 ABI and bit-slice machine-code checks')

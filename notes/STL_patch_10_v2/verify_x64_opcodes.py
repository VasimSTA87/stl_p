import ctypes,mmap,random
rng=random.Random(1234)
# Independently execute the same x86-64 instruction encodings on this Linux x64 host.
def run(code,a,b):
    # SysV test harness: RDI->RAX, RSI->R10; return RAX. Native uses XMM0/stack.
    raw=bytes.fromhex('48 89 f8 49 89 f2')+code+b'\xc3'
    with mmap.mmap(-1,len(raw),prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC) as page:
        page.write(raw)
        f=ctypes.CFUNCTYPE(ctypes.c_uint64,ctypes.c_uint64,ctypes.c_uint64)(ctypes.addressof(ctypes.c_char.from_buffer(page)))
        return f(a,b)
MASK=(1<<64)-1
def canonical(x,w,unsigned):
    x &= (1<<w)-1
    if not unsigned and x & (1<<(w-1)): x-=1<<w
    return x & MASK
def normalize(w,unsigned):
    if w==64: return b''
    shift=64-w
    return bytes([0x48,0xc1,0xe0,shift,0x48,0xc1,0xe8 if unsigned else 0xf8,shift])
n=0
for w,unsigned in [(1,True)]+[(w,u) for w in [8,16,32,64] for u in [True,False]]:
    for _ in range(100):
        a=canonical(rng.getrandbits(w),w,unsigned); b=canonical(rng.getrandbits(w),w,unsigned)
        shift=rng.randrange(w)
        s=a if unsigned or a<1<<63 else a-(1<<64)
        cases=[('4c 21 d0',b,a&b),('4c 09 d0',b,a|b),('4c 31 d0',b,a^b),('48 f7 d0',0,~a),
               ('4c 89 d1 48 d3 e0',shift,a<<shift),
               ('4c 89 d1 48 d3 '+('e8' if unsigned else 'f8'),shift,s>>shift)]
        for op,right,expected in cases:
            assert run(bytes.fromhex(op)+normalize(w,unsigned),a,right)==canonical(expected,w,unsigned),(w,unsigned,op)
            n+=1
# Test successful alignment with the actual address arithmetic instruction bytes.
for _ in range(1000):
    a=rng.getrandbits(64); align=1<<rng.randrange(64); mask=align-1
    down=bytes.fromhex('4d 8d 5a ff 49 f7 d3 4c 21 d8')
    assert run(down,a,align)==a&~mask; n+=1
    if a<=MASK-mask:
        up=bytes.fromhex('4d 8d 5a ff 4c 01 d8 49 f7 d3 4c 21 d8')
        assert run(up,a,align)==(a+mask)&~mask; n+=1
print(f'PASS {n} isolated x64 opcode cases (not the STL compiler or Windows runtime)')

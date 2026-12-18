"""Execute isolated x64 instruction bodies from patch 11 on Linux x86-64.
This is not execution of STL or a validation of the Windows runtime/ABI.
Only scratch buffers owned by this process are accessed.
"""
import ctypes as C, mmap, random, struct, platform
assert platform.machine().lower() in ('x86_64','amd64')
rng=random.Random(11)
MASK=(1<<64)-1
class Body:
    def __init__(self): self.code=bytearray();self.labels={};self.fix=[]
    def emit(self,h): self.code.extend(bytes.fromhex(h))
    def mark(self,l): self.labels[l]=len(self.code)
    def j(self,cc,l):
        self.emit('0f '+cc)
        self.fix.append((len(self.code),l)); self.code.extend(b'\0'*4)
    def finish(self):
        self.emit('c3')
        for pos,label in self.fix:
            struct.pack_into('<i',self.code,pos,self.labels[label]-pos-4)
        return self.code
def run(code,*args):
    with mmap.mmap(-1,len(code),prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC) as m:
        m.write(code)
        f=C.CFUNCTYPE(C.c_uint64,*([C.c_uint64]*len(args)))(C.addressof(C.c_char.from_buffer(m)))
        return f(*args)
def scan(mode):
    b=Body()
    # SysV argument adaptation (RDI,RSI,RDX -> RCX,DL,R8).
    b.emit('48 89 f9 49 89 d0 48 89 f2 31 c0')
    last=mode=='last'; count=mode=='count'
    if last:b.emit('4c 89 c0')
    b.emit('4d 85 c0');b.j('84','end' if count else 'miss')
    b.emit('4e 8d 5c 01 ff 49 39 cb');b.j('83','rangeok')
    b.emit('48 c7 c0 fe ff ff ff c3');b.mark('rangeok')
    if count:b.emit('45 31 c9')
    b.mark('loop')
    if last:b.emit('48 ff c8')
    b.emit('38 14 01')
    if count:b.emit('41 0f 94 c2 45 0f b6 d2 4d 01 d1')
    else:b.j('84','end')
    if last:
        b.emit('48 85 c0');b.j('85','loop')
    else:
        b.emit('48 ff c0 4c 39 c0');b.j('82','loop')
    if count:b.emit('4c 89 c8')
    else:
        b.mark('miss');b.emit('48 c7 c0 ff ff ff ff')
    b.mark('end');return b.finish()
def reverse():
    b=Body()
    # SysV RDI, RSI -> RCX, R8.
    b.emit('48 89 f9 49 89 f0 48 89 c8 49 83 f8 01');b.j('86','end')
    b.emit('4a 8d 54 01 ff 48 39 ca');b.j('83','rangeok')
    b.emit('48 c7 c0 fe ff ff ff c3');b.mark('rangeok')
    b.mark('loop')
    b.emit('44 8a 09 44 8a 12 44 88 11 44 88 0a 48 ff c1 48 ff ca 48 39 d1')
    b.j('82','loop');b.mark('end');return b.finish()
loads={8:'0f b6 00',16:'0f b7 00',32:'8b 00',64:'48 8b 00'}
stores={8:'88 01',16:'66 89 01',32:'89 01',64:'48 89 01'}
swaps={16:'66 c1 c8 08',32:'0f c8',64:'48 0f c8'}
signs={8:'48 0f be c0',16:'48 0f bf c0',32:'48 63 c0',64:''}
n=0
for w in (8,16,32,64):
    for signed in (False,True):
        for order in ('little','big'):
            if w==8 and order=='big':continue
            extra=swaps[w] if order=='big' else ''
            read=bytes.fromhex('48 89 f8 '+loads[w]+' '+extra+' '+(signs[w] if signed else '')+' c3')
            store=bytes.fromhex('48 89 f9 48 89 f0 '+('48 89 c2 '+extra if extra else '')+' '+stores[w]+(' 48 89 d0' if extra else '')+' c3')
            for x in [0,(1<<w)-1,1<<(w-1)]+[rng.getrandbits(w) for _ in range(100)]:
                value=x-(1<<w) if signed and x>>(w-1) else x
                buf=C.create_string_buffer(b'Z'*12);ptr=C.addressof(buf)+1
                assert run(store,ptr,value&MASK)==value&MASK
                assert buf.raw[1:1+w//8]==x.to_bytes(w//8,order)
                assert buf.raw[:1]==b'Z' and buf.raw[1+w//8:12]==b'Z'*(11-w//8)
                assert run(read,ptr)==value&MASK
                n+=2
for size in range(70):
    for _ in range(20):
        data=bytes(rng.randrange(8) for _ in range(size));byte=rng.randrange(10)
        buf=C.create_string_buffer(b'Z'+data+b'Z');p=C.addressof(buf)+1
        for mode,result in [('first',data.find(bytes([byte]))),('last',data.rfind(bytes([byte]))),('count',data.count(byte))]:
            assert run(scan(mode),p,byte,size)==result&MASK
            n+=1
        assert run(reverse(),p,size)==p
        assert buf.raw[:size+2]==b'Z'+data[::-1]+b'Z'
        n+=1
# Overflow is rejected before either loop accesses memory.
assert run(scan('first'),MASK,0,2)==MASK-1
assert run(reverse(),MASK,2)==MASK-1
n+=2
print(f'PASS {n} isolated x64 cases')

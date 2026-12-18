"""Independent scalar-layout and isolated x64 instruction checks.
This does not compile or execute the STL Windows runtime.
"""
import ctypes as C, random, mmap, struct, platform
assert platform.machine().lower() in ('x86_64','amd64')
rng=random.Random(14)
MASK=(1<<64)-1
types={1:C.c_uint8,2:C.c_uint16,4:C.c_uint32,8:C.c_uint64}
def align(n,a):return (n+a-1)&~(a-1)
n=0
for widths in [[1,1,2,8,1],[1,2,4,4,8],[1,1,2,2,4,4,8,8]]+[
    [rng.choice((1,2,4,8)) for _ in range(rng.randrange(1,40))] for _ in range(5000)]:
    class Layout(C.Structure):
        _fields_=[('f'+str(i),types[w]) for i,w in enumerate(widths)]
    cursor=0
    for i,w in enumerate(widths):
        cursor=align(cursor,w)
        assert getattr(Layout,'f'+str(i)).offset==cursor
        cursor+=w
    assert C.alignment(Layout)==max(widths)
    assert C.sizeof(Layout)==align(cursor,max(widths))
    n+=1
class Code:
    def __init__(self):self.b=bytearray();self.labels={};self.refs=[]
    def emit(self,h):self.b.extend(bytes.fromhex(h))
    def label(self,n):self.labels[n]=len(self.b)
    def j(self,cc,n):
        self.emit('0f '+cc);self.refs.append((len(self.b),n));self.b.extend(b'\0'*4)
    def finish(self):
        for p,n in self.refs:struct.pack_into('<i',self.b,p,self.labels[n]-p-4)
        return self.b
def run(code,value):
    with mmap.mmap(-1,len(code),prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC) as m:
        m.write(code)
        f=C.CFUNCTYPE(C.c_uint64,C.c_uint64)(C.addressof(C.c_char.from_buffer(m)))
        return f(value)
def address(offset,size):
    c=Code()
    c.emit('48 89 f8 48 85 c0');c.j('85','nonnull')
    c.emit('31 c0 c3');c.label('nonnull')
    if offset:
        c.emit('48 05 '+struct.pack('<i',offset).hex());c.j('83','offsetok')
        c.emit('31 c0 c3');c.label('offsetok')
    if size>1:
        c.emit('48 89 c2 48 81 c2 '+struct.pack('<i',size-1).hex());c.j('83','rangeok')
        c.emit('31 c0 c3');c.label('rangeok')
    c.emit('c3');return c.finish()
def alloc(size):
    c=Code()
    c.emit('48 89 f8 48 85 c0');c.j('85','nonzero')
    c.emit('31 c0 c3');c.label('nonzero')
    c.emit('49 ba '+struct.pack('<Q',64*1024*1024//size).hex()+' 4c 39 d0')
    c.j('86','bounded');c.emit('31 c0 c3');c.label('bounded')
    c.emit('48 69 c0 '+struct.pack('<i',size).hex()+' c3');return c.finish()
for offset,size in [(0,1),(0,24),(8,8),(16,1),(64,8),(1024,32)]:
    code=address(offset,size)
    for base in [0,1,MASK,MASK-offset,MASK-offset-size+1]+[
        rng.getrandbits(64) for _ in range(1000)]:
        expected=base+offset if base and base+offset+size-1<=MASK else 0
        assert run(code,base)==expected,(base,offset,size)
        n+=1
for size in (1,2,8,24,32,1024):
    code=alloc(size)
    limit=64*1024*1024//size
    for count in [0,1,limit,limit+1,MASK]+[rng.randrange(2*limit) for _ in range(500)]:
        assert run(code,count)==(count*size if 0<count<=limit else 0)
        n+=1
print(f'PASS {n} independent layout and isolated x64 address/allocation cases')

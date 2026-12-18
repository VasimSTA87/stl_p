"""Exercise isolated x64 arithmetic/packing instructions from patch 13.
Linux x64 only; not a test of the C# compiler, GC or Windows runtime.
"""
import ctypes as C,mmap,random,struct,platform
assert platform.machine().lower() in ('x86_64','amd64')
MASK=(1<<64)-1
rng=random.Random(13)
class Code:
    def __init__(self): self.b=bytearray();self.labels={};self.refs=[]
    def emit(self,h):self.b.extend(bytes.fromhex(h))
    def label(self,n):self.labels[n]=len(self.b)
    def j(self,cc,n):
        self.emit('0f '+cc);self.refs.append((len(self.b),n));self.b.extend(b'\0'*4)
    def finish(self):
        for p,n in self.refs:struct.pack_into('<i',self.b,p,self.labels[n]-p-4)
        return self.b
def run(code,*args):
    with mmap.mmap(-1,len(code),prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC) as m:
        m.write(code);f=C.CFUNCTYPE(C.c_uint64,*([C.c_uint64]*len(args)))(C.addressof(C.c_char.from_buffer(m)))
        return f(*args)
def packed_bytes(width):
    c=Code(); c.emit('48 89 f8') # sysv RDI -> RAX
    c.emit('49 ba '+struct.pack('<Q',10000000).hex()+' 4c 39 d0'); c.j('86','countok')
    c.emit('48 c7 c0 ff ff ff ff c3');c.label('countok')
    if width==0:c.emit('48 83 c0 07 48 c1 e8 03')
    elif width!=1:c.emit('48 c1 e0 '+{2:'01',4:'02',8:'03'}[width])
    c.emit('49 ba '+struct.pack('<Q',64*1024*1024).hex()+' 4c 39 d0');c.j('86','sizeok')
    c.emit('48 c7 c0 ff ff ff ff c3');c.label('sizeok');c.emit('c3')
    return c.finish()
def pointer_index():
    c=Code()
    # SysV arguments RDI (base), RSI (index), RDX (stride).
    # Stack slots reproduce the emitter's memory operand form.
    c.emit('48 83 ec 10 48 89 3c 24 48 89 74 24 08 48 89 d0')
    c.emit('4c 8b 94 24 08 00 00 00 49 f7 e2 48 85 d2');c.j('84','mulok')
    c.emit('48 c7 c0 ff ff ff ff')
    c.emit('48 83 c4 10 c3');c.label('mulok')
    c.emit('48 03 84 24 00 00 00 00');c.j('83','addok')
    c.emit('48 c7 c0 ff ff ff ff');c.label('addok');c.emit('48 83 c4 10 c3')
    return c.finish()
def tail_mask():
    c=Code()
    # RDI = fake object pointer, RSI = count, RDX = payload length
    c.emit('49 89 d0 48 89 fa 48 89 f1 83 e1 07');c.j('84','done')
    c.emit('b8 01 00 00 00 d3 e0 ff c8 42 20 44 02 0f')
    c.label('done');c.emit('31 c0 c3');return c.finish()
n=0
for width in (0,1,2,4,8):
    code=packed_bytes(width)
    for count in [0,1,7,8,9,10000000,10000001,MASK]+[rng.randrange(20000000) for _ in range(1000)]:
        result=(count+7)//8 if width==0 else count*width
        if count>10000000 or result>64*1024*1024: result=MASK
        assert run(code,count)==result,(width,count,result)
        n+=1
code=pointer_index()
for base,index,stride in [(MASK,0,999),(MASK,1,1),(0,MASK,2),(0,0,0),(7,3,4)]+[
    (rng.getrandbits(rng.randrange(65)),rng.getrandbits(rng.randrange(65)),rng.getrandbits(rng.randrange(65))) for _ in range(5000)]:
    x=base+index*stride
    assert run(code,base,index,stride)==(x if x<=MASK else MASK)
    n+=1
code=tail_mask()
for count in range(1,257):
    size=(count+7)//8
    # Canary header and footer permit checking that only padding bits changed.
    buf=C.create_string_buffer(b'H'*16+b'\xff'*size+b'Z')
    run(code,C.addressof(buf),count,size)
    last=255 if count%8==0 else (1<<(count%8))-1
    assert buf.raw[:16+size+1]==b'H'*16+b'\xff'*(size-1)+bytes([last])+b'Z'
    n+=1
print(f'PASS {n} isolated x64 sizing, pointer arithmetic and bit-padding cases')

"""Linux x64: run allocator, mark/sweep and request opcodes extracted from X64Emitter.
Use local stand-ins for frame setup and Win64 calloc/free. No C# build required.
"""
import ctypes as c
import mmap
import re
import struct
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

native = Path(__file__).resolve().parents[1]/'STL/Compiler/Native'
src = (native/'X64Emitter.cs').read_text()
compiler = (native/'NativeCompiler.cs').read_text()
assert src.count('PollAfterJoin();') == 2
assert 'if (gcControlUsed) emitter.EnableGcControl();' in compiler
assert 'WorkerGcQuery(name)' in compiler
def method(name):
    s = re.split(r'(?:private|public) void '+name+r'\([^)]*\)\s*\{',src)[1]
    return s.split('\n        }',1)[0]

# Relocate the selected emitter paths onto one code page and one data page.
names = ['Requested','Completed','Collections','LastFreed','Freed','Peak','Objects','Threshold','Disabled']
data = {'gcState + '+n:4096+i*8 for i,n in enumerate(names)}
data.update({'PeWriter.'+n:4176+i*8 for i,n in enumerate(['GcFrames','GcObjects','GcLive','GcBudget','CallocIat','FreeIat'])})
code = bytearray()
labels = {}
patches = []
def emit(b):
    code.extend(bytes.fromhex(b))
def ref(name):
    patches.append((len(code),name))
    code.extend(bytes(4))
def mark(name):
    assert name not in labels
    labels[name] = len(code)
def number(n):
    return struct.pack('<I',n)

def assemble(name,scope,slots):
    body = re.sub('//[^\n]*','',method(name))
    body = body.replace('else { Emit(0x48, 0x3D); Int32(8388608); }','')
    def target(x):
        return x if x in ('heapCollect','heapAllocate') else scope+'.'+x
    for fn,arg in re.findall(r'\b(\w+)\(([^();]*)\);',body):
        args=[v.strip() for v in arg.split(',')]
        if fn=='Emit': code.extend(int(x,0) for x in args)
        elif fn=='Int32': code.extend(number(slots[arg] if arg in slots else int(arg)))
        elif fn=='DataReference': ref(arg)
        elif fn=='Mark': mark(target(arg))
        elif fn=='Jump': emit('e9'); ref(target(arg))
        elif fn=='JumpCondition': code.extend([15,int(args[0],0)]); ref(target(args[1]))
        elif fn=='CallRaw': emit('e8'); ref(arg)
        elif fn=='CallImport': emit('ff15'); ref(arg)
        elif fn=='BeginFrame': emit('4881ec98000000')
        elif fn=='EndFrame': emit('4881c498000000c3')
        elif fn=='LoadPointerRcx': emit('488b8c24'); code.extend(number(slots[arg]))
        elif fn in ('GcAutoFlags','GcPendingFlags','GcBeginSweep','GcFinishSweep'):
            assemble(fn,scope,slots)
        elif fn=='LoadInteger': emit('48b8'); code.extend(struct.pack('<Q',int(arg)))
        elif fn=='RuntimeCheck':
            assert name=='GcRequest' and args[0]=='0x85'
            emit('75020f0b')
        elif fn=='StoreSlot': emit('f20f118424'); code.extend(number(slots[arg]))
        elif fn=='LoadSlot': emit('f20f108424'); code.extend(number(slots[arg]))
        elif fn not in ('NewSlot','Label','RaxToValue'): raise AssertionError((fn,arg))

assemble('EmitCollector','gc',dict(link=112,changed=120,ticket=128,before=136))
assemble('EmitAllocator','alloc',dict(size=112,charge=120))
mark('enabled'); assemble('GcAutoFlags','enabled',{}); assemble('GcEnabledResult','enabled',{}); emit('c3')
mark('exchange'); emit('4889f8'); assemble('GcExchangeDisabled','exchange',{}); assemble('GcEnabledResult','exchange',{}); emit('c3')
mark('request'); assemble('GcRequest','request',{}); emit('c3')
mark('poll'); emit('4883ec28'); assemble('GcPoll','poll',{}); emit('4883c428c3')
mark('allocate'); emit('4889f9e9'); ref('heapAllocate')
mark('join'); emit('4881ec9800000066480f6ec7')
assemble('PollAfterJoin','join',dict(result=112))
emit('66480f7ec04881c498000000c3')

u64 = c.c_uint64
blocks = {}
interrupt = False
@c.CFUNCTYPE(u64,u64,u64)
def allocate(n,one):
    assert one==1
    buf=c.create_string_buffer(n)
    blocks[c.addressof(buf)]=buf
    return c.addressof(buf)
@c.CFUNCTYPE(None,u64)
def release(p):
    global interrupt
    del blocks[p]
    if interrupt:
        interrupt=False
        request()  # deterministic request inside the sweep, after the snapshot

for name,callback in [('CallocIat',allocate),('FreeIat',release)]:
    mark(name)
    emit('4889cf4889d648b8')
    code.extend(struct.pack('<Q',c.cast(callback,c.c_void_p).value))
    emit('ffe0')
for pos,name in patches:
    addr=data[name] if name in data else labels[name]
    struct.pack_into('<i',code,pos,addr-pos-4)
assert len(code)<4096
page=mmap.mmap(-1,8192,prot=mmap.PROT_READ|mmap.PROT_WRITE)
base=c.addressof(c.c_char.from_buffer(page))
page.write(code)
assert c.CDLL(None).mprotect(c.c_void_p(base),4096,5)==0
def word(addr): return u64.from_address(addr)
def value(name): return word(base+data['gcState + '+name]).value
def func(name,n=0): return c.CFUNCTYPE(u64,*([u64]*n))(base+labels[name])
for name in ('CallocIat','FreeIat'):
    word(base+data['PeWriter.'+name]).value=base+labels[name]
request,poll,collect=func('request'),func('poll'),func('heapCollect')
alloc,join=func('allocate',1),func('join',1)
threshold=word(base+data['gcState + Threshold'])
threshold.value=8388608
assert poll()==0
# A live root references another allocation through a tagged legacy cell.
frame=(u64*3)()
frame[1]=c.addressof(frame)+24
word(base+data['PeWriter.GcFrames']).value=c.addressof(frame)
parent=alloc(24)
child=alloc(8)
word(parent-8).value |= 2<<32
word(parent).value=1
word(parent+8).value=child
word(parent+16).value=2
frame[2]=parent
garbage=alloc(16)
assert value('Objects')==3 and value('Peak')==96
assert request()==1 and request()==2
interrupt=True
assert poll()==1 and value('Completed')==2 and value('Requested')==3
assert value('Objects')==2 and value('LastFreed')==32 and garbage-16 not in blocks
assert child-16 in blocks and parent-16 in blocks
assert poll()==1 and poll()==0 and value('Collections')==2
frame[2]=0
assert collect()==0 and value('Freed')==96 and value('LastFreed')==64 and not blocks
assert request()==4
alloc(8)
assert value('Completed')==4 and value('Objects')==1
threshold.value=262144
alloc(8)
assert value('Collections')==5 and value('Objects')==1
def burst(_): return [request() for i in range(5000)]
with ThreadPoolExecutor(max_workers=8) as pool:
    ids=sorted(x for group in pool.map(burst,range(8)) for x in group)
assert ids==list(range(5,40005))
for result in (2**64-1,42):
    assert join(result)==result
assert value('Completed')==40004 and value('Collections')==6 and not blocks
print('PASS 40000 concurrent requests, in-sweep request, live graph, allocator, budget, full-width joins and reclamation')

enabled,exchange=func('enabled'),func('exchange',1)
assert enabled()==1 and exchange(1)==1 and exchange(1)==0 and enabled()==0
threshold.value=131072
alloc(8)
ticket=request()
alloc(8)
assert join(2**64-1)==2**64-1 and value('Completed')==ticket-1
assert value('Collections')==6 and len(blocks)==2
assert word(base+data['PeWriter.GcBudget']).value==262144
assert poll()==1 and enabled()==0 and not blocks and value('Completed')==ticket
alloc(8)
assert collect()==0 and enabled()==0 and not blocks
alloc(8)
assert exchange(0)==0 and exchange(0)==1 and enabled()==1 and value('Collections')==8
alloc(8)
assert value('Collections')==9 and len(blocks)==1
assert exchange(1)==1
ticket=request()
assert join(42)==42 and exchange(0)==0 and value('Completed')<ticket
assert join(42)==42 and value('Completed')==ticket and not blocks
print('PASS GC switches, deferred tickets, manual collection and resumed budget')

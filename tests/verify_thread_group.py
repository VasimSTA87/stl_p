"""Linux x64: execute group wait opcodes against a simulated Win64 wait."""
import ctypes as c
import mmap
from pathlib import Path
import re
import struct

src = (Path(__file__).resolve().parents[1]/'STL/Compiler/Native/X64Emitter.cs').read_text()
body = src.split('public void MachineThreadGroupWait(',1)[1].split('\n        }',1)[0]
body = body.split('var timedOut =',1)[1].split(';',2)[2]
body = re.sub('//[^\n]*','',body)
assert 'ThreadCapacity = 64, ThreadSlotSize = 64, ThreadHeaderSize = 32' in src
u64 = c.c_uint64
memory = mmap.mmap(-1,12288,prot=mmap.PROT_READ|mmap.PROT_WRITE)
base = c.addressof(c.c_char.from_buffer(memory))
data = {'registry + ThreadHeaderSize':4128, 'registry + 16':4112,
        'handles':8256, 'tokens':8768, 'wait.IatOffset':9280}
code = bytearray()
def emit(h):
    code.extend(bytes.fromhex(h))
def build(all_mode, poll):
    start = len(code)
    # Reserve home space and save the timeout argument.
    emit('4883ec2848897c2420')
    labels = dict(data)
    fixups = []
    def ref(target):
        fixups.append((len(code),target))
        emit('00000000')
    path = re.sub(r'if \(timeout < 0\) (.*?;)\s*else (.*?;)',lambda m:m[1 if poll else 2],body)
    path = re.sub(r'if \(all\) (.*?;)\s*else\s*\{([^}]+)\}',lambda m:m[1 if all_mode else 2],path)
    path = path.replace('all ? 1UL : 0UL',str(all_mode)).replace('all ? 1 : 0',str(all_mode))
    path = path.replace('ThreadSlotSize','64').replace('ThreadCapacity','64')
    for stmt in path.split(';'):
        if not stmt.strip(): continue
        name, args = re.fullmatch(r'(\w+)\((.*)\)',stmt.strip()).groups()
        a = args.split(', ')
        if name=='Emit': code.extend(int(x,0) for x in a)
        elif name=='DataReference': ref(args)
        elif name=='Int32': code.extend(struct.pack('<I',int(args)))
        elif name=='Mark': labels[args]=len(code)
        elif name=='JumpCondition': code.extend([15,int(a[0],0)]); ref(a[1])
        elif name=='Jump': emit('e9'); ref(args)
        elif name=='LoadR9': emit('4c8b4c2420')
        elif name=='CallImport': emit('ff15'); ref(args)
        elif name=='RuntimeCheck':
            # Substitute a distinct failure result for the process exit.
            code.extend([int(a[0],0)-16,10])
            emit('b8ffffffffe9'); ref('done')
        elif name=='LoadInteger': emit('48b8'); code.extend(struct.pack('<Q',int(args)))
        elif name!='RaxToValue': raise AssertionError(stmt)
    emit('4883c428c3')
    for pos,key in fixups:
        struct.pack_into('<i',code,pos,labels[key]-pos-4)
    return c.CFUNCTYPE(u64,u64)(base+start)

calls=[]
reply=0
@c.CFUNCTYPE(c.c_uint32,c.c_uint32,c.POINTER(u64),c.c_uint32,c.c_uint32)
def wait(count, handles, mode, timeout):
    calls.append((list(handles[:min(count,64)]), mode, timeout))
    return reply

variants={(mode,poll):build(mode,poll) for mode in range(2) for poll in range(2)}
u64.from_address(base+data['wait.IatOffset']).value=base+len(code)
# RCX,RDX,R8,R9 -> RDI,RSI,RDX,RCX
emit('4889cf4889d64c89c24c89c948b8')
code.extend(struct.pack('<Q',c.cast(wait,c.c_void_p).value))
emit('ffe0')
assert len(code)<4096
memory.write(code)
assert c.CDLL(None).mprotect(c.c_void_p(base),4096,5)==0
for slots in [[],[63],[0,17,62],list(range(64)),[3,15]]:
    registry=(u64*516).from_address(base+4096)
    registry[:]=[0]*516
    registry[2]=len(slots)
    tokens=[(1<<61)+i*257 for i in slots]
    handles=[(1<<55)+i*31 for i in slots]
    for i,t,h in zip(slots,tokens,handles):
        registry[4+i*8+5]=t
        registry[4+i*8+6]=h
    original=bytes(registry)
    for (mode,poll),fn in variants.items():
        for reply in list(range(len(slots)))+[258,0xffffffff,len(slots)]:
            calls.clear()
            result=fn(0xffffffff)
            if not slots:
                assert result==mode and not calls
                continue
            assert calls==[(handles,mode,0 if poll else 0xffffffff)]
            expected=(0 if reply==258 else 0xffffffff if reply>=len(slots)
                      else 1 if mode else tokens[reply])
            assert result==expected and original==bytes(registry)
print('PASS x64 wait groups: empty, sparse, full, reuse, timeout, failure, 64-bit tokens and Win64 arguments')

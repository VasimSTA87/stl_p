"""Linux x64. Exercise emitted result handling with synthetic Win32 replies."""
import ctypes as c
import mmap
from pathlib import Path
import re
import struct

root = Path(__file__).resolve().parents[1]
src = (root/'STL/Compiler/Native/X64Emitter.cs').read_text()
lib = (root/'STL/LIb/Functions.cs').read_text()
body = src.split('public void PathOperation(',1)[1].split('private void PathNumber()',1)[0]
convert = src.split('private void PathNumber()',1)[1].split('}',1)[0]
code = bytearray()
page = mmap.mmap(-1,8192,prot=mmap.PROT_READ|mmap.PROT_WRITE)
base = c.addressof(c.c_char.from_buffer(page))
error = c.c_uint32.from_address(base+4096)
masks = {'existsDir':16,'pathKind':16,'pathHidden':2,'pathReadOnly':1,'pathReparse':1024}
for name,mask in masks.items():
    assert re.search('case "' + name + '":.*?return '+str(mask)+';',lib)

def assemble(name):
    query = name in masks or name in ('pathAttributes','existsPath')
    if name=='fsError':
        path=body.split('if (name == "fsError")',1)[1].split('return;',1)[0]
    else:
        path='if (query)'+body.split('if (query)',1)[1]
        path=re.sub(r'if \(query\) (.*?;).*?\n\s*else (.*?;)',lambda m:m[1 if query else 2],path)
        head,tail=path.split('if (!query || name == "existsPath")')
        simple,flags=tail.split('else if (name != "pathAttributes")')
        flags,end=flags.split('Mark(done);')
        path=head+(simple if not query or name=='existsPath' else '' if name=='pathAttributes' else flags)+'Mark(done);'+end
        path=path.replace('if (name == "pathKind") Emit(0xFF, 0xC0);','Emit(0xFF, 0xC0);' if name=='pathKind' else '')
        path=path.replace('STL.LIb.PathFunction.Mask(name)',str(masks.get(name,0)))
    path=path.replace('PathNumber();',convert)
    path=re.sub('//[^\n]*','',path)
    start=len(code)
    code.extend(bytes.fromhex('89f8')) # EDI is the simulated API result
    labels={'pathError':4096}
    refs=[]
    for op,arg in re.findall(r'(\w+)\(([^()]*)\);',path):
        if op=='Emit': code.extend(int(x,0) for x in arg.split(','))
        elif op=='Int32': code.extend(struct.pack('<I',int(arg)))
        elif op=='CallImport':
            assert arg=='PeWriter.GetLastErrorIat'
            code.extend(bytes.fromhex('89f0')) # ESI is the simulated error
        elif op=='Mark': labels[arg]=len(code)
        elif op in ('JumpCondition','Jump','DataReference'):
            if op=='JumpCondition':
                cc,arg=arg.split(', ')
                code.extend([15,int(cc,0)])
            if op=='Jump': code.append(233)
            refs.append((len(code),arg))
            code.extend(bytes(4))
        else: assert op=='Label',op
    code.append(195)
    for pos,target in refs:
        struct.pack_into('<i',code,pos,labels[target]-pos-4)
    return c.CFUNCTYPE(c.c_double,c.c_uint32,c.c_uint32)(base+start)

actions=['createDir','removeDir','tryDeleteFile','tryMovePath','tryCopyFile']
functions={name:assemble(name) for name in list(masks)+['existsPath','pathAttributes','fsError']+actions}
assert len(code)<4096
page.write(code)
assert c.CDLL(None).mprotect(c.c_void_p(base),4096,5)==0
read=functions['fsError']
assert read(0,0)==0
for name,fn in functions.items():
    if name=='fsError': continue
    for err in (2,5,80,145,183,0x80000001):
        assert fn(0 if name in actions else 0xffffffff,err)==0
        assert read(0,0)==err and read(0,0)==err
        for attr in (1,2,3,16,32,1024,1040,0x80000012):
            expected=attr if name=='pathAttributes' else 1
            if name in masks: expected=int(bool(attr&masks[name]))+int(name=='pathKind')
            assert fn(attr,err)==expected and read(0,0)==0
print('PASS 13 path operations: flags, unsigned DWORDs, error persistence and reset (simulated Win32 replies)')

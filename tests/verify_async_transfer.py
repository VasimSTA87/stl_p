"""Run the actual extracted TCP/UDP-to-IOCP ownership-transfer stores.
The adapter supplies the looked-up slot and its full-width SOCKET, and
then checks the raw arguments that would be passed to the IOCP blob.
Linux x86-64; does not run the complete native compiler.
"""
import ctypes
import mmap
from pathlib import Path
import random
import re
import struct

s=(Path(__file__).resolve().parents[1]/"STL/Compiler/Native/X64Emitter.cs").read_text()
body=s.split("public void MachineNetAsyncAttach(",1)[1].split("private void CheckNetAsyncCapacity",1)[0]
first=body.split("int socket = NewSlot(), kind = NewSlot();",1)[1].split("for (int offset",1)[0]
clear=body.split("for (int offset",1)[1].split("var isUdp",1)[0]
branch=body.split("var isUdp",1)[1].split("MachineNetAsyncCall",1)[0]
code=bytearray.fromhex("4883ec284889f8488b4808") # reserve slots; RAX=record, RCX=raw socket
labels={}
fixups=[]
data_offset=512

def emit(text,offset=0):
    for n,args in re.findall(r"(Emit|Int32|DataReference|JumpCondition|Jump|Mark|TcpClearError)\(([^;]*?)\);",text):
        args=args.strip()
        if n=="Emit":
            for x in args.split(","):
                code.append(int(x.strip().replace("(byte)","").replace("offset",str(offset)),0))
        elif n=="Int32":
            code.extend(struct.pack("<i",{"socket":0,"kind":8}.get(args,0) if args in ("socket","kind") else int(args,0)))
        elif n=="DataReference":
            m=re.fullmatch(r"TcpRegistry\(\) \+ (\d+)",args)
            assert m,args
            displacement=data_offset+int(m.group(1))-(len(code)+4)
            code.extend(struct.pack("<i",displacement))
        elif n=="JumpCondition":
            cond,label=args.split(",")
            code.extend((0x0f,int(cond,0)))
            fixups.append((len(code),label.strip()));code.extend(b"\0"*4)
        elif n=="Jump":
            code.append(0xe9);fixups.append((len(code),args));code.extend(b"\0"*4)
        elif n=="Mark":
            labels[args]=len(code)
        else:
            assert n=="TcpClearError"
            emit(s.split("private void TcpClearError()",1)[1].split("private void TcpSaveError",1)[0])

emit(first)
for off in range(0,64,8):
    emit(clear,off)
emit(branch)
for pos,name in fixups:
    code[pos:pos+4]=struct.pack("<i",labels[name]-(pos+4))
code.extend(bytes.fromhex("488b0424488906488b442408488946084883c428c3"))
assert len(code)<data_offset
page=mmap.mmap(-1,4096,prot=mmap.PROT_READ|mmap.PROT_WRITE|mmap.PROT_EXEC)
page.write(code)
addr=ctypes.addressof(ctypes.c_char.from_buffer(page))
fn=ctypes.CFUNCTYPE(None,ctypes.c_void_p,ctypes.c_void_p)(addr)
rng=random.Random(28)
for i in range(4096):
    kind=i%2+1
    h=[0,0xffffffffffffffff,rng.getrandbits(64)][i%3]
    count1,count2=rng.randrange(1,65),rng.randrange(1,65)
    seq=rng.getrandbits(60)
    page[data_offset:data_offset+40]=struct.pack("<QQQQQ",seq,count1,0xfeedface0000ffff,count2,0xdeadbeef12345678)
    record=bytearray(rng.randbytes(64))
    struct.pack_into("<Q",record,8,h)
    struct.pack_into("<I",record,16,kind)
    buf=ctypes.create_string_buffer(b"leftSAFE"+record+b"rightSAFE")
    result=(ctypes.c_uint64*2)()
    fn(ctypes.addressof(buf)+8,result)
    assert tuple(result)==(h,kind)
    assert buf.raw[:8]==b"leftSAFE" and buf.raw[8:72]==b"\0"*64 and buf.raw[72:81]==b"rightSAFE"
    actual=struct.unpack("<QQQQQ",page[data_offset:data_offset+40])
    assert actual==(seq,count1-(kind==1),0xfeedface00000000,count2-(kind==2),0xdeadbeef12345678)
print("PASS 4096 exact ownership-transfer instruction sequences: full socket, kind, record zeroing, per-kind count, error and canaries")

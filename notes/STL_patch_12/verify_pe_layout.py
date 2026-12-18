"""Static PE import layout verification, not a generated PE or Windows test.
Run after applying patch 12, from the repository root.
"""
import re, struct, sys
from pathlib import Path
p=Path(sys.argv[1]) if len(sys.argv)>1 else Path("STL/Compiler/Native/PeWriter.cs")
s=p.read_text(encoding="utf-8-sig")
c={k:int(v,0) for k,v in re.findall(r"const int (\w+) = (0x[0-9a-fA-F]+|\d+);",s)}
lists=[x.split(", ") for x in re.findall(r"foreach \(int name in new\[\] \{ ([^}]+) \}\)",s)]
assert len(lists)==4 and lists[0]==lists[2] and lists[1]==lists[3]
crt,kernel=lists[:2]
assert len(crt)==25 and len(kernel)==11
assert crt[-4:]==["ReallocName","FerrorName","Fseek64Name","Ftell64Name"]
names=dict(re.findall(r'stream.Position = (\w+); w.Write\(\(ushort\)0\); AsciiZ\(w, "([^"]+)"\);',s))
assert set(names)==set(crt+kernel)
assert [names[n] for n in crt[-4:]]==["realloc","ferror","_fseeki64","_ftelli64"]
region=bytearray(c["DataSize"]); spans=[]
def claim(start,data,tag):
    end=start+len(data)
    assert 0<=start<end<=len(region),(tag,start,end)
    for x,y,t in spans:assert end<=x or start>=y,(tag,t,start,end,x,y)
    region[start:end]=data;spans.append((start,end,tag))
def table(start,items,tag):
    data=b"".join(struct.pack("<Q",0x5000+c[n]) for n in items)+b"\0"*8
    claim(start,data,tag)
def descriptor(lookup,dll,iat):
    return struct.pack("<IIIII",0x5000+c[lookup],0,0,0x5000+c[dll],0x5000+c[iat])
claim(0,descriptor("ImportLookup","DllName","PrintfIat")+descriptor("KernelLookup","KernelName","MultiByteToWideCharIat")+b"\0"*20,"descriptors")
for start,items in [("ImportLookup",crt),("KernelLookup",kernel),("PrintfIat",crt),("MultiByteToWideCharIat",kernel)]:
    table(c[start],items,start)
for start,items in [("PrintfIat",crt),("MultiByteToWideCharIat",kernel)]:
    for i,n in enumerate(items):assert c[n[:-4]+"Iat"]==c[start]+8*i,n
for n,name in names.items():claim(c[n],b"\0\0"+name.encode("ascii")+b"\0",n)
for n,v in {"DllName":"msvcrt.dll","KernelName":"kernel32.dll","Format":"%.15g","NewLineFormat":"%.15g\n","StringFormat":"%s","StringNewLineFormat":"%s\n"}.items():
    claim(c[n],v.encode()+b"\0",n)
for n in ("GcFrames","GcObjects","GcLive","GcBudget"):claim(c[n],b"\0"*8,n)
assert c["ImportLookup"]+8*(len(crt)+1)==c["KernelLookup"]
assert c["KernelLookup"]+8*(len(kernel)+1)==c["PrintfIat"]
assert c["PrintfIat"]+8*(len(crt)+1)==c["MultiByteToWideCharIat"]
assert c["MultiByteToWideCharIat"]+8*(len(kernel)+1)==c["PrintfIat"]+c["IatSize"]==c["PrintfName"]
assert c["GcBudget"]+8==c["DataSize"]
# Verify the copied contiguous IAT used when an extern declaration is present.
copied=region[c["PrintfIat"]:c["PrintfIat"]+c["IatSize"]]
for i,n in enumerate(crt):assert struct.unpack_from("<Q",copied,i*8)[0]==0x5000+c[n]
for i,n in enumerate(kernel):assert struct.unpack_from("<Q",copied,c["MultiByteToWideCharIat"]-c["PrintfIat"]+i*8)[0]==0x5000+c[n]
print(f"PASS {len(spans)} non-overlapping PE data regions; {len(crt)+len(kernel)} imports, IAT copy and terminators")

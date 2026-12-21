"""Run actual isolated multicast layout opcodes from X64Emitter.
Linux x86-64 only. The surrounding adapter and zeroing are not generated STL.
"""
import ctypes
import mmap
from pathlib import Path
import random
import re
import struct

root = Path(__file__).resolve().parents[1]
source = (root / "STL/Compiler/Native/X64Emitter.cs").read_text()
compiler = (root / "STL/Compiler/Native/NativeCompiler.cs").read_text()

def method(name, following):
    return source.split(name, 1)[1].split(following, 1)[0]

def emit_bytes(body, **values):
    code = bytearray()
    for name, args in re.findall(r"(Emit|Int32)\(([^;]+?)\);", body):
        if name == "Emit":
            code.extend(int(arg.strip(), 0) for arg in args.split(","))
        else:
            m = re.fullmatch(r"(\w+)(?: \+ (\d+))?", args.strip())
            assert m and m[1] in values, args
            code.extend(struct.pack("<i", values[m[1]] + int(m[2] or 0)))
    return bytes(code)

def u32(value):
    return struct.pack("<I", value)

def native(code, length, input_bytes=0, third=False):
    # Reserve 320 stack bytes, zero the whole private region, copy input
    # if needed; expose exactly length bytes in the caller's output.
    start = bytes.fromhex("4881ec") + u32(320)
    for i in range(0, 320, 8):
        start += bytes.fromhex("48c78424") + u32(i) + u32(0)
    if third:
        start += bytes.fromhex("4989d0")  # r8 = second input (SysV rdx)
    start += bytes.fromhex("4889fa")      # rdx = first input (SysV rdi)
    for i in range(0, input_bytes, 4):
        start += bytes.fromhex("8b82") + u32(i)
        start += bytes.fromhex("898424") + u32(288 + i)
    end = bytes.fromhex("4889f74889e6b9") + u32(length) + bytes.fromhex("f3a44881c4") + u32(320) + b"\xc3"
    body = start + code + end
    page = mmap.mmap(-1, len(body), prot=mmap.PROT_READ | mmap.PROT_WRITE | mmap.PROT_EXEC)
    page.write(body)
    ptr = ctypes.addressof(ctypes.c_char.from_buffer(page))
    return page, ctypes.CFUNCTYPE(None, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p)(ptr)

ipv4 = method("private void WriteMulticastIpv4(int value, int address)", "public void MachineUdpMembership4")
mreq6 = method("private void WriteMulticastMreq6(int address)", "private void WriteMulticastSockaddr6")
sock6 = method("private void WriteMulticastSockaddr6(int address)", "private void CheckMulticastEndpoint6")
join6 = method("public void MachineUdpMembership6(", "public void MachineUdpMulticastSet")
index = re.search(r"Emit\(0x8B, 0x42, 0x14, 0x89, 0x84, 0x24\); Int32\(request\);",join6)
assert index
# Three IPv4 fields in Windows order: group, source, interface.
a_region,a = native(emit_bytes(ipv4,value=288,address=0) +
                    emit_bytes(ipv4,value=296,address=4),8,input_bytes=12)
b_region,b = native(b"".join(emit_bytes(ipv4,value=288+i*4,address=i*4)
                             for i in range(3)),12,input_bytes=12)
c_region,c = native(emit_bytes(mreq6,address=0),24)
d_region,d = native(emit_bytes(index[0],request=0) +
                    emit_bytes(sock6,address=8) +
                    bytes.fromhex("4c89c2") + emit_bytes(sock6,address=136),264,third=True)
rng = random.Random(26)
for _ in range(4096):
    group,src,local = [rng.randrange(1 << 32) for _ in range(3)]
    values = ctypes.create_string_buffer(struct.pack("<III",group,src,local))
    out = ctypes.create_string_buffer(b"z"*32)
    a(values,out,None)
    assert out.raw[:8] == struct.pack(">II",group,local) and out.raw[8:32] == b"z"*24
    b(values,out,None)
    assert out.raw[:12] == struct.pack(">III",group,src,local) and out.raw[12:32] == b"z"*20
    g = rng.randbytes(16); ip = rng.randbytes(16)
    scope = rng.randrange(1<<32); scope2 = rng.randrange(1<<32)
    ge = ctypes.create_string_buffer(g + struct.pack("<HHI",123,0,scope))
    se = ctypes.create_string_buffer(ip + struct.pack("<HHI",456,0,scope2))
    c(ge,out,None)
    assert out.raw[:24] == g + struct.pack("<I",scope) + b"\0"*4
    assert out.raw[24:32] == b"z"*8
    result = ctypes.create_string_buffer(b"z"*272)
    d(ge,result,se)
    def storage(addr, index):
        return struct.pack("<H",23)+b"\0"*6+addr+struct.pack("<I",index)+b"\0"*100
    assert result.raw[:264] == struct.pack("<II",scope,0)+storage(g,scope)+storage(ip,scope2)
    assert result.raw[264:272] == b"z"*8

# Verify API lengths and dispatch use the Windows constants, separate from
# the executable layout check. Real Winsock calls still require Windows.
assert "SocketSetOptionBuffer(token, request, source < 0 ? 8 : 12, 0, option" in source
assert "SocketSetOptionBuffer(token, request, 20, 41, option" in source
assert "SocketSetOptionBuffer(token, request, 264, 41, option" in source
names = set(re.findall(r'case "(udp[^"]+)"',compiler.split("private static int MulticastMembershipOption",1)[1].split("private static bool IsMulticastIntrinsic",1)[0]))
assert len(names) == 28
editor = (root / "STL/Editor/Editor.cs").read_text()
assert all(n in editor for n in names)
print("PASS 16384 extracted multicast layout checks (IPv4/IPv6, source filters, scope, padding, canaries)")

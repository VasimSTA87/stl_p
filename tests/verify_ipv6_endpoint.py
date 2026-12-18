"""Execute isolated x86-64 instruction sequences extracted from the emitter.
Linux x86-64 only; no C# compiler or Windows PE is run.
"""
import ctypes
import mmap
from pathlib import Path
import random
import re
import struct

source = (Path(__file__).resolve().parents[1] / "STL/Compiler/Native/X64Emitter.cs").read_text()

def method(name, following):
    return source.split(name, 1)[1].split(following, 1)[0]

def emit_bytes(body, address=0, offset=0):
    code = bytearray()
    for name, args in re.findall(r"(Emit|Int32)\(([^;]+?)\);", body):
        if name == "Emit":
            for arg in args.split(","):
                arg = arg.strip().replace("(byte)", "").replace("offset", str(offset))
                code.append(int(arg, 0))
        else:
            m = re.fullmatch(r"address(?: \+ (\d+))?", args.strip())
            assert m, args
            code.extend(struct.pack("<i", address + int(m.group(1) or 0)))
    return bytes(code)

def native(code):
    page = mmap.mmap(-1, len(code), prot=mmap.PROT_READ | mmap.PROT_WRITE | mmap.PROT_EXEC)
    page.write(code)
    ptr = ctypes.addressof(ctypes.c_char.from_buffer(page))
    return page, ctypes.CFUNCTYPE(None, ctypes.c_void_p, ctypes.c_void_p)(ptr)

# SysV RDI=input, RSI=output -> Win64 emitter's RCX=input, RDX=output.
convert = emit_bytes(method("private void WriteIpv6Endpoint()", "private void CheckSocketAddress"))
region, to_record = native(bytes.fromhex("4889f94889f2") + convert + b"\xc3")
copy_body = method("private void CopyIpv6Endpoint()", "private void WriteIpv6Endpoint")
copy = b"".join(emit_bytes(copy_body, offset=x) for x in (0, 8, 16))
copy_region, copy_record = native(bytes.fromhex("4889f94889f2") + copy + b"\xc3")

# Build a private sockaddr at RSP+0 (zeroed). Execute the actual stores
# in MakeIpv6Sockaddr; validation, stack allocation and final copy are
# supplied by this small adapter, not the emitter.
make_body = method("private int MakeIpv6Sockaddr(int endpoint)", "public void MachineIpv6Parse")
make_body = make_body[make_body.index("Emit(0x66, 0xC7"):make_body.index("return address;")]
make = emit_bytes(make_body)
start = bytes.fromhex("4883ec284889fa31c0")
for x in (0, 8, 16, 24):
    start += bytes.fromhex("48894424") + bytes([x])
end = b""
for x in (0, 8, 16, 24):
    end += bytes.fromhex("488b4424") + bytes([x]) + bytes.fromhex("488946") + bytes([x])
end += bytes.fromhex("4883c428c3")
make_region, to_sockaddr = native(start + make + end)

rng = random.Random(24)
for i in range(4096):
    ip = rng.randbytes(16)
    port = rng.randrange(65536)
    scope = rng.randrange(1 << 32)
    flow = rng.randrange(1 << 32)
    endpoint = ip + struct.pack("<HHI", port, 0, scope)
    sockaddr = struct.pack("<H", 23) + struct.pack(">H", port) + struct.pack("<I", flow) + ip + struct.pack("<I", scope)
    a = ctypes.create_string_buffer(sockaddr)
    b = ctypes.create_string_buffer(b"x" * 32)
    to_record(a, b)
    assert b.raw[:24] == endpoint and b.raw[24:32] == b"x" * 8
    c = ctypes.create_string_buffer(b"x" * 32)
    copy_record(b, c)
    assert c.raw[:24] == endpoint and c.raw[24:32] == b"x" * 8
    d = ctypes.create_string_buffer(b"x" * 40)
    to_sockaddr(c, d)
    assert d.raw[:28] == sockaddr[:4] + b"\0" * 4 + sockaddr[8:28]
    assert d.raw[28:32] == b"\0" * 4 and d.raw[32:40] == b"x" * 8

assert "TcpSlotSize = 64" in source
assert "0x4C, 0x29, 0xD0, 0x48, 0xC1, 0xE8, 0x06" in source
print("PASS 12288 extracted IPv6 endpoint machine-code operations (random addresses, port, scope, canaries)")

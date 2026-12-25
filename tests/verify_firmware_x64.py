"""Linux x86-64 host test for the exact embedded start.S code, without a firmware VM."""
from pathlib import Path
import base64, ctypes as c, mmap, platform, re, struct, subprocess, tempfile

root = Path(__file__).resolve().parents[1]
assert platform.machine() == "x86_64"
cs = (root / "STL/Compiler/Native/Freestanding.cs").read_text()
blobs = {key: base64.b64decode(value) for key, value in
         re.findall(r'byte\[\] (\w+) = Convert.FromBase64String\("([^"]+)"\)', cs)}
host = r"""
#include <stdint.h>
#include <string.h>
#define ABI __attribute__((ms_abi))
typedef uint64_t (ABI *entry)(void *, void *);
static uint64_t status;
static uint64_t ABI output(void *self, uint16_t *text) {
    uint16_t *out = ((uint16_t **)self)[2];
    for (int i=0; i<127; ++i) {
        out[i]=text[i];
        if (!out[i]) return status;
    }
    return (1ULL<<63) | 1;
}
uint64_t run(void *code, uint16_t *out, uint64_t result, int mode) {
    void *console[3] = {0, (void*)output, out};
    void *system[9] = {0};
    system[8] = mode == 1 ? 0 : console;
    status = result;
    return ((entry)code)(0, mode == 2 ? 0 : system);
}
"""
with tempfile.TemporaryDirectory() as temp:
    path = Path(temp)
    obj = path / "start.o"
    subprocess.run(["as", "--64", str(root / "native/firmware/start.S"), "-o", obj], check=True)
    for section, parts in (("raw", ["RawEntry"]), ("efi", ["EfiEntry"]), ("abort", ["Abort"]),
                           ("console", ["Number", "Output"])):
        binary = path / section
        subprocess.run(["objcopy", "-j", "."+section, "-O", "binary", obj, binary], check=True)
        assert binary.read_bytes() == b"".join(blobs[p] for p in parts)
    so = path / "host.so"
    subprocess.run(["gcc", "-O2", "-shared", "-fPIC", "-x", "c", "-", "-o", so],
                   input=host.encode(), check=True)
    run = c.CDLL(str(so)).run
    run.argtypes = (c.c_void_p, c.c_void_p, c.c_uint64, c.c_int)
    run.restype = c.c_uint64

def execute(body, efi=True, status=0, mode=0):
    start = bytearray(blobs["EfiEntry" if efi else "RawEntry"])
    with mmap.mmap(-1, 8192, prot=mmap.PROT_READ | mmap.PROT_WRITE) as area:
        address = c.addressof(c.c_char.from_buffer(area))
        if efi:
            struct.pack_into("<i", start, 34, 4096-38)
            struct.pack_into("<Q", area, 4096, address + len(start))
        else:
            struct.pack_into("<i", start, 20, len(start)-24)
        area[:len(start)+len(body)] = start + body
        assert c.CDLL(None).mprotect(c.c_void_p(address), 4096, mmap.PROT_READ | mmap.PROT_EXEC) == 0
        out = c.create_string_buffer(256)
        result = run(address, out, status, mode)
        return result, out.raw.decode("utf-16-le").split("\0")[0]

abort = 0x8000000000000015
assert execute(bytes.fromhex("b82a000000c3"), False) == (42, "")
assert execute(blobs["Abort"], False)[0] == abort
assert execute(b"\xc3", mode=2)[0] == abort

def number(n, kind, newline):
    raw = struct.pack("<d", n) if kind == 2 else struct.pack("<Q", n % (1<<64))
    return (bytes.fromhex("4883ec2848b8") + raw + b"\xb9" + struct.pack("<I", kind) +
            b"\x41\xb8" + struct.pack("<I", newline) + bytes.fromhex("e80700000031c04883c428c3") +
            blobs["Number"] + blobs["Output"])

count = 0
for kind, ns in enumerate(((0, 1, 10, 2**63, 2**64-1),
                           (-2**63, -123, 0, 2**63-1), (-2**63, -17, -0.0, 0, 42, 2**52))):
    for n in ns:
        for newline in (0, 1):
            expected = str(int(n)) + "\r\n"*newline
            assert execute(number(n,kind,newline)) == (0,expected), (kind,n,newline,execute(number(n,kind,newline)))
            count += 1
for n in (0.5, float("inf"), float("nan"), 2**63):
    assert execute(number(n,2,0))[0] == abort
assert execute(number(99,0,0), mode=1)[0] == abort
assert execute(number(99,0,0), status=2**63+7)[0] == 2**63+7
message = "STL Україна 100%\r\n"
body = (bytes.fromhex("4883ec28488d15") + struct.pack("<i",12+len(blobs["Output"])) +
        bytes.fromhex("e80700000031c04883c428c3") + blobs["Output"] + (message+"\0").encode("utf-16-le"))
assert execute(body) == (0,message)
print("PASS firmware entry, raw return, UCS-2, %d numeric cases and error exits" % count)

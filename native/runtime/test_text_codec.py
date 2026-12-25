"""Exercise the embedded Win64 machine code on Linux x86-64 via an ABI bridge."""
import base64
import ctypes
import mmap
import pathlib
import random
import re
import struct
import subprocess
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
SOURCE = (ROOT / "STL/Compiler/Native/TextCodecBlob.cs").read_text()
CODE = base64.b64decode("".join(re.findall(r'"([A-Za-z0-9+/=]+)"', SOURCE.split("Tables =")[0])))
ERROR = 2**64 - 1
CODECS = ("ascii", "utf-8", "utf-16-le", "utf-32-le", "cp1251", "cp1252", "koi8_u")

with tempfile.TemporaryDirectory() as directory:
    path = pathlib.Path(directory)
    (path / "bridge.c").write_text("""
#include <stdint.h>
typedef uint64_t (__attribute__((ms_abi)) *codec)(const void *, void *, uint64_t, uint64_t);
uint64_t invoke(void *fn, const void *source, void *dest, uint64_t cap, uint64_t enc) {
    return ((codec)fn)(source, dest, cap, enc);
}
""")
    subprocess.run(["gcc", "-shared", "-fPIC", "-O2", str(path / "bridge.c"), "-o", str(path / "bridge.so")], check=True)
    invoke = ctypes.CDLL(str(path / "bridge.so")).invoke
    invoke.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint64, ctypes.c_uint64]
    invoke.restype = ctypes.c_uint64
    memory = mmap.mmap(-1, len(CODE), prot=mmap.PROT_READ | mmap.PROT_WRITE | mmap.PROT_EXEC)
    memory.write(CODE)
    fn = ctypes.addressof(ctypes.c_char.from_buffer(memory))

    def transcode(data, source_id, target_id, expected):
        obj = ctypes.create_string_buffer(struct.pack("<QBB6x", len(data), 6, source_id) + data)
        size = invoke(fn, obj, None, 40_000_000, target_id)
        if expected is None:
            assert size == ERROR, (data, source_id, target_id, size)
            return
        assert size == len(expected), (source_id, target_id, data, size, expected)
        out = ctypes.create_string_buffer(size + 1)
        assert invoke(fn, obj, out, size, target_id) == size
        assert out.raw[:size] == expected
        if size:
            assert invoke(fn, obj, out, size - 1, target_id) == ERROR

    rng = random.Random(42)
    samples = ["", "Hello108", "Україна", "Їжак", "À€", "😊", "a\0z", "𐍈", "\U0010ffff"]
    samples.extend("".join(chr(rng.choice([rng.randrange(128), rng.randrange(0x400, 0x500), rng.randrange(0x10000, 0x110000)])) for _ in range(8)) for _ in range(100))
    count = 0
    for src_id, src in enumerate(CODECS, 1):
        test_bytes = [bytes([b]) for b in range(256)]
        for sample in samples:
            try:
                test_bytes.append(sample.encode(src))
            except UnicodeError:
                pass
        test_bytes += [bytes(rng.randrange(256) for _ in range(rng.randrange(1, 14))) for _ in range(100)]
        for data in test_bytes:
            for dst_id, dst in enumerate(CODECS, 1):
                try:
                    expected = data.decode(src).encode(dst)
                except UnicodeError:
                    expected = None
                transcode(data, src_id, dst_id, expected)
                count += 1
    transcode(b"abc", 0, 2, None)
    transcode(b"abc", 2, 8, None)
    print("PASS", count + 2, "embedded codec comparisons against Python's strict codecs")
    memory.close()

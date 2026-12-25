"""Run the exact checked-in IOCP machine code with Win64 mock providers."""
import base64
import hashlib
from pathlib import Path
import re
import subprocess
import tempfile

root=Path(__file__).resolve().parents[1]
s=(root/"STL/Compiler/Native/AsyncRuntimeBlob.cs").read_text()
assert hashlib.sha256((root/"native/runtime/net_async.c").read_bytes()).hexdigest() in s
blob=base64.b64decode("".join(re.findall(r'"([A-Za-z0-9+/=]+)"',s)))
assert hashlib.sha256(blob).hexdigest() in s
compiler=(root/"STL/Compiler/Native/NativeCompiler.cs").read_text()
emitter=(root/"STL/Compiler/Native/X64Emitter.cs").read_text()
imports=compiler.split("private void PrepareNetAsyncImports()",1)[1].split("netAsyncImports = imports.ToArray()",1)[0]
assert re.findall(r'"([A-Za-z][A-Za-z0-9]+)"',imports)==[
    "CreateIoCompletionPort","GetQueuedCompletionStatus","CancelIoEx","CloseHandle","GetLastError","VirtualAlloc","VirtualFree",
    "WSASend","WSARecv","getpeername","closesocket","WSAGetLastError",
    "WSASocketW","bind","listen","getsockname","setsockopt","WSAIoctl","GetAddrInfoW","FreeAddrInfoW",
    "CreateThread","WaitForSingleObject","PostQueuedCompletionStatus","WSASendTo","WSARecvFrom"]
assert "WorldSize = 12528" in s
assert "imports.Length != 25" in emitter
assert 'CompareRaxConstant(0x0FFFFFFFFFFFFFFFUL);\n            RuntimeCheck(0x86, "tcp: token space exhausted");' in emitter
with tempfile.TemporaryDirectory() as d:
    d=Path(d)
    path=d/"async.bin"; path.write_bytes(blob)
    exe=d/"fixture"
    subprocess.run(["gcc","-std=c11","-O2","-maccumulate-outgoing-args","-Wall","-Wextra","-Werror",
                    str(root/"tests/NativeAsyncBlobFixture.c"),"-o",str(exe)],check=True)
    subprocess.run([str(exe),str(path)],check=True,timeout=15)

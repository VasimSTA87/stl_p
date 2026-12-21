"""Run the checked-in Win64 shared memory blob and verify the compiler ABI."""
import base64
import hashlib
from pathlib import Path
import re
import subprocess
import tempfile
from xml.etree import ElementTree

root = Path(__file__).resolve().parents[1]
native = root/'STL/Compiler/Native'
cs = (native/'SharedMemoryBlob.cs').read_text()
code = base64.b64decode(''.join(re.findall(r'"([A-Za-z0-9+/=]+)"',cs)),validate=True)
for data in [code,(root/'native/runtime/shared_memory.c').read_bytes()]:
    assert hashlib.sha256(data).hexdigest() in cs
assert 'WorldSize = 8264' in cs
project = ElementTree.parse(root/'STL/STL.csproj')
assert sum(x.get('Include') == r'Compiler\Native\SharedMemoryBlob.cs' for x in project.iter()) == 1
compiler = (native/'NativeCompiler.cs').read_text()
imports = compiler.split('sharedImports = new[]',1)[1].split('};',1)[0]
assert re.findall(r'"([A-Za-z]+)"',imports)==['VirtualAlloc','VirtualFree','AcquireSRWLockExclusive','ReleaseSRWLockExclusive']
assert compiler.index('emitter.MachineThreadJoinAll(') < compiler.index('emitter.SharedCall(0,')
ops = compiler.split('string[] basic = {',1)[1].split('return map;',1)[0]
assert re.findall(r'"shared(\w+)"',ops) == 'Alloc Count Bytes Handles Valid Size Refs Release Retain Slice Clone Contains Fill Copy'.split()
assert re.findall(r'"([A-Za-z]+)"',ops.split('string[] words =',1)[1].split('};',1)[0]) == 'Load Store Exchange CompareExchange FetchAdd FetchSub FetchAnd FetchOr FetchXor'.split()
assert '0x2FFFFFFFFFFFFFFFUL' in (native/'X64Emitter.cs').read_text()
with tempfile.TemporaryDirectory() as temp:
    path=Path(temp)/'shared.bin'
    path.write_bytes(code)
    exe=Path(temp)/'check'
    subprocess.run(['gcc','-std=c11','-O2','-pthread','-maccumulate-outgoing-args','-Wall','-Wextra','-Werror',
                    str(root/'tests/NativeSharedMemoryFixture.c'),'-o',exe],check=True)
    subprocess.run([exe,path],check=True,timeout=25)

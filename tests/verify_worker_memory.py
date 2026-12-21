"""Run the exact worker memory x64 helper and check compiler dispatch wiring."""
import base64
import hashlib
from pathlib import Path
import re
import subprocess
import tempfile
from xml.etree import ElementTree

root = Path(__file__).resolve().parents[1]
native = root/'STL/Compiler/Native'
cs = (native/'WorkerMemoryBlob.cs').read_text()
code = base64.b64decode(''.join(re.findall(r'"([A-Za-z0-9+/=]+)"',cs)),validate=True)
for data in [code,(root/'native/runtime/worker_memory.c').read_bytes()]:
    assert hashlib.sha256(data).hexdigest() in cs
project = ElementTree.parse(root/'STL/STL.csproj')
assert sum(x.get('Include') == r'Compiler\Native\WorkerMemoryBlob.cs' for x in project.iter()) == 1
compiler = (native/'NativeCompiler.cs').read_text()
mapping = compiler.split('private static int WorkerMemoryOperation(',1)[1].split('bool store',1)[0]
names = 'memAlloc memFree memRealloc memLiveCount memLiveBytes memBase memSize memRemaining memContains memCheck memSlice ptrCheckedIndex memClone memReverse memCopy memCompare memEqual memFill memFind memFindLast memCount'.split()
assert re.findall(r'case "(\w+)": return (\d+);',mapping)==[(name,str(i)) for i,name in enumerate(names,1)]
imports = compiler.split('workerMemoryImports = new[]',1)[1].split('};',1)[0]
assert re.findall(r'"(Heap\w+)"',imports)==['HeapCreate','HeapAlloc','HeapReAlloc','HeapFree','HeapDestroy']
assert compiler.index('emitter.EndWorkerMemory()') < compiler.index('emitter.EndWorkerNetwork(')
with tempfile.TemporaryDirectory() as temp:
    path=Path(temp)/'worker.bin'
    path.write_bytes(code)
    exe=Path(temp)/'check'
    subprocess.run(['gcc','-std=c11','-O2','-pthread','-maccumulate-outgoing-args','-Wall','-Wextra','-Werror',
                    str(root/'tests/NativeWorkerMemoryFixture.c'),'-o',exe],check=True)
    subprocess.run([exe,path],check=True,timeout=25)

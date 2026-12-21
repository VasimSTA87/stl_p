"""Execute the two checked-in x64 helpers together under mock Win64 APIs."""
import base64
import re
import subprocess
import tempfile
from pathlib import Path

root=Path(__file__).resolve().parents[1]
src=root/'STL/Compiler/Native'
emitter=(src/'X64Emitter.cs').read_text()
assert 'BranchReference(tlsDispatch)' in emitter
assert 'DataReference(world + 1504)' in emitter and 'DataReference(world + 1512)' in emitter
with tempfile.TemporaryDirectory() as temp:
    tmp=Path(temp)
    for name,size in [('Async',12528),('Tls',336)]:
        text=(src/(name+'RuntimeBlob.cs')).read_text()
        assert f'WorldSize = {size}' in text
        (tmp/name).write_bytes(base64.b64decode(''.join(re.findall(r'"([A-Za-z0-9+/=]+)"',text))))
    exe=tmp/'fixture'
    subprocess.run(['gcc','-std=c11','-Wall','-Wextra','-Werror','-O2','-pthread','-maccumulate-outgoing-args',
                    'tests/NativeAsyncTlsBridge.c','tests/NativeAsyncTlsProvider.c','-o',exe],cwd=root,check=True)
    subprocess.run([exe,tmp/'Async',tmp/'Tls'],check=True,timeout=15)

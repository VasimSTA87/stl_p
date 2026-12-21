"""Run the exact checked-in generated x64 TLS runtime with Win64 mock APIs."""
import base64
import hashlib
from pathlib import Path
import re
import subprocess
import tempfile

root=Path(__file__).resolve().parents[1]
s=(root/"STL/Compiler/Native/TlsRuntimeBlob.cs").read_text()
source=(root/"native/runtime/tls_client.c").read_bytes()
assert hashlib.sha256(source).hexdigest() in s, "TLS source/blob mismatch"
blob=base64.b64decode("".join(re.findall(r'"([A-Za-z0-9+/=]+)"',s)))
assert hashlib.sha256(blob).hexdigest() in s
compiler=(root/"STL/Compiler/Native/NativeCompiler.cs").read_text()
assert compiler.index("AcquireCredentialsHandleW") < compiler.index("InitializeSecurityContextW")
with tempfile.TemporaryDirectory() as d:
    d=Path(d)
    path=d/"tls.bin"; path.write_bytes(blob)
    exe=d/"fixture"
    subprocess.run(["gcc","-std=c11","-O2","-maccumulate-outgoing-args","-Wall","-Wextra","-Werror",
                    str(root/"tests/NativeTlsBlobFixture.c"),"-o",str(exe)],check=True)
    subprocess.run([str(exe),str(path)],check=True,timeout=15)

imports=compiler.split('private void PrepareTlsImports()',1)[1].split('tlsImports = imports.ToArray()',1)[0]
assert re.findall(r'"([A-Za-z][A-Za-z0-9]+)"',imports)==[
    'AcquireCredentialsHandleW','InitializeSecurityContextW','FreeContextBuffer',
    'DeleteSecurityContext','FreeCredentialsHandle','QueryContextAttributesW',
    'EncryptMessage','DecryptMessage','ApplyControlToken','send','recv','closesocket',
    'WSAGetLastError','ioctlsocket','setsockopt','VirtualAlloc','VirtualFree','GetLastError',
    'AcceptSecurityContext','CertOpenSystemStoreW','CertFindCertificateInStore',
    'CertFreeCertificateContext','CertCloseStore','CertVerifyTimeValidity']
assert 'imports.Length != 24' in (root/'STL/Compiler/Native/X64Emitter.cs').read_text()
editor=(root/'STL/Editor/Editor.cs').read_text()
for op,name in [(12,'tlsAccept'),(13,'tlsAccept13'),(14,'tlsServerReady'),(15,'tlsServerReady13'),
                (16,'tlsIsServer'),(48,'netAsyncTlsAccept'),(49,'netAsyncTlsAccept13')]:
    assert f'case "{name}": return {op};' in compiler and re.search(r'\b'+name+r'\b',editor)

# Legacy STL_Graphics compatibility (Windows x64)

The native compiler recognizes `import dll STL_Graphics` (also `import STL_Graphics dll`)
and resolves the existing 18 graphics methods to the native `stlgraphicsbridge.dll`.
The companion managed assembly calls the original OpenTK-backed `STL_Graphics.dll`.
Graphics calls must run on the original thread, and the original API semantics apply.
The interpreter is unchanged and continues to use its existing ExternalLibrary loader.

Build the original Game2D / STL Graphics project first. From an x64 Native Tools
Command Prompt for Visual Studio at repository root, run:

```
tools\graphics\build.cmd "STL\bin\Debug\ExternalLibrary" "examples\graphics-compat"
```

The first argument must point to the actual directory containing the original
`STL_Graphics.dll` and `OpenTK.dll`. The second is the desired EXE output directory.
MSVC, Windows SDK and .NET Framework 4.x are required. Put the compiled STL EXE
next to `stlgraphicsbridge.dll`, `STLGraphicsManaged.dll`, `STL_Graphics.dll` and
`OpenTK.dll` (and OpenTK.dll.config if present). Do not rename these DLLs.
Compile and run `smoke.stl` first: expected output is two lines containing `1`.
Then run `main.stl` to test a window and rendering. The legacy maze can then be
compiled without changing graphics calls. Remove an unused `import dll STD`;
this bridge does not provide general-purpose managed DLL importing.

The native EXE remains native machine code, but programs using this import depend
on the .NET Framework and OpenTK at runtime. Programs without this import do not
acquire these dependencies. Windows build and runtime verification is required.

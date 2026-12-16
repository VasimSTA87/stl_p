# STL Editor modernization

Target: native-compiler-mvp, .NET Framework 4.7.2, C# 7.3, ScintillaNET 4.2.
No new NuGet packages. STL Native x64 is the sole compiler backend;
LLVM/Clang and their alternate compiler AST have been removed. The executable also supports an internal worker
mode, invoked by the editor with redirected standard streams.

## Workspace

- Seven menus, command toolbar, collapsible project tree and results panes.
- Independent source tabs, dirty markers, save all, close confirmation.
- Project and current-file entry points; existing project manifest format.
- Native x64 EXE output; fixed compiler target. Existing .ll files can still be opened as text.
- F5 interprets the project entry (or current file without a project); Ctrl+F5
  interprets the active tab. F6 builds the project; F7 parses the current tab.
  Shift+F5 builds and runs an EXE. Ctrl+Shift+F5 stops the running process.
- Output/input is a redirected program console, not a shell.
- Double-click diagnostics with a known location to navigate.
- Dark/light appearance, menu translations, syntax styling, keyword completion.
  Technical dialogs may fall back to English. Completion is lexical, not semantic.

The active document runs from an in-memory snapshot; other changed documents in
its source directory/project must be saved before build/run. Stop terminates
the direct worker or launched EXE, not its descendants. Compilation itself is
not cancellable. External graphics, imports, FFI and generated executables
retain the existing runtime/compiler limitations.

## Windows verification

Build STL in Visual Studio with the existing project configuration. From the
repository root, run (adjust the EXE path to your configuration):

    powershell -ExecutionPolicy Bypass -File tests/EditorWorkerSmoke.ps1 -Exe STL/bin/Debug/STL.exe

Manual checks:

1. Open two STL files; edit both, switch tabs, then close a dirty tab. Verify
   Save, Discard and Cancel, plus Ctrl+S and Save All.
2. Create/open a project, add a folder and source file, rename the source, set
   the entry point, refresh, and reopen the project.
3. Run a program printing a line then calling input(); verify output appears
   before entry, enter text, and check the result. Run an infinite loop and
   stop it; confirm the editor remains responsive.
4. Build a known native test and execute its EXE without LLVM/Clang on PATH.
   Verify only the Native x64 target is available, and no .ll is generated.
5. Check invalid syntax and native diagnostic handling; double-click a
   diagnostic that contains a source location.
6. Toggle both themes, hide/reopen both panes, resize the window, change
   language, close and relaunch to check persisted settings.
7. Check imports from a nested project source and the existing graphics
   examples on Windows.

The patch was checked against the GitHub source blobs; a Windows build and
runtime/visual validation still need to be performed.

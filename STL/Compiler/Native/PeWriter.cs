using System;
using System.IO;
using System.Collections.Generic;
using System.Text;

namespace STL.Compiler.Native
{
    // Minimal PE32+ console executable. No assembler or linker is invoked.
    // Imports the Windows system CRT for output, zero-initialized heap allocation and process exit.
    internal static class PeWriter
    {
        internal const int TextRva = 0x1000;
        // Logical keys used while emitting code. Physical offsets are assigned at link time.
        internal const int PrintfIat = 368;
        internal const int ExitIat = 376;
        internal const int CallocIat = 384;
        internal const int StrlenIat = 392;
        internal const int MemcpyIat = 400;
        internal const int StrcmpIat = 408;
        internal const int SprintfIat = 416;
        internal const int FreeIat = 424;
        internal const int SinIat = 432;
        internal const int CosIat = 440;
        internal const int TanIat = 448;
        internal const int StrtodIat = 456;
        internal const int GetcharIat = 464;
        internal const int FflushIat = 472;
        internal const int MemmoveIat = 480;
        internal const int ReallocIat = 488;
        internal const int MultiByteToWideCharIat = 504;
        internal const int GetFileAttributesWIat = 512;
        internal const int CopyFileWIat = 520;
        internal const int MoveFileWIat = 528;
        internal const int DeleteFileWIat = 536;
        internal const int GetLastErrorIat = 544;
        internal const int GetTickCount64Iat = 552;
        internal const int GetCurrentProcessIdIat = 560;
        internal const int GetCurrentThreadIdIat = 568;
        internal const int SleepIat = 576;
        internal const int WideCharToMultiByteIat = 584;
        internal const int CreateFileWIat = 592;
        internal const int CloseHandleIat = 600;
        internal const int SetFilePointerExIat = 608;
        internal const int GetFileSizeExIat = 616;
        internal const int ReadFileIat = 624;
        internal const int WriteFileIat = 632;
        internal const int FlushFileBuffersIat = 640;
        internal const int Format = 1856;
        internal const int NewLineFormat = 1864;
        internal const int StringFormat = 1872;
        internal const int StringNewLineFormat = 1876;
        internal const int GcFrames = 1888;
        internal const int GcObjects = 1896;
        internal const int GcLive = 1904;
        internal const int GcBudget = 1912;
        internal const int DataSize = 2144;
        private const int FileAlignment = 0x200;
        private const int SectionAlignment = 0x1000;
        private const int HeadersSize = 0x200;

        private static int Align(int value, int alignment)
        {
            return checked((value + alignment - 1) & ~(alignment - 1));
        }
        internal static int DataRva(int codeSize)
        {
            return checked(TextRva + Align(codeSize, SectionAlignment));
        }

        internal sealed class ForeignLibrary
        {
            internal readonly List<ForeignSignature> Signatures = new List<ForeignSignature>();
        }

        internal static byte[] Build(byte[] code, IList<X64Emitter.Frame> frames, byte[] strings,
            IList<ForeignLibrary> foreign, IList<X64Emitter.Fixup> fixups, bool windowsSubsystem)
        {
            if (code == null || code.Length == 0 || frames == null || frames.Count == 0)
                throw new ArgumentException("Invalid native code or stack frames.");
            int previousEnd = 0;
            foreach (var frame in frames)
            {
                if (frame.Start != previousEnd || frame.End <= frame.Start || frame.End > code.Length ||
                    frame.Size < 40 || frame.Size > 4088 || frame.Size % 16 != 8)
                    throw new ArgumentException("Invalid native frame metadata.");
                previousEnd = checked(frame.End + frame.BlobBytes);
            }
            if (previousEnd != code.Length) throw new ArgumentException("Incomplete frame metadata.");
            int textRawSize = Align(code.Length, FileAlignment);
            int dataRva = DataRva(code.Length);
            int pdata, descriptorSize, iat, iatSize;
            byte[] data = LinkData(code, dataRva, frames, strings, foreign, fixups,
                out pdata, out descriptorSize, out iat, out iatSize);
            int dataRawSize = Align(data.Length, FileAlignment);
            byte[] file = new byte[checked(HeadersSize + textRawSize + dataRawSize)];
            using (var stream = new MemoryStream(file))
            using (var w = new BinaryWriter(stream))
            {
                w.Write((ushort)0x5A4D); // MZ
                stream.Position = 0x3C;
                w.Write(0x80); // e_lfanew
                stream.Position = 0x80;
                w.Write(0x00004550); // PE signature
                w.Write((ushort)0x8664); // AMD64
                w.Write((ushort)2); // section count
                w.Write(0u); w.Write(0u); w.Write(0u);
                w.Write((ushort)0xF0); // optional header size
                w.Write((ushort)0x0023); // executable, large-address aware, relocs stripped
                long opt = stream.Position;
                w.Write((ushort)0x20B); // PE32+
                w.Write((byte)1); w.Write((byte)0);
                w.Write(textRawSize); w.Write(dataRawSize); w.Write(0);
                w.Write(TextRva); w.Write(TextRva);
                w.Write(0x0000000140000000UL); // preferred image base
                w.Write(SectionAlignment); w.Write(FileAlignment);
                w.Write((ushort)6); w.Write((ushort)0); // OS version
                w.Write((ushort)0); w.Write((ushort)0); // image version
                w.Write((ushort)6); w.Write((ushort)0); // subsystem version
                w.Write(0u);
                w.Write(Align(checked(dataRva + data.Length), SectionAlignment));
                w.Write(HeadersSize); w.Write(0u); // checksum not required for console EXE
                w.Write((ushort)(windowsSubsystem ? 2 : 3)); // Windows GUI or console subsystem
                w.Write((ushort)0x0100); // NX compatible, fixed image base (no ASLR yet)
                w.Write(0x100000UL); w.Write(0x1000UL); // stack reserve/commit
                w.Write(0x100000UL); w.Write(0x1000UL); // heap reserve/commit
                w.Write(0u); w.Write(16u);
                for (int i = 0; i < 16; i++)
                {
                    if (i == 1) { w.Write(dataRva); w.Write(descriptorSize); } // import directory
                    else if (i == 3) { w.Write(dataRva + pdata); w.Write(checked(frames.Count * 12)); } // exception table
                    else if (i == 12)
                    {
                        w.Write(dataRva + iat);
                        w.Write(iatSize);
                    } // IAT
                    else { w.Write(0u); w.Write(0u); }
                }
                if (stream.Position != opt + 0xF0) throw new InvalidOperationException("Invalid PE header size.");
                Section(w, ".text", code.Length, TextRva, textRawSize, HeadersSize, 0x60000020u);
                Section(w, ".data", data.Length, dataRva, dataRawSize, HeadersSize + textRawSize, 0xC0000040u);
                if (stream.Position > HeadersSize) throw new InvalidOperationException("PE headers overflow.");
                stream.Position = HeadersSize; w.Write(code);
                stream.Position = HeadersSize + textRawSize; w.Write(data);
            }
            return file;
        }

        private sealed class ImportGroup
        {
            internal string Library;
            internal readonly List<string> Names = new List<string>();
            internal int First;
        }

        private static byte[] LinkData(byte[] code, int rva, IList<X64Emitter.Frame> frames,
            byte[] strings, IList<ForeignLibrary> foreign, IList<X64Emitter.Fixup> fixups,
            out int pdata, out int descriptorSize, out int iat, out int iatSize)
        {
            var used = new HashSet<int>();
            foreach (var f in fixups) used.Add(f.DataOffset);
            var offsets = new Dictionary<int, int>();
            var groups = new List<ImportGroup>();
            var libraries = new Dictionary<string, ImportGroup>(StringComparer.OrdinalIgnoreCase);
            // A slot is identified by DLL and case-sensitive export, even if several
            // STL aliases or a runtime helper and an extern share it.
            var slots = new Dictionary<int, KeyValuePair<ImportGroup, int>>();
            Action<int, string, string> import = (key, library, name) =>
            {
                if (!used.Contains(key)) return;
                ImportGroup group;
                if (!libraries.TryGetValue(library, out group))
                {
                    group = new ImportGroup { Library = library };
                    groups.Add(group); libraries.Add(library, group);
                }
                int index = group.Names.IndexOf(name);
                if (index < 0) { index = group.Names.Count; group.Names.Add(name); }
                slots.Add(key, new KeyValuePair<ImportGroup, int>(group, index));
            };
            import(PrintfIat, "msvcrt.dll", "printf");
            import(ExitIat, "msvcrt.dll", "exit");
            import(CallocIat, "msvcrt.dll", "calloc");
            import(StrlenIat, "msvcrt.dll", "strlen");
            import(MemcpyIat, "msvcrt.dll", "memcpy");
            import(StrcmpIat, "msvcrt.dll", "strcmp");
            import(SprintfIat, "msvcrt.dll", "sprintf");
            import(FreeIat, "msvcrt.dll", "free");
            import(SinIat, "msvcrt.dll", "sin");
            import(CosIat, "msvcrt.dll", "cos");
            import(TanIat, "msvcrt.dll", "tan");
            import(StrtodIat, "msvcrt.dll", "strtod");
            import(GetcharIat, "msvcrt.dll", "getchar");
            import(FflushIat, "msvcrt.dll", "fflush");
            import(MemmoveIat, "msvcrt.dll", "memmove");
            import(ReallocIat, "msvcrt.dll", "realloc");
            import(MultiByteToWideCharIat, "kernel32.dll", "MultiByteToWideChar");
            import(GetFileAttributesWIat, "kernel32.dll", "GetFileAttributesW");
            import(CopyFileWIat, "kernel32.dll", "CopyFileW");
            import(MoveFileWIat, "kernel32.dll", "MoveFileW");
            import(DeleteFileWIat, "kernel32.dll", "DeleteFileW");
            import(GetLastErrorIat, "kernel32.dll", "GetLastError");
            import(GetTickCount64Iat, "kernel32.dll", "GetTickCount64");
            import(GetCurrentProcessIdIat, "kernel32.dll", "GetCurrentProcessId");
            import(GetCurrentThreadIdIat, "kernel32.dll", "GetCurrentThreadId");
            import(SleepIat, "kernel32.dll", "Sleep");
            import(WideCharToMultiByteIat, "kernel32.dll", "WideCharToMultiByte");
            import(CreateFileWIat, "kernel32.dll", "CreateFileW");
            import(CloseHandleIat, "kernel32.dll", "CloseHandle");
            import(SetFilePointerExIat, "kernel32.dll", "SetFilePointerEx");
            import(GetFileSizeExIat, "kernel32.dll", "GetFileSizeEx");
            import(ReadFileIat, "kernel32.dll", "ReadFile");
            import(WriteFileIat, "kernel32.dll", "WriteFile");
            import(FlushFileBuffersIat, "kernel32.dll", "FlushFileBuffers");
            foreach (var group in foreign)
                foreach (var signature in group.Signatures)
                    import(signature.IatOffset, signature.Library, signature.Export);
            if (groups.Count == 0) throw new InvalidOperationException("Missing process exit import.");

            descriptorSize = checked((groups.Count + 1) * 20);
            iat = Align(descriptorSize, 8);
            int next = iat;
            foreach (var group in groups)
            {
                group.First = next;
                next = checked(next + (group.Names.Count + 1) * 8);
            }
            iatSize = next - iat;
            foreach (var item in slots)
                offsets.Add(item.Key, item.Value.Key.First + item.Value.Value * 8);

            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream))
            {
                // Contiguous, terminated IAT and matching import lookup arrays.
                stream.SetLength(checked(next + iatSize));
                for (int i = 0; i < groups.Count; i++)
                {
                    var group = groups[i];
                    int dll = checked((int)stream.Length);
                    stream.Position = dll; AsciiZ(w, group.Library);
                    stream.Position = i * 20;
                    w.Write(rva + group.First + iatSize); w.Write(0); w.Write(0);
                    w.Write(rva + dll); w.Write(rva + group.First);
                    for (int j = 0; j < group.Names.Count; j++)
                    {
                        int hint = Align(checked((int)stream.Length), 2);
                        stream.Position = hint; w.Write((ushort)0); AsciiZ(w, group.Names[j]);
                        stream.Position = group.First + j * 8; w.Write((ulong)(rva + hint));
                        stream.Position = group.First + j * 8 + iatSize; w.Write((ulong)(rva + hint));
                    }
                }
                stream.Position = stream.Length;
                Action<int, string> format = (key, value) =>
                {
                    if (!used.Contains(key)) return;
                    offsets.Add(key, checked((int)stream.Position)); AsciiZ(w, value);
                };
                format(Format, "%.15g"); format(NewLineFormat, "%.15g\n");
                format(StringFormat, "%s"); format(StringNewLineFormat, "%s\n");
                foreach (int key in new[] { GcFrames, GcObjects, GcLive, GcBudget })
                {
                    if (!used.Contains(key)) continue;
                    int word = Align(checked((int)stream.Position), 8);
                    offsets.Add(key, word); stream.Position = word; w.Write(0UL);
                }
                // Keep all interior pointers and the alignment of data reservations.
                int payload = Align(checked((int)stream.Position), 16);
                stream.Position = payload; w.Write(strings);
                pdata = Align(checked((int)stream.Position), 4);
                int unwind = checked(pdata + frames.Count * 12);
                for (int i = 0; i < frames.Count; i++)
                {
                    var frame = frames[i];
                    stream.Position = pdata + i * 12;
                    w.Write(TextRva + frame.Start); w.Write(TextRva + frame.End);
                    w.Write(rva + unwind + i * 8);
                    stream.Position = unwind + i * 8;
                    w.Write((byte)1); w.Write((byte)7); w.Write((byte)2); w.Write((byte)0);
                    w.Write((byte)7); w.Write((byte)1); w.Write((ushort)(frame.Size / 8));
                }
                foreach (var f in fixups)
                {
                    int offset;
                    if (f.DataOffset >= DataSize)
                    {
                        int relative = f.DataOffset - DataSize;
                        if (relative >= strings.Length) throw new InvalidOperationException("Invalid payload reference.");
                        offset = checked(payload + relative);
                    }
                    else if (!offsets.TryGetValue(f.DataOffset, out offset))
                        throw new InvalidOperationException("Unresolved data key " + f.DataOffset);
                    int disp = checked(rva + offset - (TextRva + f.Position + 4));
                    for (int j = 0; j < 4; j++) code[f.Position + j] = (byte)(disp >> (j * 8));
                }
                return stream.ToArray();
            }
        }

        private static void AsciiZ(BinaryWriter w, string value)
        {
            w.Write(Encoding.ASCII.GetBytes(value)); w.Write((byte)0);
        }

        private static void Section(BinaryWriter w, string name, int size, int rva, int rawSize, int rawOffset, uint flags)
        {
            byte[] field = new byte[8];
            Encoding.ASCII.GetBytes(name).CopyTo(field, 0);
            w.Write(field); w.Write(size); w.Write(rva); w.Write(rawSize); w.Write(rawOffset);
            w.Write(0u); w.Write(0u); w.Write((ushort)0); w.Write((ushort)0); w.Write(flags);
        }
    }
}

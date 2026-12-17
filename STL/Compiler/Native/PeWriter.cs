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
        private const int ImportLookup = 64;
        private const int KernelLookup = 240;
        internal const int PrintfIat = 336;
        internal const int ExitIat = 344;
        internal const int CallocIat = 352;
        internal const int StrlenIat = 360;
        internal const int MemcpyIat = 368;
        internal const int StrcmpIat = 376;
        internal const int SprintfIat = 384;
        internal const int FreeIat = 392;
        internal const int SinIat = 400;
        internal const int CosIat = 408;
        internal const int TanIat = 416;
        internal const int StrtodIat = 424;
        internal const int GetcharIat = 432;
        internal const int FflushIat = 440;
        internal const int WfopenIat = 448;
        internal const int FcloseIat = 456;
        internal const int FseekIat = 464;
        internal const int FtellIat = 472;
        internal const int FreadIat = 480;
        internal const int FwriteIat = 488;
        internal const int MemmoveIat = 496;
        internal const int MultiByteToWideCharIat = 512;
        internal const int GetFileAttributesWIat = 520;
        internal const int CopyFileWIat = 528;
        internal const int MoveFileWIat = 536;
        internal const int DeleteFileWIat = 544;
        internal const int GetLastErrorIat = 552;
        internal const int GetTickCount64Iat = 560;
        internal const int GetCurrentProcessIdIat = 568;
        internal const int GetCurrentThreadIdIat = 576;
        internal const int SleepIat = 584;
        internal const int WideCharToMultiByteIat = 592;
        internal const int IatSize = 272;
        private const int PrintfName = 608;
        private const int ExitName = 640;
        private const int CallocName = 672;
        private const int StrlenName = 704;
        private const int MemcpyName = 736;
        private const int StrcmpName = 768;
        private const int SprintfName = 800;
        private const int FreeName = 832;
        private const int SinName = 864;
        private const int CosName = 896;
        private const int TanName = 928;
        private const int StrtodName = 960;
        private const int GetcharName = 992;
        private const int FflushName = 1024;
        private const int WfopenName = 1056;
        private const int FcloseName = 1088;
        private const int FseekName = 1120;
        private const int FtellName = 1152;
        private const int FreadName = 1184;
        private const int FwriteName = 1216;
        private const int MemmoveName = 1248;
        private const int MultiByteToWideCharName = 1280;
        private const int GetFileAttributesWName = 1312;
        private const int CopyFileWName = 1344;
        private const int MoveFileWName = 1376;
        private const int DeleteFileWName = 1408;
        private const int GetLastErrorName = 1440;
        private const int GetTickCount64Name = 1472;
        private const int GetCurrentProcessIdName = 1504;
        private const int GetCurrentThreadIdName = 1536;
        private const int SleepName = 1568;
        private const int WideCharToMultiByteName = 1600;
        private const int DllName = 1632;
        private const int KernelName = 1648;
        internal const int Format = 1664;
        internal const int NewLineFormat = 1672;
        internal const int StringFormat = 1680;
        internal const int StringNewLineFormat = 1684;
        internal const int GcFrames = 1696;
        internal const int GcObjects = 1704;
        internal const int GcLive = 1712;
        internal const int GcBudget = 1720;
        internal const int DataSize = 1728;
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
            internal int Name, Lookup, Iat;
            internal readonly List<int> Names = new List<int>();
            internal readonly List<ForeignSignature> Signatures = new List<ForeignSignature>();
        }

        internal static byte[] Build(byte[] code, IList<X64Emitter.Frame> frames, byte[] strings,
            IList<ForeignLibrary> foreign = null, int foreignIatStart = 0, int foreignIatSize = 0,
            bool windowsSubsystem = false)
        {
            if (code == null || code.Length == 0 || frames == null || frames.Count == 0)
                throw new ArgumentException("Invalid native code or stack frames.");
            int previousEnd = 0;
            foreach (var frame in frames)
            {
                if (frame.Start != previousEnd || frame.End <= frame.Start || frame.End > code.Length ||
                    frame.Size < 40 || frame.Size > 4088 || frame.Size % 16 != 8)
                    throw new ArgumentException("Invalid native frame metadata.");
                previousEnd = frame.End;
            }
            if (previousEnd != code.Length) throw new ArgumentException("Incomplete frame metadata.");
            int pdata = Align(checked(DataSize + strings.Length), 4);
            int textRawSize = Align(code.Length, FileAlignment);
            int dataRva = DataRva(code.Length);
            int foreignCount = foreign == null ? 0 : foreign.Count;
            int descriptorOffset = foreignCount == 0 ? 0 : Align(checked(pdata + frames.Count * 20), 4);
            int descriptorSize = checked((3 + foreignCount) * 20);
            byte[] data = BuildData(dataRva, frames, strings, pdata, foreign, descriptorOffset, descriptorSize, foreignIatStart);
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
                    if (i == 1) { w.Write(dataRva + descriptorOffset); w.Write(descriptorSize); } // import directory
                    else if (i == 3) { w.Write(dataRva + pdata); w.Write(checked(frames.Count * 12)); } // exception table
                    else if (i == 12)
                    {
                        w.Write(dataRva + (foreignCount == 0 ? PrintfIat : foreignIatStart));
                        w.Write(foreignCount == 0 ? IatSize : foreignIatSize);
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

        private static byte[] BuildData(int rva, IList<X64Emitter.Frame> frames, byte[] strings, int pdata,
            IList<ForeignLibrary> foreign, int descriptorOffset, int descriptorSize, int foreignIatStart)
        {
            int unwind = checked(pdata + frames.Count * 12);
            int dataLength = descriptorOffset == 0 ? checked(unwind + frames.Count * 8) : checked(descriptorOffset + descriptorSize);
            byte[] data = new byte[dataLength];
            using (var stream = new MemoryStream(data))
            using (var w = new BinaryWriter(stream))
            {
                w.Write(rva + ImportLookup); // OriginalFirstThunk
                w.Write(0u); w.Write(0u);
                w.Write(rva + DllName); w.Write(rva + PrintfIat);
                w.Write(rva + KernelLookup);
                w.Write(0u); w.Write(0u);
                w.Write(rva + KernelName); w.Write(rva + MultiByteToWideCharIat);
                // Third descriptor is zero; lookup and IAT arrays have zero terminators.
                stream.Position = ImportLookup;
                foreach (int name in new[] { PrintfName, ExitName, CallocName, StrlenName, MemcpyName, StrcmpName, SprintfName, FreeName, SinName, CosName, TanName, StrtodName, GetcharName, FflushName, WfopenName, FcloseName, FseekName, FtellName, FreadName, FwriteName, MemmoveName })
                    w.Write((ulong)(rva + name));
                w.Write(0UL);
                stream.Position = KernelLookup;
                foreach (int name in new[] { MultiByteToWideCharName, GetFileAttributesWName, CopyFileWName, MoveFileWName, DeleteFileWName, GetLastErrorName, GetTickCount64Name, GetCurrentProcessIdName, GetCurrentThreadIdName, SleepName, WideCharToMultiByteName })
                    w.Write((ulong)(rva + name));
                w.Write(0UL);
                stream.Position = PrintfIat;
                foreach (int name in new[] { PrintfName, ExitName, CallocName, StrlenName, MemcpyName, StrcmpName, SprintfName, FreeName, SinName, CosName, TanName, StrtodName, GetcharName, FflushName, WfopenName, FcloseName, FseekName, FtellName, FreadName, FwriteName, MemmoveName })
                    w.Write((ulong)(rva + name));
                w.Write(0UL);
                stream.Position = MultiByteToWideCharIat;
                foreach (int name in new[] { MultiByteToWideCharName, GetFileAttributesWName, CopyFileWName, MoveFileWName, DeleteFileWName, GetLastErrorName, GetTickCount64Name, GetCurrentProcessIdName, GetCurrentThreadIdName, SleepName, WideCharToMultiByteName })
                    w.Write((ulong)(rva + name));
                w.Write(0UL);
                stream.Position = PrintfName; w.Write((ushort)0); AsciiZ(w, "printf");
                stream.Position = ExitName; w.Write((ushort)0); AsciiZ(w, "exit");
                stream.Position = CallocName; w.Write((ushort)0); AsciiZ(w, "calloc");
                stream.Position = StrlenName; w.Write((ushort)0); AsciiZ(w, "strlen");
                stream.Position = MemcpyName; w.Write((ushort)0); AsciiZ(w, "memcpy");
                stream.Position = StrcmpName; w.Write((ushort)0); AsciiZ(w, "strcmp");
                stream.Position = SprintfName; w.Write((ushort)0); AsciiZ(w, "sprintf");
                stream.Position = FreeName; w.Write((ushort)0); AsciiZ(w, "free");
                stream.Position = SinName; w.Write((ushort)0); AsciiZ(w, "sin");
                stream.Position = CosName; w.Write((ushort)0); AsciiZ(w, "cos");
                stream.Position = TanName; w.Write((ushort)0); AsciiZ(w, "tan");
                stream.Position = StrtodName; w.Write((ushort)0); AsciiZ(w, "strtod");
                stream.Position = GetcharName; w.Write((ushort)0); AsciiZ(w, "getchar");
                stream.Position = FflushName; w.Write((ushort)0); AsciiZ(w, "fflush");
                stream.Position = WfopenName; w.Write((ushort)0); AsciiZ(w, "_wfopen");
                stream.Position = FcloseName; w.Write((ushort)0); AsciiZ(w, "fclose");
                stream.Position = FseekName; w.Write((ushort)0); AsciiZ(w, "fseek");
                stream.Position = FtellName; w.Write((ushort)0); AsciiZ(w, "ftell");
                stream.Position = FreadName; w.Write((ushort)0); AsciiZ(w, "fread");
                stream.Position = FwriteName; w.Write((ushort)0); AsciiZ(w, "fwrite");
                stream.Position = MemmoveName; w.Write((ushort)0); AsciiZ(w, "memmove");
                stream.Position = MultiByteToWideCharName; w.Write((ushort)0); AsciiZ(w, "MultiByteToWideChar");
                stream.Position = GetFileAttributesWName; w.Write((ushort)0); AsciiZ(w, "GetFileAttributesW");
                stream.Position = CopyFileWName; w.Write((ushort)0); AsciiZ(w, "CopyFileW");
                stream.Position = MoveFileWName; w.Write((ushort)0); AsciiZ(w, "MoveFileW");
                stream.Position = DeleteFileWName; w.Write((ushort)0); AsciiZ(w, "DeleteFileW");
                stream.Position = GetLastErrorName; w.Write((ushort)0); AsciiZ(w, "GetLastError");
                stream.Position = GetTickCount64Name; w.Write((ushort)0); AsciiZ(w, "GetTickCount64");
                stream.Position = GetCurrentProcessIdName; w.Write((ushort)0); AsciiZ(w, "GetCurrentProcessId");
                stream.Position = GetCurrentThreadIdName; w.Write((ushort)0); AsciiZ(w, "GetCurrentThreadId");
                stream.Position = SleepName; w.Write((ushort)0); AsciiZ(w, "Sleep");
                stream.Position = WideCharToMultiByteName; w.Write((ushort)0); AsciiZ(w, "WideCharToMultiByte");
                stream.Position = DllName; AsciiZ(w, "msvcrt.dll");
                stream.Position = KernelName; AsciiZ(w, "kernel32.dll");
                stream.Position = Format; AsciiZ(w, "%.15g");
                stream.Position = NewLineFormat; AsciiZ(w, "%.15g\n");
                stream.Position = StringFormat; AsciiZ(w, "%s");
                stream.Position = StringNewLineFormat; AsciiZ(w, "%s\n");
                // Sorted RUNTIME_FUNCTION table, with one UNWIND_INFO per frame.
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
                stream.Position = DataSize; w.Write(strings);
                if (descriptorOffset != 0)
                {
                    // Copy the two original descriptors to the new contiguous table.
                    // The extra zero descriptor is provided by the zeroed buffer.
                    Buffer.BlockCopy(data, 0, data, descriptorOffset, 40);
                    Buffer.BlockCopy(data, PrintfIat, data, foreignIatStart, IatSize);
                    stream.Position = descriptorOffset + 16;
                    w.Write(rva + foreignIatStart);
                    stream.Position = descriptorOffset + 36;
                    w.Write(rva + foreignIatStart + MultiByteToWideCharIat - PrintfIat);
                    for (int i = 0; i < foreign.Count; i++)
                    {
                        ForeignLibrary group = foreign[i];
                        stream.Position = descriptorOffset + 40 + i * 20;
                        w.Write(rva + group.Lookup); w.Write(0u); w.Write(0u);
                        w.Write(rva + group.Name); w.Write(rva + group.Iat);
                        for (int j = 0; j < group.Names.Count; j++)
                        {
                            ulong hintName = (ulong)(rva + group.Names[j]);
                            stream.Position = group.Lookup + j * 8; w.Write(hintName);
                            stream.Position = group.Iat + j * 8; w.Write(hintName);
                        }
                    }
                }
            }
            return data;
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

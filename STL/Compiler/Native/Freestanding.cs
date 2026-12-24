using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using STL.Expressions;
using STL.LIb;

namespace STL.Compiler.Native
{
    internal enum NativeTarget { Windows, Raw, Uefi }

    internal static class TargetBuild
    {
        internal static int Run(string[] args)
        {
            try
            {
                if (args.Length < 2) throw Usage();
                string source = Path.GetFullPath(args[1]);
                string targetName = "windows", output = null;
                for (int i = 2; i < args.Length; i += 2)
                {
                    if (i + 1 >= args.Length) throw Usage();
                    if (args[i] == "--target") targetName = args[i + 1].ToLowerInvariant();
                    else if (args[i] == "--out") output = args[i + 1];
                    else throw Usage();
                }
                NativeTarget target;
                string extension;
                switch (targetName)
                {
                    case "windows": target = NativeTarget.Windows; extension = ".exe"; break;
                    case "raw": target = NativeTarget.Raw; extension = ".bin"; break;
                    case "uefi": target = NativeTarget.Uefi; extension = ".efi"; break;
                    default: throw Usage();
                }
                output = Path.GetFullPath(output ?? Path.ChangeExtension(source, extension));
                if (string.Equals(output, source, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Path.GetExtension(output), extension, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose a separate " + extension + " output file.");
                byte[] image = NativeCompiler.CompileProject(File.ReadAllText(source, new UTF8Encoding(false, true)),
                    Path.GetDirectoryName(source), source, target);
                Directory.CreateDirectory(Path.GetDirectoryName(output));
                File.WriteAllBytes(output, image);
                Console.WriteLine(output + " (" + image.Length + " bytes)");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        }

        private static ArgumentException Usage()
        {
            return new ArgumentException("STL.exe build source.stl [--target windows|raw|uefi] [--out path]");
        }
    }

    internal sealed partial class NativeCompiler
    {
        private void EmitFirmwareWrite(Expression expression, bool newline)
        {
            if (emitter.Target != NativeTarget.Uefi)
                throw new CompilerException("Raw has no console. Leave the result in :rax or use --target uefi.", 0);
            var literal = expression as ValueExpression;
            var text = literal == null ? null : literal.NativeValue as StringValue;
            if (text != null)
            {
                emitter.FirmwareString(text.ToString(), newline);
                return;
            }
            ValueKind kind = EmitExpression(expression);
            if (kind != ValueKind.Number && !IsSizedInteger(kind))
                throw new CompilerException("UEFI output supports literal text and integer values.", 0);
            emitter.FirmwareNumber(kind == ValueKind.Number ? 2 : UnsignedInteger(kind) ? 0 : 1, newline);
        }
    }

    internal sealed partial class X64Emitter
    {
        internal NativeTarget Target;
        private readonly Label consoleNumber = new Label();
        private readonly Label consoleString = new Label();

        internal void FirmwareString(string text, bool newline)
        {
            if (text.IndexOf('\0') >= 0) throw new CompilerException("NUL inside UEFI string.", 0);
            foreach (char c in text)
                if (char.IsSurrogate(c)) throw new CompilerException("UEFI console requires UCS-2 text.", 0);
            text = text.Replace("\r\n", "\n").Replace("\n", "\r\n") + (newline ? "\r\n" : "");
            int offset = ReserveData(Encoding.Unicode.GetBytes(text + "\0"), 2);
            Emit(0x48, 0x8D, 0x15); DataReference(offset); // lea rdx, [rip+text]
            CallRaw(consoleString);
        }

        internal void FirmwareNumber(int mode, bool newline)
        {
            ValueToRax();
            Emit(0xB9); Int32(mode);
            Emit(0x41, 0xB8); Int32(newline ? 1 : 0);
            CallRaw(consoleNumber);
        }

        private void FinishFreestanding()
        {
            if (heapAllocate.Position >= 0 || heapCollect.Position >= 0 || rawTracker >= 0)
                throw new CompilerException("This target has no heap or GC. Use numeric locals and registers.", 0);
            if (frames.Exists(f => f.BlobBytes != 0))
                throw new CompilerException("Hosted runtime module unavailable on this target.", 0);
            if (Referenced(consoleNumber))
            {
                Mark(consoleNumber);
                Emit(Freestanding.Number);
            }
            if (Referenced(consoleString) || Referenced(consoleNumber))
            {
                Mark(consoleString);
                Emit(Freestanding.Output);
            }
        }
    }

    internal static class Freestanding
    {
        // Generated from native/firmware/start.S. No assembler is needed at compile time.
        internal static readonly byte[] RawEntry = Convert.FromBase64String("U1ZXQVRBVUFWQVdVSInlSIPsOOgAAAAAyUFfQV5BXUFcX15bww==");
        internal static readonly byte[] EfiEntry = Convert.FromBase64String("U1ZXQVRBVUFWQVdVSInlSIPsOEiF0nQbSItCQEiJRfj/FQAAAADJQV9BXkFdQVxfXlvDSLgVAAAAAAAAgMlBX0FeQV1BXF9eW8M=");
        internal static readonly byte[] Abort = Convert.FromBase64String("SLgVAAAAAAAAgMlBX0FeQV1BXF9eW8M=");
        internal static readonly byte[] Number = Convert.FromBase64String("SIPsWEGJyoP5AnUbZkgPbsDySA8swPJIDyrIZg8uwQ+KgAAAAHV+TI1MJFRmQccBAABFhcB0C0mD6QRBxwENAAoARYXSdA5FMdJIhcB5Bkj32EH/wrkKAAAAMdJI9/GAwjBJg+kCZkGJEUiFwHXrRYXSdApJg+kCZkHHAS0ATInK6wQ=");
        internal static readonly byte[] Output = Convert.FromBase64String("SIPsWEiLTfhIhcl0FUiLQQhIhcB0DP/QSIXAeBxIg8RYw0i4FQAAAAAAAIDJQV9BXkFdQVxfXlvDyUFfQV5BXUFcX15bww==");

        private const int Text = 0x1000;
        private const ulong ImageBase = 0x400000;
        private static int Align(int value, int unit)
        {
            return checked((value + unit - 1) & -unit);
        }

        private static void Patch(byte[] image, int pos, int value)
        {
            for (int i = 0; i < 4; i++) image[pos + i] = (byte)(value >> (8 * i));
        }

        internal static byte[] Link(NativeTarget target, byte[] code, byte[] data, IList<X64Emitter.Fixup> refs)
        {
            bool firmware = target == NativeTarget.Uefi;
            byte[] start = firmware ? EfiEntry : RawEntry;
            int length = checked(start.Length + code.Length);
            int dataStart = firmware ? Align(length, 4096) : Align(length, 16);
            int pool = checked(dataStart + (firmware ? 16 : 0));
            byte[] text = new byte[firmware || data.Length == 0 ? length : checked(pool + data.Length)];
            Buffer.BlockCopy(start, 0, text, 0, start.Length);
            Buffer.BlockCopy(code, 0, text, start.Length, code.Length);
            // In EFI the first data word is a relocated pointer to the STL entry.
            if (firmware) Patch(text, 34, dataStart - 38);
            else Patch(text, 20, start.Length - 24);
            foreach (var reference in refs)
            {
                if (reference.DataOffset < PeWriter.DataSize)
                    throw new CompilerException("Windows import or hosted data required. Use --target windows.", 0);
                int index = reference.DataOffset - PeWriter.DataSize;
                if (index >= data.Length) throw new InvalidOperationException("Invalid standalone data reference.");
                int pos = checked(start.Length + reference.Position);
                Patch(text, pos, checked(pool + index - (pos + 4)));
            }
            if (firmware) return BuildEfi(text, data, checked(Text + dataStart));
            if (data.Length != 0) Buffer.BlockCopy(data, 0, text, pool, data.Length);
            return text;
        }

        private static byte[] BuildEfi(byte[] text, byte[] data, int dataRva)
        {
            const int fileAlign = 512, page = 4096, relocSize = 12;
            int textRaw = Align(text.Length, fileAlign);
            int dataSize = checked(16 + data.Length);
            int dataRaw = Align(dataSize, fileAlign);
            int relocRva = checked(dataRva + Align(dataSize, page));
            int dataFile = checked(fileAlign + textRaw);
            int relocFile = checked(dataFile + dataRaw);
            byte[] file = new byte[checked(relocFile + fileAlign)];
            using (var w = new BinaryWriter(new MemoryStream(file)))
            {
                w.Write((ushort)0x5A4D);
                w.BaseStream.Position = 0x3C; w.Write(0x80);
                w.BaseStream.Position = 0x80;
                w.Write(0x4550); w.Write((ushort)0x8664); w.Write((ushort)3);
                w.Write(0); w.Write(0); w.Write(0);
                w.Write((ushort)240); w.Write((ushort)0x22);
                w.Write((ushort)0x20B); w.Write((ushort)1);
                w.Write(textRaw); w.Write(dataRaw + fileAlign); w.Write(0);
                w.Write(Text); w.Write(Text); w.Write(ImageBase);
                w.Write(page); w.Write(fileAlign);
                w.Write(0); w.Write(0); w.Write(0); w.Write(0);
                w.Write(checked(relocRva + page)); w.Write(fileAlign); w.Write(0);
                w.Write((ushort)10); w.Write((ushort)0x100); // EFI application, NX compatible
                w.Write(0x100000UL); w.Write(0x1000UL); w.Write(0x100000UL); w.Write(0x1000UL);
                w.Write(0); w.Write(16);
                for (int i = 0; i < 16; i++)
                {
                    w.Write(i == 5 ? relocRva : 0);
                    w.Write(i == 5 ? relocSize : 0);
                }
                Section(w, ".text", text.Length, Text, textRaw, fileAlign, 0x60000020u);
                Section(w, ".data", dataSize, dataRva, dataRaw, dataFile, 0xC0000040u);
                Section(w, ".reloc", relocSize, relocRva, fileAlign, relocFile, 0x42000040u);
                if (w.BaseStream.Position != fileAlign) throw new InvalidOperationException("EFI header size mismatch.");
                w.Write(text);
                w.BaseStream.Position = dataFile;
                w.Write(ImageBase + (ulong)(Text + EfiEntry.Length)); w.Write(0UL); w.Write(data);
                w.BaseStream.Position = relocFile;
                w.Write(dataRva); w.Write(relocSize);
                w.Write((ushort)0xA000); w.Write((ushort)0); // DIR64 at offset zero and ABSOLUTE padding
            }
            return file;
        }

        private static void Section(BinaryWriter w, string name, int length, int address, int size, int pos, uint flags)
        {
            w.Write(Encoding.ASCII.GetBytes(name.PadRight(8, '\0')));
            w.Write(length); w.Write(address); w.Write(size); w.Write(pos);
            w.Write(0); w.Write(0); w.Write(0); w.Write(flags);
        }
    }
}

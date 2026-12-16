using System;
using System.Collections.Generic;
using System.Text;
using STL.Expressions;

namespace STL.Compiler.Native
{
    // Windows x64: XMM0 is the expression result; slots are RSP-relative.
    internal sealed class X64Emitter
    {
        private readonly List<byte> code = new List<byte>();
        private readonly List<Fixup> fixups = new List<Fixup>();
        private readonly List<byte> strings = new List<byte>();
        // Immutable, aligned binary64 data, keyed by raw bits (including -0).
        private readonly Dictionary<long, int> numberConstants = new Dictionary<long, int>();
        private readonly Dictionary<string, int> runtimeMessages = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<BranchFixup> branches = new List<BranchFixup>();
        private int slots, peakSlots, scratchDepth;
        private int frameStart = -1;
        private int frameBoundFixup, frameClearFixup;
        // Named numeric storage follows the ordinary 8-byte root/ABI slots.
        // Negative slot IDs are compile-time handles, never machine displacements.
        private sealed class PackedLocal
        {
            public int Tag, Offset, Bit;
        }
        private readonly List<PackedLocal> packedLocals = new List<PackedLocal>();
        private readonly List<KeyValuePair<int, int>> packedReferences = new List<KeyValuePair<int, int>>();
        private int packedBytes, flagByte, nextFlagBit;
        private bool registerFrame;
        private readonly HashSet<int> persistentSlots = new HashSet<int>();
        private readonly Label heapAllocate = new Label();
        private readonly Label heapCollect = new Label();
        private readonly Label utf8Convert = new Label();
        private const int SlotBase = 112; // 12 outgoing ABI slots + 16-byte root frame header
        private readonly List<Frame> frames = new List<Frame>();
        internal int ForeignIatStart { get; private set; }
        internal int ForeignIatSize { get; private set; }

        internal sealed class Frame
        {
            internal int Start, End, Size;
        }

        internal IList<Frame> Frames { get { return frames.AsReadOnly(); } }

        private sealed class Fixup
        {
            public int Position;
            public int DataOffset;
        }

        internal sealed class Label
        {
            internal int Position = -1;
        }

        private sealed class BranchFixup
        {
            public int Position;
            public Label Target;
        }

        public void Mark(Label label)
        {
            if (label.Position >= 0) throw new InvalidOperationException("Label already marked.");
            label.Position = code.Count;
        }

        private void BranchReference(Label label)
        {
            branches.Add(new BranchFixup { Position = code.Count, Target = label });
            Int32(0);
        }

        public void Jump(Label label)
        {
            Emit(0xE9); // jmp rel32
            BranchReference(label);
        }

        public void JumpIfFalse(Label label)
        {
            TruthToEax();
            Emit(0x85, 0xC0); // test eax, eax
            Emit(0x0F, 0x84); // jz rel32
            BranchReference(label);
        }

        // STL numeric truth is value != 0, including NaN. UCOMISD sets
        // parity for unordered comparisons; +/-0 are both false.
        private void TruthToEax()
        {
            Emit(0x66, 0x0F, 0x57, 0xC9); // xorpd xmm1, xmm1
            Emit(0x66, 0x0F, 0x2E, 0xC1); // ucomisd xmm0, xmm1
            Emit(0x0F, 0x95, 0xC0); // setne al
            Emit(0x0F, 0x9A, 0xC2); // setp dl
            Emit(0x08, 0xD0); // or al, dl
            Emit(0x0F, 0xB6, 0xC0); // movzx eax, al
        }

        private void EaxToNumber()
        {
            Emit(0xF2, 0x0F, 0x2A, 0xC0); // cvtsi2sd xmm0, eax
        }

        public void LogicalNot()
        {
            TruthToEax();
            Emit(0x83, 0xF0, 0x01); // xor eax, 1
            EaxToNumber();
        }

        public void Compare(ConditionalExpression.Operator operation, int leftSlot)
        {
            // The interpreter evaluates both operands, including && and ||.
            if (operation == ConditionalExpression.Operator.And || operation == ConditionalExpression.Operator.Or)
            {
                TruthToEax();
                Emit(0x89, 0xC1); // mov ecx, eax
                LoadSlot(leftSlot);
                TruthToEax();
                Emit(operation == ConditionalExpression.Operator.And ? (byte)0x21 : (byte)0x09, 0xC8);
                EaxToNumber();
                return;
            }
            Emit(0x66, 0x0F, 0x28, 0xC8); // movapd xmm1, xmm0
            LoadSlot(leftSlot);
            Emit(0x66, 0x0F, 0x2E, 0xC1); // ucomisd left, right
            switch (operation)
            {
                case ConditionalExpression.Operator.Equals:
                    Emit(0x0F, 0x94, 0xC0); // sete al
                    OrderedOnly();
                    break;
                case ConditionalExpression.Operator.NotEquals:
                    Emit(0x0F, 0x95, 0xC0); // setne al
                    Emit(0x0F, 0x9A, 0xC2); // setp dl
                    Emit(0x08, 0xD0); // or al, dl
                    break;
                case ConditionalExpression.Operator.LT:
                    Emit(0x0F, 0x92, 0xC0); // setb al
                    OrderedOnly();
                    break;
                case ConditionalExpression.Operator.LTEQ:
                    Emit(0x0F, 0x96, 0xC0); // setbe al
                    OrderedOnly();
                    break;
                case ConditionalExpression.Operator.GT:
                    Emit(0x0F, 0x97, 0xC0); // seta al
                    break;
                case ConditionalExpression.Operator.GTEQ:
                    Emit(0x0F, 0x93, 0xC0); // setae al
                    break;
                default: throw new CompilerException("Native MVP: unsupported comparison.", 0);
            }
            Emit(0x0F, 0xB6, 0xC0); // movzx eax, al
            EaxToNumber();
        }

        private void OrderedOnly()
        {
            Emit(0x0F, 0x9B, 0xC2); // setnp dl
            Emit(0x20, 0xD0); // and al, dl
        }

        public X64Emitter() { BeginFrame(); }

        public void BeginFrame(bool roots = true)
        {
            if (frameStart >= 0) throw new InvalidOperationException("Previous frame is open.");
            frameStart = code.Count;
            slots = peakSlots = scratchDepth = 0;
            directWords.Clear();
            persistentSlots.Clear();
            packedLocals.Clear(); packedReferences.Clear();
            packedBytes = 0; flagByte = 0; nextFlagBit = 8;
            registerFrame = roots;
            Emit(0x48, 0x81, 0xEC); // sub rsp, imm32
            Int32(0);
            if (roots)
            {
                // Root frame header: previous header, exclusive end of slots.
                // Preserve RCX (private ABI argument pointer) and all nonvolatile registers.
                Emit(0x48, 0x8B, 0x05); DataReference(PeWriter.GcFrames);
                Emit(0x48, 0x89, 0x44, 0x24, 0x60); // mov [rsp+96], rax
                Emit(0x4C, 0x8D, 0x94, 0x24); // lea r10, [rsp+frameSize]
                frameClearFixup = code.Count; Int32(0);
                Emit(0x48, 0x8D, 0x44, 0x24, 0x70); // lea rax, [rsp+112]
                var clear = new Label(); var done = new Label();
                Mark(clear);
                Emit(0x4C, 0x39, 0xD0); JumpCondition(0x83, done); // cmp rax,r10; jae
                Emit(0x48, 0xC7, 0x00); Int32(0); // mov qword [rax],0
                Emit(0x48, 0x83, 0xC0, 0x08); Jump(clear);
                Mark(done);
                // The compact numeric tail is initialized but not traced by GC.
                Emit(0x4C, 0x8D, 0x94, 0x24); // lea r10,[rsp+rootEnd]
                frameBoundFixup = code.Count; Int32(0);
                Emit(0x4C, 0x89, 0x54, 0x24, 0x68);
                Emit(0x48, 0x8D, 0x44, 0x24, 0x60);
                Emit(0x48, 0x89, 0x05); DataReference(PeWriter.GcFrames);
            }
        }

        // Private STL ABI: RCX points to consecutive 64-bit argument words
        // (binary64 or raw pointers) in the caller frame. The callee copies
        // the bits into its own local slots without numeric conversion.
        // This pointer stays valid across the call, and XMM0 is the result.
        public void LoadArgument(int index)
        {
            Emit(0xF2, 0x0F, 0x10, 0x81); // movsd xmm0, [rcx+disp32]
            Int32(checked(index * 8));
        }

        public void StoreIncomingArgument(int index, int slot)
        {
            // Packed encoders make no calls, but the bit encoder clobbers ECX.
            // Preserve the private ABI's argument pointer in unused shadow space.
            if (slot < 0) Emit(0x48, 0x89, 0x0C, 0x24); // mov [rsp],rcx
            LoadArgument(index);
            StoreSlot(slot);
            if (slot < 0) Emit(0x48, 0x8B, 0x0C, 0x24); // mov rcx,[rsp]
        }

        public void Call(Label target, int firstArgumentSlot)
        {
            if (firstArgumentSlot < 0) Emit(0x31, 0xC9); // xor ecx, ecx
            else
            {
                Emit(0x48, 0x8D, 0x8C, 0x24); // lea rcx, [rsp+disp32]
                Int32(firstArgumentSlot);
            }
            Emit(0xE8); // call rel32
            BranchReference(target);
        }

        public void EndFrame(bool entryPoint)
        {
            if (frameStart < 0) throw new InvalidOperationException("No open frame.");
            int rootEnd = SlotBase + peakSlots * 8;
            int required = checked(rootEnd + packedBytes);
            int frameSize = ((required + 8 + 15) & ~15) - 8;
            if (frameSize > 4088)
                throw new CompilerException("Native: stack frame limit exceeded.", 0);
            foreach (var reference in packedReferences)
                Patch32(reference.Key, rootEnd + reference.Value);
            Patch32(frameStart + 3, frameSize);
            if (registerFrame)
            {
                Patch32(frameClearFixup, frameSize);
                Patch32(frameBoundFixup, rootEnd);
                // Restore previous root frame without changing the XMM0 result.
                Emit(0x48, 0x8B, 0x44, 0x24, 0x60);
                Emit(0x48, 0x89, 0x05); DataReference(PeWriter.GcFrames);
            }
            if (entryPoint)
            {
                Emit(0x31, 0xC9); // xor ecx, ecx
                Emit(0xFF, 0x15); // call exit(0)
                DataReference(PeWriter.ExitIat);
                Emit(0x0F, 0x0B); // ud2
            }
            else
            {
                Emit(0x48, 0x81, 0xC4); // add rsp, imm32
                Int32(frameSize);
                Emit(0xC3); // ret
            }
            frames.Add(new Frame { Start = frameStart, End = code.Count, Size = frameSize });
            frameStart = -1;
        }

        public int NewSlot()
        {
            // Shadow space and GC root header are not expression slots.
            int offset = SlotBase + slots * 8;
            if (offset + 8 > 4088)
                throw new CompilerException("Native MVP: stack frame limit exceeded.", 0);
            slots++;
            peakSlots = Math.Max(peakSlots, slots);
            return offset;
        }

        public int NewVariableSlot()
        {
            if (scratchDepth != 0) throw new InvalidOperationException("Persistent slot allocated inside a scratch case.");
            int offset = NewSlot();
            persistentSlots.Add(offset);
            return offset;
        }

        public int NewPackedVariableSlot(int tag)
        {
            if (scratchDepth != 0) throw new InvalidOperationException("Packed slot allocated inside a scratch case.");
            // Rootless worker/callback frames keep the original ABI storage.
            if (!registerFrame) return NewVariableSlot();
            int width = PackedWidth(tag);
            var local = new PackedLocal { Tag = tag };
            if (width == 0)
            {
                if (nextFlagBit == 8) { flagByte = packedBytes++; nextFlagBit = 0; }
                local.Offset = flagByte; local.Bit = nextFlagBit++;
            }
            else
            {
                local.Offset = packedBytes;
                packedBytes = checked(packedBytes + width);
            }
            packedLocals.Add(local);
            return -packedLocals.Count;
        }

        private PackedLocal PackedLocalAddress(int slot)
        {
            PackedLocal local = packedLocals[-slot - 1];
            Emit(0x48, 0x8D, 0x84, 0x24); // lea rax,[rsp+packedOffset]
            packedReferences.Add(new KeyValuePair<int, int>(code.Count, local.Offset));
            Int32(0);
            if (local.Tag == 4) { Emit(0xB9); Int32(local.Bit); } // mov ecx,bit
            return local;
        }

        public void ClearNamedRoot(int slot)
        {
            if (slot < 0) return;
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(slot); Int32(0);
        }

        // Alternative dispatch cases are mutually exclusive at runtime. Keep
        // the frame high-water mark, but reuse their temporary slot ranges.
        // The body must not return a slot allocated inside this scope.
        public void EmitScratchCase(Action body)
        {
            int first = slots;
            scratchDepth++;
            try
            {
                body();
                ClearTemporariesSince(first); // MOV preserves XMM0 and flags
            }
            finally { slots = first; scratchDepth--; }
        }

        public int SlotCount { get { return slots; } }

        // Release expression temporaries when their enclosing statement ends.
        // MOV does not modify flags or the XMM0 expression result.
        public void ClearTemporariesSince(int first)
        {
            for (int i = first; i < slots; i++)
            {
                int offset = SlotBase + i * 8;
                if (persistentSlots.Contains(offset)) continue;
                Emit(0x48, 0xC7, 0x84, 0x24); Int32(offset); Int32(0);
            }
        }

        // Sized integers use the raw 64-bit ABI word in XMM0, never binary64.
        public void LoadInteger(ulong value)
        {
            Emit(0x48, 0xB8); Int64(unchecked((long)value)); RaxToValue();
        }

        // Unmanaged memory belongs to the program, not the STL heap/GC.
        // The address and all payloads travel as exact uint64 machine words.
        public void MachineAlloc()
        {
            ValueToRax();
            Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x85, "memAlloc: zero size");
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "memAlloc: size exceeds 64 MiB");
            Emit(0x48, 0x89, 0xC2); // mov rdx,rax
            Emit(0xB9); Int32(1);   // mov ecx,1
            CallImport(PeWriter.CallocIat);
            Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x85, "memAlloc: allocation failed");
            RaxToValue();
        }

        public void MachineFree()
        {
            ValueToRax();
            Emit(0x48, 0x89, 0xC1); // mov rcx,rax
            CallImport(PeWriter.FreeIat);
            LoadNumber(0);
        }

        public void MachineLoad(int width)
        {
            ValueToRax();
            Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x85, "memLoad: null address");
            switch (width)
            {
                case 8: Emit(0x0F, 0xB6, 0x00); break; // movzx eax,byte [rax]
                case 16: Emit(0x0F, 0xB7, 0x00); break;
                case 32: Emit(0x8B, 0x00); break;
                case 64: Emit(0x48, 0x8B, 0x00); break;
                default: throw new InvalidOperationException("Invalid machine width.");
            }
            RaxToValue();
        }

        public void MachineStore(int addressSlot, int width)
        {
            ValueToRax();
            LoadPointerRcx(addressSlot);
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, "memStore: null address");
            switch (width)
            {
                case 8: Emit(0x88, 0x01); break; // mov [rcx],al
                case 16: Emit(0x66, 0x89, 0x01); break;
                case 32: Emit(0x89, 0x01); break;
                case 64: Emit(0x48, 0x89, 0x01); break;
                default: throw new InvalidOperationException("Invalid machine width.");
            }
            RaxToValue();
        }

        public void MachineCopy(int destinationSlot, int sourceSlot)
        {
            ValueToRax();
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "memCopy: size exceeds 64 MiB");
            Emit(0x49, 0x89, 0xC0); // mov r8,rax (byte count)
            LoadPointerRcx(destinationSlot);
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, "memCopy: null destination");
            LoadPointerRdx(sourceSlot);
            Emit(0x48, 0x85, 0xD2); RuntimeCheck(0x85, "memCopy: null source");
            CallImport(PeWriter.MemmoveIat);
            RaxToValue();
        }

        public void MachineTimestamp()
        {
            Emit(0x0F, 0xAE, 0xE8); // lfence
            Emit(0x0F, 0x31);       // rdtsc
            Emit(0x48, 0xC1, 0xE2, 0x20);
            Emit(0x48, 0x09, 0xD0);
            Emit(0x0F, 0xAE, 0xE8); // lfence
            RaxToValue();
        }

        // One little-endian spill word per referenced GPR, shared by its aliases.
        // Packed offsets are fixed up after all ordinary frame slots are known.
        private readonly Dictionary<int, int> directWords = new Dictionary<int, int>();

        internal static int RegisterWidth(string name, out int reg)
        {
            bool wide;
            if (MachineRegister(name, out reg, out wide)) return wide ? 64 : 32;
            string[] low = { ":al", ":cl", ":dl", ":bl", "", "", ":sil", ":dil" };
            string[] word = { ":ax", ":cx", ":dx", ":bx", "", "", ":si", ":di" };
            for (int i = 0; i < 16; i++)
            {
                if (i == 4 || i == 5) continue;
                reg = i;
                if (name == (i < 8 ? low[i] : ":r" + i + "b")) return 8;
                if (name == (i < 8 ? word[i] : ":r" + i + "w")) return 16;
            }
            reg = -1;
            return 0;
        }

        private void DirectWord(int reg, bool load)
        {
            int offset;
            if (!directWords.TryGetValue(reg, out offset))
            {
                offset = packedBytes;
                packedBytes = checked(packedBytes + 8);
                directWords.Add(reg, offset);
            }
            MachineRex(true, reg, 4);
            Emit(load ? (byte)0x8B : (byte)0x89, (byte)(0x84 | (reg & 7) << 3), 0x24);
            packedReferences.Add(new KeyValuePair<int, int>(code.Count, offset));
            Int32(0);
        }

        private void DirectMove(int xmm, int reg, bool toXmm)
        {
            Emit(0x66);
            MachineRex(true, xmm, reg);
            Emit(0x0F, toXmm ? (byte)0x6E : (byte)0x7E, (byte)(0xC0 | xmm << 3 | (reg & 7)));
        }

        private static bool DirectSaved(int reg)
        {
            return reg == 3 || reg == 6 || reg == 7 || reg >= 12;
        }

        private void OperandPrefix(int bits, int field, int rm)
        {
            if (bits == 16) Emit(0x66);
            // Force a REX prefix for low-byte SIL/DIL rather than DH/BH.
            if (bits == 8 && field < 8 && rm < 8 && (field >= 4 || rm >= 4)) Emit(0x40);
            else MachineRex(bits == 64, field, rm);
        }

        private void RegisterOp(int bits, int dest, string op, int src)
        {
            if (op == "inc" || op == "dec" || op == "neg" || op == "not")
            {
                int extension = op == "inc" ? 0 : op == "dec" ? 1 : op == "not" ? 2 : 3;
                OperandPrefix(bits, 0, dest);
                Emit((byte)((extension < 2 ? 0xFE : 0xF6) + (bits == 8 ? 0 : 1)),
                    (byte)(0xC0 | extension << 3 | (dest & 7)));
                return;
            }
            if (op == "*")
            {
                // Two-operand IMUL has no byte form. Compute the low product
                // in the volatile RHS scratch register, then merge its low byte.
                int target = bits == 8 ? src : dest;
                int factor = bits == 8 ? dest : src;
                OperandPrefix(bits == 8 ? 32 : bits, target, factor);
                Emit(0x0F, 0xAF, (byte)(0xC0 | (target & 7) << 3 | (factor & 7)));
                if (bits == 8) RegisterOp(8, dest, "=", src);
                return;
            }
            int opcode;
            switch (op)
            {
                case "=": opcode = 0x89; break;
                case "+": opcode = 0x01; break;
                case "-": opcode = 0x29; break;
                case "&": opcode = 0x21; break;
                case "|": opcode = 0x09; break;
                case "^": opcode = 0x31; break;
                case "cmp": opcode = 0x39; break;
                default: throw MachineSyntax("unsupported register operation " + op);
            }
            OperandPrefix(bits, src, dest);
            Emit((byte)(opcode - (bits == 8 ? 1 : 0)), (byte)(0xC0 | (src & 7) << 3 | (dest & 7)));
        }

        public void DirectRegister(string name, string op, string sourceName)
        {
            if (!registerFrame) throw MachineSyntax("direct registers require an initialized STL frame.");
            int dest;
            int bits = RegisterWidth(name, out dest);
            if (bits == 0) throw MachineSyntax("unknown register " + name);
            int src = dest == 10 ? 11 : 10;
            int named;
            if (sourceName != null && RegisterWidth(sourceName, out named) == bits &&
                named != dest && !(bits == 8 && op == "*")) src = named;
            bool binary = op.Length == 1;
            if (DirectSaved(dest)) DirectMove(4, dest, true);
            if (binary && DirectSaved(src)) DirectMove(5, src, true);
            if (binary) DirectMove(0, src, false);
            if (op != "=" || bits < 32) DirectWord(dest, true);
            if (op.Length != 0)
            {
                RegisterOp(bits, dest, op, src);
                DirectWord(dest, false);
            }
            if (bits < 32)
            {
                OperandPrefix(bits == 8 ? 8 : 32, 0, dest);
                Emit(0x0F, bits == 8 ? (byte)0xB6 : (byte)0xB7, (byte)(0xC0 | (dest & 7)));
                RaxToValue();
            }
            else
            {
                if (bits == 32)
                {
                    MachineRex(false, 0, dest);
                    Emit(0x8B, (byte)(0xC0 | (dest & 7)));
                    RaxToValue();
                }
                else DirectMove(0, dest, true);
            }
            if (binary && DirectSaved(src)) DirectMove(5, src, false);
            if (DirectSaved(dest)) DirectMove(4, dest, false);
        }

        internal static int MachineBranchCode(string op)
        {
            switch (op)
            {
                case "jmp": return 0;
                case "je": case "jz": return 0x84;
                case "jne": case "jnz": return 0x85;
                case "jb": case "jc": return 0x82;
                case "jae": case "jnc": return 0x83;
                case "jbe": return 0x86;
                case "ja": return 0x87;
                case "jl": return 0x8C;
                case "jge": return 0x8D;
                case "jle": return 0x8E;
                case "jg": return 0x8F;
                case "jo": return 0x80;
                case "jno": return 0x81;
                case "js": return 0x88;
                case "jns": return 0x89;
                default: return -1;
            }
        }

        private void MachineFrameWord(int reg, int offset, bool read)
        {
            MachineRex(true, reg, 4);
            Emit(read ? (byte)0x8B : (byte)0x89, (byte)(0x84 | (reg & 7) << 3), 0x24);
            Int32(offset);
        }

        private static int MachineXmm(string token)
        {
            if (token.Length == 5 && token.StartsWith(":xmm", StringComparison.Ordinal) &&
                token[4] >= '0' && token[4] <= '5') return token[4] - '0';
            return -1;
        }

        private void MachineVector(string[] w)
        {
            int dst = MachineXmm(w[0]), src = MachineXmm(w[2]);
            if (dst >= 0 && src >= 0)
            {
                int opcode;
                switch (w[1])
                {
                    case "=": opcode = 0x6F; break;
                    case "paddb": opcode = 0xFC; break;
                    case "paddw": opcode = 0xFD; break;
                    case "paddd": opcode = 0xFE; break;
                    case "paddq": opcode = 0xD4; break;
                    case "psubb": opcode = 0xF8; break;
                    case "psubw": opcode = 0xF9; break;
                    case "psubd": opcode = 0xFA; break;
                    case "psubq": opcode = 0xFB; break;
                    case "^": opcode = 0xEF; break;
                    case "&": opcode = 0xDB; break;
                    case "|": opcode = 0xEB; break;
                    case "unpackq": opcode = 0x6C; break;
                    case "highq": opcode = 0x6D; break;
                    default: throw MachineSyntax("invalid SSE2 operation.");
                }
                Emit(0x66, 0x0F, (byte)opcode, (byte)(0xC0 | dst << 3 | src));
                return;
            }
            int reg; bool wide;
            if (w[1] != "=" || !MachineRegister(dst >= 0 ? w[2] : w[0], out reg, out wide) || !wide)
                throw MachineSyntax("MOVQ requires a 64-bit register.");
            int xmm = dst >= 0 ? dst : src;
            Emit(0x66); MachineRex(true, xmm, reg);
            Emit(0x0F, dst >= 0 ? (byte)0x6E : (byte)0x7E, (byte)(0xC0 | xmm << 3 | (reg & 7)));
        }

        public void MachineAsm(IList<string> instructions)
        {
            EmitScratchCase(() => EmitMachineBlock(instructions));
        }

        private void EmitMachineBlock(IList<string> instructions)
        {
            var labels = new Dictionary<string, Label>(StringComparer.Ordinal);
            var saves = new SortedDictionary<int, int>();
            var scratch = new SortedDictionary<int, int>();
            var vectors = new SortedSet<int>();
            var lines = new List<string[]>();
            foreach (string instruction in instructions)
            {
                string[] w = instruction.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (w.Length < 2 || w.Length > 3) throw MachineSyntax("invalid instruction: " + instruction);
                lines.Add(w);
                if (w[0] == "label" || MachineBranchCode(w[0]) >= 0)
                {
                    if (w.Length != 2 || !char.IsLetter(w[1][0])) throw MachineSyntax("invalid local label.");
                    foreach (char c in w[1]) if (!char.IsLetterOrDigit(c) && c != '_') throw MachineSyntax("invalid label name.");
                    if (w[0] == "label")
                    {
                        if (labels.ContainsKey(w[1])) throw MachineSyntax("duplicate label " + w[1]);
                        labels.Add(w[1], new Label());
                    }
                    continue;
                }
                foreach (string token in w)
                {
                    int r;
                    if (RegisterWidth(token, out r) != 0 && DirectSaved(r) && !saves.ContainsKey(r))
                        saves.Add(r, NewSlot());
                    int v = MachineXmm(token);
                    if (v >= 0) vectors.Add(v);
                }
                if (w[1] == "spill" || w[1] == "restore")
                {
                    int slot;
                    if (w.Length != 3 || !int.TryParse(w[2], System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out slot) || slot > 31)
                        throw MachineSyntax("expected stack slot 0..31.");
                    if (!scratch.ContainsKey(slot)) scratch.Add(slot, NewSlot());
                }
            }
            ValueToRax();
            foreach (var item in saves) MachineFrameWord(item.Key, item.Value, false);
            foreach (var item in saves) MachineMovImmediate(item.Key, true, 0);
            foreach (int r in new[] { 1, 2, 8, 9, 10, 11 }) MachineMovImmediate(r, true, 0);
            foreach (int v in vectors) Emit(0x66, 0x0F, 0xEF, (byte)(0xC0 | v << 3 | v));
            foreach (var item in scratch) MachineFrameWord(1, item.Value, false);
            Emit(0x48, 0x85, 0xC0);
            foreach (string[] w in lines)
            {
                int branch = MachineBranchCode(w[0]);
                if (w[0] == "label") Mark(labels[w[1]]);
                else if (branch >= 0)
                {
                    Label target;
                    if (!labels.TryGetValue(w[1], out target)) throw MachineSyntax("unknown label " + w[1]);
                    if (branch == 0) Jump(target); else JumpCondition((byte)branch, target);
                }
                else if (w[1] == "spill" || w[1] == "restore")
                {
                    int r; bool wide;
                    if (!MachineRegister(w[0], out r, out wide) || !wide) throw MachineSyntax("stack slots require a 64-bit register.");
                    MachineFrameWord(r, scratch[int.Parse(w[2], System.Globalization.CultureInfo.InvariantCulture)], w[1] == "restore");
                }
                else if (w.Length == 3 && (MachineXmm(w[0]) >= 0 || MachineXmm(w[2]) >= 0)) MachineVector(w);
                else if (!EmitNarrowInstruction(w)) EmitMachineInstruction(string.Join(" ", w));
            }
            foreach (var item in saves) MachineFrameWord(item.Key, item.Value, true);
            RaxToValue();
        }

        private static CompilerException MachineSyntax(string message)
        { return new CompilerException("Native asm64: " + message, 0); }

        private static bool MachineRegister(string text, out int register, out bool wide)
        {
            register = -1; wide = true;
            switch (text)
            {
                case ":rbx": register = 3; break; case ":ebx": register = 3; wide = false; break;
                case ":rsi": register = 6; break; case ":esi": register = 6; wide = false; break;
                case ":rdi": register = 7; break; case ":edi": register = 7; wide = false; break;
                case ":r12": register = 12; break; case ":r12d": register = 12; wide = false; break;
                case ":r13": register = 13; break; case ":r13d": register = 13; wide = false; break;
                case ":r14": register = 14; break; case ":r14d": register = 14; wide = false; break;
                case ":r15": register = 15; break; case ":r15d": register = 15; wide = false; break;
                case ":rax": register = 0; break; case ":eax": register = 0; wide = false; break;
                case ":rcx": register = 1; break; case ":ecx": register = 1; wide = false; break;
                case ":rdx": register = 2; break; case ":edx": register = 2; wide = false; break;
                case ":r8": register = 8; break; case ":r8d": register = 8; wide = false; break;
                case ":r9": register = 9; break; case ":r9d": register = 9; wide = false; break;
                case ":r10": register = 10; break; case ":r10d": register = 10; wide = false; break;
                case ":r11": register = 11; break; case ":r11d": register = 11; wide = false; break;
            }
            return register >= 0;
        }

        private static ulong MachineImmediate(string text)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            ulong result;
            long signed;
            if (text.StartsWith("#", StringComparison.Ordinal) || text.StartsWith("0x", StringComparison.Ordinal))
            {
                if (ulong.TryParse(text.Substring(text[0] == '#' ? 1 : 2), System.Globalization.NumberStyles.AllowHexSpecifier, culture, out result))
                    return result;
            }
            else if (ulong.TryParse(text, System.Globalization.NumberStyles.None, culture, out result)) return result;
            else if (long.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, culture, out signed)) return unchecked((ulong)signed);
            throw MachineSyntax("invalid integer operand '" + text + "'.");
        }

        private void MachineRex(bool wide, int reg, int rm)
        {
            int rex = 0x40 | (wide ? 8 : 0) | (reg >= 8 ? 4 : 0) | (rm >= 8 ? 1 : 0);
            if (rex != 0x40) Emit((byte)rex);
        }

        private static bool MachineFits32(ulong bits)
        { return bits <= uint.MaxValue || bits == unchecked((ulong)(long)(int)bits); }

        private void MachineMovImmediate(int reg, bool wide, ulong bits)
        {
            if (!wide && !MachineFits32(bits)) throw MachineSyntax("immediate exceeds 32 bits.");
            MachineRex(wide, 0, reg);
            Emit((byte)(0xB8 + (reg & 7)));
            if (wide) Int64(unchecked((long)bits)); else Int32(unchecked((int)bits));
        }

        private bool EmitNarrowInstruction(string[] words)
        {
            int dest;
            int bits = RegisterWidth(words[0], out dest);
            if (bits != 8 && bits != 16) return false;
            string op = words[1];
            bool unary = op == "inc" || op == "dec" || op == "not" || op == "neg";
            if (words.Length != (unary ? 2 : 3)) throw MachineSyntax("invalid narrow operand count.");
            if (unary) { RegisterOp(bits, dest, op, 0); return true; }
            int src;
            int width = RegisterWidth(words[2], out src);
            if (width != 0)
            {
                if (width != bits) throw MachineSyntax("register widths must match.");
                if (bits == 8 && op == "*") throw MachineSyntax("use a word register for IMUL inside asm64.");
                RegisterOp(bits, dest, op, src);
                return true;
            }
            ulong value = MachineImmediate(words[2]);
            if (value >= (1UL << bits) && value < unchecked(0UL - (1UL << (bits - 1))))
                throw MachineSyntax("immediate exceeds register width.");
            int ext;
            switch (op)
            {
                case "=": ext = 0; break;
                case "+": ext = 0; break;
                case "-": ext = 5; break;
                case "&": ext = 4; break;
                case "|": ext = 1; break;
                case "^": ext = 6; break;
                case "cmp": ext = 7; break;
                default: throw MachineSyntax("unsupported narrow immediate operation " + op);
            }
            OperandPrefix(bits, 0, dest);
            Emit((byte)((op == "=" ? 0xC6 : 0x80) + (bits == 16 ? 1 : 0)),
                (byte)(0xC0 | ext << 3 | (dest & 7)), unchecked((byte)value));
            if (bits == 16) Emit(unchecked((byte)(value >> 8)));
            return true;
        }

        private void EmitMachineInstruction(string instruction)
        {
            string[] words = instruction.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            int dest; bool wide;
            if (words.Length < 2 || words.Length > 3 || !MachineRegister(words[0], out dest, out wide))
                throw MachineSyntax("expected a supported :register and an operation: " + instruction);
            string op = words[1];
            if (words.Length == 2)
            {
                if (op == "bswap")
                {
                    MachineRex(wide, 0, dest);
                    Emit(0x0F, (byte)(0xC8 + (dest & 7)));
                    return;
                }
                if (op == "inc" || op == "dec")
                {
                    MachineRex(wide, 0, dest);
                    Emit(0xFF, (byte)((op == "inc" ? 0xC0 : 0xC8) | (dest & 7)));
                    return;
                }
                int ext = op == "not" ? 2 : op == "neg" ? 3 : -1;
                if (ext < 0) throw MachineSyntax("expected not, neg, inc, dec or bswap.");
                MachineRex(wide, 0, dest);
                Emit(0xF7, (byte)(0xC0 | ext << 3 | (dest & 7)));
                return;
            }
            string rhs = words[2];
            if (op == "=" && dest == 0)
            {
                int flag = rhs == "zf" ? 0x94 : rhs == "cf" ? 0x92 : rhs == "sf" ? 0x98 : rhs == "of" ? 0x90 : -1;
                if (flag >= 0)
                {
                    Emit(0x0F, (byte)flag, 0xC0); // setcc al
                    Emit(0x0F, 0xB6, 0xC0);     // movzx eax,al
                    return;
                }
            }
            int src; bool sourceWide;
            bool isRegister = MachineRegister(rhs, out src, out sourceWide);
            if (isRegister && sourceWide != wide) throw MachineSyntax("register widths must match.");
            if (op == "*")
            {
                if (isRegister)
                {
                    MachineRex(wide, dest, src);
                    Emit(0x0F, 0xAF, (byte)(0xC0 | (dest & 7) << 3 | (src & 7)));
                }
                else
                {
                    ulong factor = MachineImmediate(rhs);
                    if (wide ? factor != unchecked((ulong)(long)(int)factor) : !MachineFits32(factor))
                        throw MachineSyntax("IMUL immediate out of range.");
                    MachineRex(wide, dest, dest);
                    Emit(0x69, (byte)(0xC0 | (dest & 7) * 9)); Int32(unchecked((int)factor));
                }
                return;
            }
            if (op == "<<" || op == ">>" || op == "rol" || op == "ror" || op == "sar")
            {
                if (isRegister) throw MachineSyntax("shift count must be an immediate.");
                ulong count = MachineImmediate(rhs);
                if (count >= (wide ? 64UL : 32UL)) throw MachineSyntax("shift count out of range.");
                int shift = op == "rol" ? 0 : op == "ror" ? 1 : op == "sar" ? 7 : op == "<<" ? 4 : 5;
                MachineRex(wide, 0, dest); Emit(0xC1, (byte)(0xC0 | shift << 3 | (dest & 7)), (byte)count);
                return;
            }
            if (op == "=" && !isRegister) { MachineMovImmediate(dest, wide, MachineImmediate(rhs)); return; }
            int opcode, extension;
            switch (op)
            {
                case "=": opcode = 0x89; extension = -1; break;
                case "+": opcode = 0x01; extension = 0; break;
                case "-": opcode = 0x29; extension = 5; break;
                case "&": opcode = 0x21; extension = 4; break;
                case "|": opcode = 0x09; extension = 1; break;
                case "^": opcode = 0x31; extension = 6; break;
                case "adc": opcode = 0x11; extension = 2; break;
                case "sbb": opcode = 0x19; extension = 3; break;
                case "cmp": opcode = 0x39; extension = 7; break;
                default: throw MachineSyntax("unsupported operation '" + op + "'.");
            }
            if (isRegister)
            {
                MachineRex(wide, src, dest);
                Emit((byte)opcode, (byte)(0xC0 | (src & 7) << 3 | (dest & 7)));
            }
            else
            {
                ulong bits = MachineImmediate(rhs);
                if (wide ? bits != unchecked((ulong)(long)(int)bits) : !MachineFits32(bits))
                    throw MachineSyntax("arithmetic immediate must fit an imm32; load a register for larger values.");
                MachineRex(wide, 0, dest);
                Emit(0x81, (byte)(0xC0 | extension << 3 | (dest & 7))); Int32(unchecked((int)bits));
            }
        }

        private void ValueToRax() { Emit(0x66, 0x48, 0x0F, 0x7E, 0xC0); }
        private void CompareRaxConstant(ulong value)
        {
            Emit(0x49, 0xBA); Int64(unchecked((long)value)); // mov r10, imm64
            Emit(0x4C, 0x39, 0xD0); // cmp rax,r10
        }

        public void JumpIfTagDiffers(int tagSlot, ulong tag, Label target)
        {
            LoadSlot(tagSlot);
            ValueToRax();
            CompareRaxConstant(tag);
            JumpCondition(0x85, target); // jne
        }

        public void CheckSizedInteger(bool sourceUnsigned, bool targetUnsigned, int bits, string context)
        {
            ValueToRax();
            string message = context + ": integer overflow or incompatible type";
            if (targetUnsigned)
            {
                if (!sourceUnsigned) { Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x89, message); } // jns
                if (bits < 64) { CompareRaxConstant((1UL << bits) - 1); RuntimeCheck(0x86, message); }
            }
            else
            {
                ulong max = (1UL << (bits - 1)) - 1;
                if (sourceUnsigned) { CompareRaxConstant(max); RuntimeCheck(0x86, message); }
                else if (bits < 64)
                {
                    CompareRaxConstant(max); RuntimeCheck(0x8E, message);
                    CompareRaxConstant(unchecked((ulong)(-(1L << (bits - 1))))); RuntimeCheck(0x8D, message);
                }
            }
        }

        private void CompareDoubleConstant(double value)
        {
            // ucomisd xmm0,[rip+disp32]. Reject NaN separately before using flags.
            long bits = BitConverter.DoubleToInt64Bits(value);
            int offset;
            if (!numberConstants.TryGetValue(bits, out offset))
            {
                offset = ReserveData(BitConverter.GetBytes(bits), 8);
                numberConstants.Add(bits, offset);
            }
            Emit(0x66, 0x0F, 0x2E, 0x05); DataReference(offset);
        }

        public void DoubleToSizedInteger(bool unsigned, int bits, bool truncate, string context)
        {
            string message = context + ": value is not representable as an integer";
            Emit(0x66, 0x0F, 0x2E, 0xC0); RuntimeCheck(0x8B, message); // ordered
            // Conversion bounds: signed truncation admits values just below zero for unsigned
            // explicit conversions (e.g. -0.5 -> 0). Upper bounds are exclusive.
            CompareDoubleConstant(unsigned ? (truncate ? -1.0 : 0.0) : -9223372036854775808.0);
            RuntimeCheck(unsigned && truncate ? (byte)0x87 : (byte)0x83, message);
            CompareDoubleConstant(unsigned ? 18446744073709551616.0 : 9223372036854775808.0);
            RuntimeCheck(0x82, message);
            if (unsigned)
            {
                var small = new Label(); var done = new Label();
                CompareDoubleConstant(9223372036854775808.0);
                Emit(0x0F, 0x82); BranchReference(small);
                // For [2^63,2^64), subtract 2^63 exactly, convert, then set the high bit.
                BinaryConstant("-", 9223372036854775808.0);
                Emit(0x66, 0x0F, 0x28, 0xC8); // preserve reduced value for round-trip
                Emit(0xF2, 0x48, 0x0F, 0x2C, 0xC0);
                if (!truncate)
                {
                    RaxToNumber(); Emit(0x66, 0x0F, 0x2E, 0xC1); RuntimeCheck(0x84, message);
                }
                Emit(0x48, 0x0F, 0xBA, 0xE8, 0x3F); // bts rax,63
                Jump(done); Mark(small);
                Emit(0x66, 0x0F, 0x28, 0xC8);
                Emit(0xF2, 0x48, 0x0F, 0x2C, 0xC0);
                if (!truncate)
                {
                    RaxToNumber(); Emit(0x66, 0x0F, 0x2E, 0xC1); RuntimeCheck(0x84, message);
                }
                Mark(done);
            }
            else
            {
                Emit(0x66, 0x0F, 0x28, 0xC8);
                Emit(0xF2, 0x48, 0x0F, 0x2C, 0xC0);
                if (!truncate)
                {
                    RaxToNumber(); Emit(0x66, 0x0F, 0x2E, 0xC1); RuntimeCheck(0x84, message);
                }
            }
            RaxToValue(); CheckSizedInteger(unsigned, unsigned, bits, context);
        }

        // Sized reals are carried as exactly representable binary64 values in
        // the existing ABI. Only their precision is narrowed; slots remain 8 bytes.
        public void CheckSizedFloat(int bits, bool unsigned, string context)
        {
            string message = context + ": floating-point overflow or incompatible type";
            Emit(0x66, 0x0F, 0x2E, 0xC0); RuntimeCheck(0x8B, message); // ordered
            CompareDoubleConstant(double.MaxValue); RuntimeCheck(0x86, message);
            CompareDoubleConstant(unsigned ? 0.0 : -double.MaxValue); RuntimeCheck(0x83, message);
            if (bits == 32)
            {
                Emit(0xF2, 0x0F, 0x5A, 0xC0); // cvtsd2ss xmm0,xmm0
                Emit(0xF3, 0x0F, 0x5A, 0xC0); // cvtss2sd xmm0,xmm0
                CompareDoubleConstant(float.MaxValue); RuntimeCheck(0x86, message);
                CompareDoubleConstant(-float.MaxValue); RuntimeCheck(0x83, message);
            }
            else if (bits == 8 || bits == 16)
            {
                // Save sign in r11 and quantize the positive magnitude.
                ValueToRax();
                Emit(0x49, 0x89, 0xC3); // mov r11,rax
                Emit(0x49, 0xC1, 0xEB, 0x3F); // shr r11,63
                Emit(0x49, 0xC1, 0xE3, 0x3F); // shl r11,63
                Emit(0x48, 0x0F, 0xBA, 0xF0, 0x3F); // btr rax,63
                RaxToValue();
                CompareDoubleConstant(bits == 8 ? 256.0 : 65536.0); RuntimeCheck(0x86, message);
                var subnormal = new Label(); var rounded = new Label();
                CompareDoubleConstant(bits == 8 ? 1.0 / 64.0 : 1.0 / 16384.0);
                Emit(0x0F, 0x82); BranchReference(subnormal);
                // Round discarded mantissa bits, ties to even (no binary32 intermediate).
                int shift = bits == 8 ? 49 : 42;
                ulong mask = (1UL << shift) - 1;
                ValueToRax();
                Emit(0x49, 0x89, 0xC2); // mov r10,rax
                Emit(0x49, 0xC1, 0xEA, (byte)shift); // shr r10,shift
                Emit(0x41, 0x83, 0xE2, 0x01); // and r10d,1
                Emit(0x4C, 0x01, 0xD0); // add rax,r10
                Emit(0x49, 0xBA); Int64((long)(mask >> 1));
                Emit(0x4C, 0x01, 0xD0); // add rax,r10
                Emit(0x49, 0xBA); Int64(unchecked((long)~mask));
                Emit(0x4C, 0x21, 0xD0); // and rax,r10
                RaxToValue(); Jump(rounded);
                Mark(subnormal);
                double scale = bits == 8 ? 512.0 : 16777216.0;
                BinaryConstant("*", scale);
                // Small positive magnitude: use the exact half-way test instead
                // of relying on a DLL to preserve the MXCSR rounding mode.
                Emit(0xF2, 0x48, 0x0F, 0x2C, 0xC0); // cvttsd2si rax,xmm0
                Emit(0x49, 0x89, 0xC2); // mov r10,rax
                Emit(0x66, 0x0F, 0x28, 0xC8); // movapd xmm1,xmm0
                RaxToNumber();
                Emit(0xF2, 0x0F, 0x5C, 0xC8); // subsd xmm1,xmm0
                Emit(0x66, 0x0F, 0x28, 0xC1); // movapd xmm0,xmm1
                CompareDoubleConstant(0.5);
                var roundUp = new Label(); var roundDone = new Label();
                Emit(0x0F, 0x87); BranchReference(roundUp);
                Emit(0x0F, 0x82); BranchReference(roundDone);
                Emit(0x41, 0xF6, 0xC2, 0x01); // test r10b,1
                Emit(0x0F, 0x84); BranchReference(roundDone);
                Mark(roundUp); Emit(0x49, 0xFF, 0xC2); // inc r10
                Mark(roundDone); Emit(0x4C, 0x89, 0xD0); // mov rax,r10
                RaxToNumber(); BinaryConstant("*", 1.0 / scale);
                Mark(rounded);
                CompareDoubleConstant(bits == 8 ? 240.0 : 65504.0); RuntimeCheck(0x86, message);
                ValueToRax(); Emit(0x4C, 0x09, 0xD8); // or rax,r11
                RaxToValue();
            }
        }

        public void CheckFloatTruth()
        {
            CompareDoubleConstant(0.0);
            var valid = new Label();
            Emit(0x0F, 0x84); BranchReference(valid);
            CompareDoubleConstant(1.0); RuntimeCheck(0x84, "typed logical value must be 0 or 1");
            Mark(valid);
        }

        public void SizedIntegerToDouble(bool unsigned, bool allowRounding, string context)
        {
            int original = NewSlot(); StoreSlot(original);
            ValueToRax();
            if (unsigned)
            {
                var small = new Label(); var done = new Label();
                Emit(0x48, 0x85, 0xC0); Emit(0x0F, 0x89); BranchReference(small);
                // (n >> 1) | (n & 1), then double: correctly rounded unsigned conversion.
                Emit(0x48, 0x89, 0xC2); // mov rdx,rax
                Emit(0x83, 0xE2, 0x01); // and edx,1
                Emit(0x48, 0xD1, 0xE8); // shr rax,1
                Emit(0x48, 0x09, 0xD0); // or rax,rdx
                RaxToNumber(); BinaryConstant("*", 2.0); Jump(done);
                Mark(small); RaxToNumber(); Mark(done);
            }
            else RaxToNumber();
            if (!allowRounding)
            {
                int result = NewSlot(); StoreSlot(result);
                DoubleToSizedInteger(unsigned, 64, false, context);
                ValueToRax();
                Emit(0x48, 0x3B, 0x84, 0x24); Int32(original); // cmp rax,[rsp+original]
                RuntimeCheck(0x84, context + ": integer cannot be represented exactly as binary64");
                LoadSlot(result);
            }
        }

        public void SizedTruthToNumber()
        {
            ValueToRax(); CompareRaxConstant(1);
            RuntimeCheck(0x86, "typed logical value must be 0 or 1");
            RaxToNumber();
        }

        public void SizedNegate(bool unsigned)
        {
            ValueToRax(); Emit(0x48, 0xF7, 0xD8); // neg rax
            RuntimeCheck(unsigned ? (byte)0x83 : (byte)0x81, "integer negation overflow"); // jnc / jno
            RaxToValue();
        }

        private void LoadSizedOperands(int leftSlot)
        {
            // right -> r10; left -> rax
            Emit(0x66, 0x49, 0x0F, 0x7E, 0xC2);
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(leftSlot);
        }

        public void SizedBinary(string operation, int leftSlot, bool unsigned)
        {
            LoadSizedOperands(leftSlot);
            const string message = "typed integer arithmetic overflow";
            switch (operation)
            {
                case "+":
                    Emit(0x4C, 0x01, 0xD0); RuntimeCheck(unsigned ? (byte)0x83 : (byte)0x81, message); break;
                case "-":
                    Emit(0x4C, 0x29, 0xD0); RuntimeCheck(unsigned ? (byte)0x83 : (byte)0x81, message); break;
                case "*":
                    if (unsigned)
                    {
                        Emit(0x49, 0xF7, 0xE2); // mul r10 -> rdx:rax
                        RuntimeCheck(0x83, message);
                    }
                    else { Emit(0x49, 0x0F, 0xAF, 0xC2); RuntimeCheck(0x81, message); }
                    break;
                case "/":
                    Emit(0x4D, 0x85, 0xD2); RuntimeCheck(0x85, "integer division by zero");
                    if (unsigned) { Emit(0x31, 0xD2); Emit(0x49, 0xF7, 0xF2); }
                    else
                    {
                        // Avoid the hardware exception on INT64_MIN / -1.
                        var safe = new Label();
                        Emit(0x49, 0x83, 0xFA, 0xFF); Emit(0x0F, 0x85); BranchReference(safe);
                        Emit(0x49, 0xBB); Int64(long.MinValue);
                        Emit(0x4C, 0x39, 0xD8); RuntimeCheck(0x85, message);
                        Mark(safe); Emit(0x48, 0x99); Emit(0x49, 0xF7, 0xFA);
                    }
                    break;
                default: throw new CompilerException("Native: unsupported sized integer operation.", 0);
            }
            RaxToValue();
        }

        public void SizedCompare(ConditionalExpression.Operator operation, int leftSlot, bool unsigned)
        {
            LoadSizedOperands(leftSlot); Emit(0x4C, 0x39, 0xD0);
            byte condition;
            switch (operation)
            {
                case ConditionalExpression.Operator.Equals: condition = 0x94; break;
                case ConditionalExpression.Operator.NotEquals: condition = 0x95; break;
                case ConditionalExpression.Operator.LT: condition = unsigned ? (byte)0x92 : (byte)0x9C; break;
                case ConditionalExpression.Operator.LTEQ: condition = unsigned ? (byte)0x96 : (byte)0x9E; break;
                case ConditionalExpression.Operator.GT: condition = unsigned ? (byte)0x97 : (byte)0x9F; break;
                case ConditionalExpression.Operator.GTEQ: condition = unsigned ? (byte)0x93 : (byte)0x9D; break;
                default: throw new CompilerException("Native: unsupported sized comparison.", 0);
            }
            Emit(0x0F, condition, 0xC0); Emit(0x0F, 0xB6, 0xC0); RaxToValue();
        }

        private int SizedFormat(bool unsigned, bool newline)
        {
            // msvcrt's I64 length modifier works on the target Windows CRT.
            return ReserveData(Encoding.ASCII.GetBytes((unsigned ? "%I64u" : "%I64d") + (newline ? "\n\0" : "\0")), 1);
        }

        public void WriteSizedInteger(bool newline, bool unsigned)
        {
            Emit(0x66, 0x48, 0x0F, 0x7E, 0xC2); // movq rdx,xmm0
            Emit(0x48, 0x8D, 0x0D); DataReference(SizedFormat(unsigned, newline));
            CallImport(PeWriter.PrintfIat);
        }

        public void SizedIntegerToString(bool unsigned)
        {
            int value = NewSlot(); StoreSlot(value);
            Emit(0xB9); Int32(64); AllocateString();
            int buffer = SaveRax(); LoadPointerRcx(buffer);
            Emit(0x48, 0x8D, 0x15); DataReference(SizedFormat(unsigned, false));
            LoadR8(value); CallImport(PeWriter.SprintfIat); LoadSlot(buffer);
        }

        public void LoadNumber(double value)
        {
            long bits = BitConverter.DoubleToInt64Bits(value);
            if (bits >= 0 && bits <= uint.MaxValue)
            {
                // mov eax,imm32 zero-extends RAX, preserving flags like MOV r64.
                Emit(0xB8); Int32(unchecked((int)bits));
            }
            else
            {
                Emit(0x48, 0xB8); Int64(bits);
            }
            Emit(0x66, 0x48, 0x0F, 0x6E, 0xC0); // movq xmm0, rax
        }

        public byte[] StringData { get { return strings.ToArray(); } }

        private int ReserveData(byte[] bytes, int alignment)
        {
            while ((PeWriter.DataSize + strings.Count) % alignment != 0) strings.Add(0);
            int offset = checked(PeWriter.DataSize + strings.Count);
            strings.AddRange(bytes);
            return offset;
        }

        // Reserve all new IAT/ILT words before emission, keeping existing runtime
        // offsets unchanged. PE writer fills in their RVAs after code size is known.
        internal IList<PeWriter.ForeignLibrary> PrepareForeignImports(IList<ForeignSignature> declarations)
        {
            var groups = new List<PeWriter.ForeignLibrary>();
            var lookup = new Dictionary<string, PeWriter.ForeignLibrary>(StringComparer.OrdinalIgnoreCase);
            foreach (ForeignSignature signature in declarations)
            {
                PeWriter.ForeignLibrary group;
                if (!lookup.TryGetValue(signature.Library, out group))
                {
                    group = new PeWriter.ForeignLibrary();
                    group.Name = ReserveData(Encoding.ASCII.GetBytes(signature.Library + "\0"), 1);
                    lookup.Add(signature.Library, group); groups.Add(group);
                }
                group.Signatures.Add(signature);
            }
            if (groups.Count == 0) return groups;
            int total = PeWriter.IatSize;
            foreach (PeWriter.ForeignLibrary group in groups)
                total = checked(total + (group.Signatures.Count + 1) * 8);
            // Keep the complete IAT contiguous for the PE IAT data directory.
            // Existing runtime fixups will be redirected to this new region.
            ForeignIatStart = ReserveData(new byte[total], 8);
            ForeignIatSize = total;
            int nextIat = ForeignIatStart + PeWriter.IatSize;
            foreach (PeWriter.ForeignLibrary group in groups)
            {
                int size = checked((group.Signatures.Count + 1) * 8);
                group.Lookup = ReserveData(new byte[size], 8);
                group.Iat = nextIat;
                nextIat += size;
                for (int i = 0; i < group.Signatures.Count; i++)
                {
                    ForeignSignature signature = group.Signatures[i];
                    signature.IatOffset = group.Iat + i * 8;
                    group.Names.Add(ReserveData(Encoding.ASCII.GetBytes("\0\0" + signature.Export + "\0"), 2));
                }
            }
            return groups;
        }

        // Convert arguments before loading any volatile ABI registers. Subsequent
        // conversions can call the tracked allocator/CRT, so all words are rooted.
        public int PrepareForeignArgument(ForeignKind kind, bool gdiHandle = false)
        {
            if (kind == ForeignKind.Utf16)
            {
                int source = NewSlot(); StoreSlot(source);
                return WidePath(source);
            }
            if (kind == ForeignKind.I32 || kind == ForeignKind.U32)
            {
                // cvttsd2si rax,xmm0; invalid values produce INT64_MIN and fail bounds.
                Emit(0xF2, 0x48, 0x0F, 0x2C, 0xC0);
                if (kind == ForeignKind.I32)
                {
                    Emit(0x48, 0x3D); Int32(int.MinValue); RuntimeCheck(0x8D, "extern i32 argument out of range");
                    Emit(0x48, 0x3D); Int32(int.MaxValue); RuntimeCheck(0x8E, "extern i32 argument out of range");
                }
                else
                {
                    Emit(0x41, 0xBA); Int32(-1); // mov r10d,0xffffffff (zero extended)
                    Emit(0x4C, 0x39, 0xD0); RuntimeCheck(0x86, "extern u32 argument out of range");
                }
                RaxToValue();
            }
            else if (kind == ForeignKind.I64 || kind == ForeignKind.U64 || kind == ForeignKind.Handle)
            {
                // STL numbers are binary64. Reject values that cannot be round-tripped exactly.
                Emit(0x66, 0x0F, 0x28, 0xC8); // movapd xmm1,xmm0
                Emit(0xF2, 0x48, 0x0F, 0x2C, 0xC0); // cvttsd2si rax,xmm0
                CheckForeignExactInteger(kind, "extern 64-bit argument out of exact range");
                RaxToNumber();
                Emit(0x66, 0x0F, 0x2E, 0xC1); // ucomisd xmm0,xmm1
                RuntimeCheck(0x8B, "extern 64-bit argument must be an exact integer"); // jnp
                RuntimeCheck(0x84, "extern 64-bit argument must be an exact integer"); // je
                if (gdiHandle)
                {
                    Emit(0x41, 0xBA); Int32(-1); // mov r10d,0xffffffff
                    Emit(0x4C, 0x39, 0xD0); RuntimeCheck(0x86, "extern GDI handle out of range");
                    Emit(0x48, 0x63, 0xC0); // movsxd rax,eax: Win64 handle sign extension
                }
                RaxToValue();
            }
            else if (kind == ForeignKind.F32)
            {
                Emit(0xF2, 0x0F, 0x5A, 0xC0); // cvtsd2ss xmm0,xmm0
            }
            else if (kind == ForeignKind.NullPointer)
            {
                TruthToEax(); Emit(0x85, 0xC0); RuntimeCheck(0x84, "extern nullptr requires numeric zero");
                LoadNumber(0);
            }
            int slot = NewSlot(); StoreSlot(slot); return slot;
        }

        private void CheckForeignExactInteger(ForeignKind kind, string message)
        {
            const long maxExact = 9007199254740991L;
            Emit(0x49, 0xBA); Int64(maxExact); // mov r10, maxExact
            Emit(0x4C, 0x39, 0xD0); // cmp rax,r10
            RuntimeCheck(kind == ForeignKind.I64 ? (byte)0x8E : (byte)0x86, message);
            if (kind == ForeignKind.I64)
            {
                Emit(0x49, 0xBA); Int64(-maxExact);
                Emit(0x4C, 0x39, 0xD0);
                RuntimeCheck(0x8D, message);
            }
        }

        // A temporary contiguous byte buffer is distinct from the tagged array.
        // Both pointers remain rooted until the DLL returns and copy-back completes.
        public int PrepareForeignBuffer(int arraySlot, bool copyIn, int minimumLength, string sizeMessage, bool packedByte = false)
        {
            LoadPointerRdx(arraySlot);
            if (packedByte)
            {
                Emit(0x83, 0x7A, 0xFC, 0x04); RuntimeCheck(0x84, "extern buffer storage mismatch");
                Emit(0x48, 0x83, 0x7A, 0x08, 0x06); RuntimeCheck(0x84, "extern packed byte buffer requires uint8");
            }
            Emit(0x48, 0x8B, 0x0A); // mov rcx,[rdx] (length)
            Emit(0x48, 0x83, 0xF9, 0x01); RuntimeCheck(0x83, "extern byte buffer size out of range (1..1048576)");
            Emit(0x48, 0x81, 0xF9); Int32(1048576); RuntimeCheck(0x86, "extern byte buffer size out of range (1..1048576)");
            if (minimumLength > 1)
            {
                Emit(0x48, 0x81, 0xF9); Int32(minimumLength); // cmp rcx, minimumLength
                RuntimeCheck(0x83, sizeMessage); // jae
            }
            CallRaw(heapAllocate); // calloc-backed, untagged GC object
            Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x85, "extern byte buffer allocation failed");
            int buffer = SaveRax();
            if (copyIn) TransferForeignBytes(arraySlot, buffer, true, packedByte);
            return buffer;
        }

        // Build a zero-initialized OPENFILENAMEW (Windows x64, 152 bytes).
        // Keep both GC pointers in frame slots for the entire synchronous call.
        public int PrepareFileDialog(int arraySlot, int bufferSlot, int flags)
        {
            LoadPointerRdx(arraySlot);
            Emit(0x48, 0x8B, 0x0A); // mov rcx,[rdx] (length)
            Emit(0x48, 0x81, 0xF9); Int32(65536);
            RuntimeCheck(0x86, "extern file dialog buffer must be even and at most 65536 bytes");
            Emit(0xF6, 0xC1, 0x01); // test cl,1
            RuntimeCheck(0x84, "extern file dialog buffer must be even and at most 65536 bytes");
            Emit(0xB9); Int32(152);
            CallRaw(heapAllocate);
            Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x85, "extern file dialog allocation failed");
            int structure = SaveRax();
            Emit(0xC7, 0x00); Int32(152); // lStructSize
            LoadPointerRdx(bufferSlot);
            Emit(0x48, 0x89, 0x50, 0x30); // lpstrFile [rax+48]
            LoadPointerRdx(arraySlot);
            Emit(0x48, 0x8B, 0x0A, 0x48, 0xD1, 0xE9); // rcx = length / 2
            Emit(0x89, 0x48, 0x38); // nMaxFile [rax+56]
            Emit(0xC7, 0x40, 0x60); Int32(flags); // Flags [rax+96]
            return structure;
        }

        // Capacity is in UTF-16 code units, not bytes. Check the actual
        // converted Win32 argument before the DLL can write into the buffer.
        public void CheckWideBufferCapacity(int arraySlot, int capacitySlot)
        {
            LoadPointerRdx(arraySlot);
            Emit(0x48, 0x8B, 0x0A, 0x48, 0xD1, 0xE9); // rcx = length / 2
            LoadR8(capacitySlot);
            Emit(0x49, 0x83, 0xF8, 0x01); RuntimeCheck(0x8D, "extern UTF-16 buffer capacity out of range");
            Emit(0x49, 0x39, 0xC8); RuntimeCheck(0x86, "extern UTF-16 buffer capacity out of range");
        }

        // Decode exactly count UTF-16LE code units from an initialized byte
        // array. The destination is GC rooted and NUL-terminated by calloc.
        public void DecodeUtf16(int arraySlot)
        {
            int units = PrepareForeignArgument(ForeignKind.I64);
            var empty = new Label(); var done = new Label();
            LoadR8(units);
            Emit(0x49, 0x83, 0xF8, 0); RuntimeCheck(0x8D, "utf16Decode count out of range");
            Emit(0x49, 0x81, 0xF8); Int32(32767); RuntimeCheck(0x86, "utf16Decode count out of range");
            Emit(0x4D, 0x85, 0xC0); JumpCondition(0x84, empty);
            LoadPointerRdx(arraySlot);
            Emit(0x48, 0x8B, 0x0A, 0x48, 0xD1, 0xE9);
            Emit(0x49, 0x39, 0xC8); RuntimeCheck(0x86, "utf16Decode count exceeds array length");
            int source = PrepareForeignBuffer(arraySlot, true, 1, "");
            LoadPointerRcx(units);
            Emit(0x48, 0x8D, 0x0C, 0x49); // lea rcx,[rcx+rcx*2]
            int capacity = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(capacity);
            Emit(0x48, 0xFF, 0xC1); // inc rcx (extra NUL)
            AllocateString(); int destination = SaveRax();
            LoadPointerRcx(destination);
            Emit(0x48, 0x89, 0x4C, 0x24, 0x20); // lpMultiByteStr
            LoadPointerRcx(capacity);
            Emit(0x48, 0x89, 0x4C, 0x24, 0x28); // cbMultiByte
            Emit(0x31, 0xC0);
            Emit(0x48, 0x89, 0x44, 0x24, 0x30, 0x48, 0x89, 0x44, 0x24, 0x38);
            Emit(0xB9); Int32(65001); // CP_UTF8
            Emit(0xBA); Int32(128); // WC_ERR_INVALID_CHARS
            LoadR8(source); LoadR9(units);
            CallImport(PeWriter.WideCharToMultiByteIat);
            CheckEaxNonzero("utf16Decode invalid UTF-16");
            Emit(0x89, 0xC0); int written = SaveRax();
            LoadPointerRcx(destination); CallImport(PeWriter.StrlenIat);
            CheckRaxEqualsSlot(written, "utf16Decode embedded NUL");
            LoadSlot(destination); Jump(done);
            Mark(empty); LoadString(""); Mark(done);
        }

        public void CopyForeignBufferBack(int arraySlot, int bufferSlot, bool packedByte = false)
        {
            TransferForeignBytes(arraySlot, bufferSlot, false, packedByte);
        }

        private void TransferForeignBytes(int arraySlot, int bufferSlot, bool copyIn, bool packedByte = false)
        {
            // RDX = current tagged cell; R9 = current byte; R8 = remaining length.
            // No calls or allocations on the successful path.
            LoadPointerRdx(arraySlot); LoadR9(bufferSlot);
            Emit(0x4C, 0x8B, 0x02); // mov r8,[rdx]
            Emit(0x48, 0x83, 0xC2, packedByte ? (byte)0x10 : (byte)0x08); // skip array header
            var loop = new Label(); var done = new Label();
            Mark(loop);
            Emit(0x4D, 0x85, 0xC0); JumpCondition(0x84, done);
            if (packedByte)
            {
                if (copyIn) Emit(0x8A, 0x02, 0x41, 0x88, 0x01); // [rdx] -> [r9]
                else Emit(0x41, 0x8A, 0x01, 0x88, 0x02); // [r9] -> [rdx]
            }
            else if (copyIn)
            {
                Emit(0x48, 0x83, 0x7A, 0x08, 0x01); // numeric tag
                RuntimeCheck(0x84, "extern byte buffer requires initialized numeric cells");
                Emit(0xF2, 0x0F, 0x10, 0x02); // movsd xmm0,[rdx]
                Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax,xmm0
                Emit(0x3D); Int32(255); RuntimeCheck(0x86, "extern byte buffer requires integers in 0..255");
                Emit(0xF2, 0x0F, 0x2A, 0xC8); // cvtsi2sd xmm1,eax
                Emit(0x66, 0x0F, 0x2E, 0xC1); // ucomisd xmm0,xmm1
                RuntimeCheck(0x84, "extern byte buffer requires integers in 0..255");
                Emit(0x41, 0x88, 0x01); // mov [r9],al
            }
            else
            {
                Emit(0x41, 0x0F, 0xB6, 0x01); // movzx eax,byte [r9]
                EaxToNumber();
                Emit(0xF2, 0x0F, 0x11, 0x02); // movsd [rdx],xmm0
                Emit(0x48, 0xC7, 0x42, 0x08); Int32(1); // numeric tag
            }
            Emit(0x48, 0x83, 0xC2, packedByte ? (byte)1 : (byte)16);
            Emit(0x49, 0xFF, 0xC1); // inc r9
            Emit(0x49, 0xFF, 0xC8); // dec r8
            Jump(loop);
            Mark(done);
        }

        // Use the process's default Windows thread pool. The work object is
        // scoped to this invocation; the OS owns and can reuse worker threads.
        private void CreateParallelWork(Label thunk, ForeignSignature create, int context, int work)
        {
            Emit(0x48, 0x8D, 0x0D); BranchReference(thunk); // lea rcx,[rip+callback]
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(context); // lea rdx,[rsp+context]
            Emit(0x45, 0x31, 0xC0); // xor r8d,r8d (default environment)
            CallImport(create.IatOffset);
            Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x85, "parallel: CreateThreadpoolWork failed");
            RaxToValue(); StoreSlot(work); // preserve raw pointer bits, not a numeric handle
        }

        private void SubmitParallelWork(ForeignSignature submit, int work)
        {
            LoadPointerRcx(work); CallImport(submit.IatOffset);
        }

        private void JoinParallelWork(ForeignSignature wait, ForeignSignature close, int work)
        {
            LoadPointerRcx(work); Emit(0x31, 0xD2); // FALSE: never cancel queued work
            CallImport(wait.IatOffset); // void return; do not inspect EAX
            LoadPointerRcx(work); CallImport(close.IatOffset); // void return
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(work); Int32(0);
        }

        // One numeric-only worker runs in the OS pool, the other on the
        // original thread. Context stays alive until all callbacks finish.
        public void ParallelPair(Label thunk, Label target, ForeignSignature create, ForeignSignature submit,
            ForeignSignature wait, ForeignSignature close, int firstInput, int secondInput, int secondResult)
        {
            int work = NewSlot();
            CreateParallelWork(thunk, create, firstInput, work);
            SubmitParallelWork(submit, work);
            Call(target, secondInput); StoreSlot(secondResult);
            JoinParallelWork(wait, close, work);
        }

        // VOID CALLBACK worker(PTP_CALLBACK_INSTANCE, void* context, PTP_WORK).
        // No root registration, shared heap, CRT or interpreter state.
        public void EmitParallelWorker(Label thunk, Label target)
        {
            Mark(thunk); BeginFrame(false);
            int context = NewSlot();
            Emit(0x48, 0x89, 0xD1); // mov rcx,rdx: private STL ABI argument pointer
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(context);
            CallRaw(target);
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(context);
            Emit(0xF2, 0x0F, 0x11, 0x40, 0x08); // movsd [rax+8],xmm0
            EndFrame(false);
        }

        // XMM0 contains the requested logical worker count. Reject fractions,
        // NaN, infinity and out-of-range counts before creating any work.
        public int CheckParallelMapWorkers()
        {
            const string error = "parallelMap: worker count must be an integer from 1 to 8";
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax,xmm0
            Emit(0x83, 0xF8, 0x01); RuntimeCheck(0x83, error); // unsigned >= 1
            Emit(0x83, 0xF8, 0x08); RuntimeCheck(0x86, error); // unsigned <= 8
            Emit(0xF2, 0x0F, 0x2A, 0xC8); // cvtsi2sd xmm1,eax
            Emit(0x66, 0x0F, 0x2E, 0xC1); RuntimeCheck(0x84, error); // exact integer
            int slot = NewSlot(); RaxToValue(); StoreSlot(slot);
            return slot; // raw unsigned integer, not an STL double
        }

        private void SkipInactiveStripe(int count, int index, Label skip)
        {
            Emit(0x48, 0x83, 0xBC, 0x24); Int32(count); Emit((byte)index);
            JumpCondition(0x86, skip); // cmp qword [rsp+count],index; jbe
        }

        // Validate the entire input on the owner thread before publishing any
        // context. No GC, allocation or STL state changes while workers run.
        // Each context holds [input pointer, output pointer, index, stride].
        public void ParallelMap(Label thunk, ForeignSignature create, ForeignSignature submit,
            ForeignSignature wait, ForeignSignature close, int input, int output, int count, int maxWorkers)
        {
            var validate = new Label(); var done = new Label();
            LoadPointerRdx(input);
            Emit(0x48, 0x8B, 0x0A); // mov rcx,[rdx] (length)
            Emit(0x48, 0x85, 0xC9); JumpCondition(0x84, done); // empty array
            // Effective count = min(requested count, array length).
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(count); // mov rax,[rsp+count]
            Emit(0x48, 0x39, 0xC1); // cmp rcx,rax
            Emit(0x48, 0x0F, 0x42, 0xC1); // cmovb rax,rcx
            Emit(0x48, 0x89, 0x84, 0x24); Int32(count);
            Emit(0x48, 0x8D, 0x42, 0x08); // lea rax,[rdx+8]
            Mark(validate);
            Emit(0x48, 0x83, 0x78, 0x08, 0x01); // cmp qword [rax+8],1
            RuntimeCheck(0x84, "parallelMap: input must contain only initialized numbers");
            Emit(0x48, 0x83, 0xC0, 0x10); // add rax,16
            Emit(0x48, 0xFF, 0xC9); JumpCondition(0x85, validate); // dec rcx; jnz

            var contexts = new int[maxWorkers];
            var works = new int[maxWorkers];
            for (int i = 0; i < maxWorkers; i++)
            {
                contexts[i] = NewSlot(); int outSlot = NewSlot();
                int index = NewSlot(); int stride = NewSlot();
                if (i != 0) works[i] = NewSlot();
                var skip = new Label();
                SkipInactiveStripe(count, i, skip);
                LoadSlot(input); StoreSlot(contexts[i]);
                LoadSlot(output); StoreSlot(outSlot);
                Emit(0x48, 0xC7, 0x84, 0x24); Int32(index); Int32(i);
                LoadSlot(count); StoreSlot(stride);
                Mark(skip);
            }
            // Allocate all active work objects before scheduling callbacks.
            for (int i = 1; i < maxWorkers; i++)
            {
                var skip = new Label(); SkipInactiveStripe(count, i, skip);
                CreateParallelWork(thunk, create, contexts[i], works[i]);
                Mark(skip);
            }
            for (int i = 1; i < maxWorkers; i++)
            {
                var skip = new Label(); SkipInactiveStripe(count, i, skip);
                SubmitParallelWork(submit, works[i]);
                Mark(skip);
            }
            // Owner executes stripe zero using the same callback ABI, with
            // unused instance/work arguments null and context in RDX.
            Emit(0x31, 0xC9); // xor ecx,ecx
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(contexts[0]);
            Emit(0x45, 0x31, 0xC0); // xor r8d,r8d
            CallRaw(thunk);
            for (int i = 1; i < maxWorkers; i++)
            {
                var skip = new Label(); SkipInactiveStripe(count, i, skip);
                JoinParallelWork(wait, close, works[i]);
                Mark(skip);
            }
            Mark(done);
        }

        // VOID CALLBACK thunk(instance, context, work). Only volatile registers; the context
        // stays in the owner's frame until join. The worker calls the same
        // checked numeric specialization as parallelPair with no root frames.
        public void EmitParallelMapWorker(Label thunk, Label target)
        {
            Mark(thunk); BeginFrame(false);
            int context = NewSlot();
            Emit(0x48, 0x89, 0x94, 0x24); Int32(context); // save RDX (callback context)
            var loop = new Label(); var end = new Label();
            Mark(loop);
            LoadPointerRcx(context);
            Emit(0x48, 0x8B, 0x01); // rax=input
            Emit(0x48, 0x8B, 0x51, 0x10); // rdx=index
            Emit(0x48, 0x3B, 0x10); JumpCondition(0x83, end); // cmp rdx,[rax]; jae
            Emit(0x48, 0xC1, 0xE2, 0x04); // shl rdx,4
            Emit(0x48, 0x8D, 0x4C, 0x10, 0x08); // lea rcx,[rax+rdx+8]
            CallRaw(target); // XMM0 = f(input[index])
            LoadPointerRcx(context);
            Emit(0x48, 0x8B, 0x41, 0x08); // rax=output
            Emit(0x48, 0x8B, 0x51, 0x10); // rdx=index
            Emit(0x48, 0xC1, 0xE2, 0x04);
            Emit(0x48, 0x8D, 0x44, 0x10, 0x08); // lea rax,[rax+rdx+8]
            Emit(0xF2, 0x0F, 0x11, 0x00); // movsd [rax],xmm0
            Emit(0x48, 0xC7, 0x40, 0x08); Int32(1); // numeric tag
            Emit(0x48, 0x8B, 0x51, 0x18); // rdx=stride
            Emit(0x48, 0x01, 0x51, 0x10); // add [rcx+16],rdx
            Jump(loop);
            Mark(end); EndFrame(false);
        }

        // The pointer is RIP-relative, so ASLR does not require a relocation.
        public int PrepareEnumCallback(Label thunk)
        {
            Emit(0x48, 0x8D, 0x05); BranchReference(thunk); // lea rax,[rip+rel32]
            RaxToValue();
            int slot = NewSlot(); StoreSlot(slot); return slot;
        }

        // WNDENUMPROC: BOOL CALLBACK(HWND, LPARAM). Both arguments are
        // restricted to nonnegative exact STL numbers. The private STL ABI
        // takes an RCX pointer to consecutive binary64 words and returns XMM0.
        public void EmitEnumCallback(Label thunk, Label target)
        {
            Mark(thunk);
            BeginFrame(false); // no references in adapter slots; callee registers its own roots
            int first = NewSlot(); int second = NewSlot();
            Emit(0x48, 0x89, 0xC8); // mov rax,rcx
            CheckForeignExactInteger(ForeignKind.Handle, "callback argument out of exact range");
            RaxToNumber(); StoreSlot(first);
            Emit(0x48, 0x89, 0xD0); // mov rax,rdx (success path above preserves RDX)
            CheckForeignExactInteger(ForeignKind.Handle, "callback argument out of exact range");
            RaxToNumber(); StoreSlot(second);
            Call(target, first);
            TruthToEax(); // map STL truth to Win32 BOOL, including NaN
            EndFrame(false); // roots=false preserves EAX
        }

        // DLGPROC: INT_PTR CALLBACK(HWND, UINT, WPARAM, LPARAM). The modal
        // dialog owns the message loop and does not retain the callback after
        // DialogBoxIndirectParamW returns. Unknown messages go to DefDlgProc.
        public void EmitDialogCallback(Label thunk, Label target)
        {
            Mark(thunk);
            BeginFrame(false);
            int hwnd = NewSlot(); int message = NewSlot(); int w = NewSlot(); int l = NewSlot();
            var invoke = new Label(); var close = new Label(); var command = new Label();
            var accepted = new Label(); var done = new Label();
            Emit(0x81, 0xFA); Int32(0x110); JumpCondition(0x84, accepted); // WM_INITDIALOG
            Emit(0x81, 0xFA); Int32(0x111); JumpCondition(0x84, accepted); // WM_COMMAND
            Emit(0x83, 0xFA, 0x10); JumpCondition(0x84, accepted); // WM_CLOSE
            Emit(0x31, 0xC0); Jump(done); // FALSE: default dialog processing
            Mark(accepted);
            Emit(0x48, 0x89, 0xC8); // mov rax,rcx
            CheckForeignExactInteger(ForeignKind.Handle, "dialog callback argument out of exact range");
            RaxToNumber(); StoreSlot(hwnd);
            Emit(0x89, 0xD0); RaxToNumber(); StoreSlot(message); // zero-extend UINT
            Emit(0x83, 0xFA, 0x10); JumpCondition(0x84, close);
            Emit(0x81, 0xFA); Int32(0x111); JumpCondition(0x84, command);
            Emit(0x4C, 0x89, 0xC0); // WM_INITDIALOG: mov rax,r8 (focus HWND)
            CheckForeignExactInteger(ForeignKind.Handle, "dialog callback argument out of exact range");
            RaxToNumber(); StoreSlot(w);
            var readL = new Label(); Jump(readL);
            Mark(command);
            Emit(0x44, 0x89, 0xC0); RaxToNumber(); StoreSlot(w); // WM_COMMAND: low DWORD only
            Mark(readL);
            Emit(0x4C, 0x89, 0xC8); // mov rax,r9 (context or control HWND)
            CheckForeignExactInteger(ForeignKind.Handle, "dialog callback argument out of exact range");
            RaxToNumber(); StoreSlot(l); Jump(invoke);
            Mark(close);
            LoadNumber(0); StoreSlot(w); StoreSlot(l);
            Mark(invoke);
            Call(target, hwnd);
            TruthToEax(); // TRUE/FALSE as pointer-sized result, EAX zero-extends RAX
            Mark(done);
            EndFrame(false);
        }

        // WNDCLASSW (Windows x64): 72 bytes, all fields initialized. The name
        // and WndProc are PE-image addresses and survive any GC collection.
        private readonly Dictionary<Label, int> windowThreads = new Dictionary<Label, int>();

        private int WindowThreadSlot(Label thunk)
        {
            int offset;
            if (!windowThreads.TryGetValue(thunk, out offset))
            {
                offset = ReserveData(new byte[8], 8);
                windowThreads.Add(thunk, offset);
            }
            return offset;
        }

        public int PrepareWindowClass(string name, Label thunk, ForeignSignature module)
        {
            int first = NewSlot();
            for (int i = 1; i < 9; i++) NewSlot();
            for (int i = 0; i < 9; i++)
            {
                Emit(0x48, 0xC7, 0x84, 0x24); Int32(first + i * 8); Int32(0);
            }
            Emit(0x48, 0x8D, 0x05); BranchReference(thunk);
            RaxToValue(); StoreSlot(first + 8); // lpfnWndProc
            Emit(0x31, 0xC9); CallImport(module.IatOffset); // GetModuleHandleW(NULL)
            CheckRaxNonzero("cannot get window module");
            RaxToValue(); StoreSlot(first + 24); // hInstance
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(first + 48); Int32(6); // COLOR_WINDOW + 1
            int className = ReserveData(Encoding.Unicode.GetBytes("STL_" + name + "\0"), 2);
            Emit(0x48, 0x8D, 0x05); DataReference(className);
            RaxToValue(); StoreSlot(first + 64);
            CallImport(PeWriter.GetCurrentThreadIdIat);
            Emit(0x89, 0x05); DataReference(WindowThreadSlot(thunk)); // owner thread ID
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(first); // address of WNDCLASSW
            RaxToValue(); int pointer = NewSlot(); StoreSlot(pointer); return pointer;
        }

        // WNDPROC: selected numeric messages only. Return 1 from STL to
        // consume a message (LRESULT=0), 0 for DefWindowProcW. The raw
        // arguments are saved before any conversion or call. Other threads
        // bypass STL entirely because its collector is not thread-safe.
        public void EmitWindowCallback(Label thunk, Label target, ForeignSignature defaultProc)
        {
            Mark(thunk);
            BeginFrame(false);
            int rawH = NewSlot(), rawM = NewSlot(), rawW = NewSlot(), rawL = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(rawH);
            Emit(0x89, 0xD0); Emit(0x48, 0x89, 0x84, 0x24); Int32(rawM);
            Emit(0x4C, 0x89, 0x84, 0x24); Int32(rawW);
            Emit(0x4C, 0x89, 0x8C, 0x24); Int32(rawL);
            int hwnd = NewSlot(), message = NewSlot(), w = NewSlot(), l = NewSlot();
            var fallback = new Label(); var selected = new Label(); var noData = new Label();
            var command = new Label(); var timer = new Label(); var invoke = new Label(); var done = new Label();
            CallImport(PeWriter.GetCurrentThreadIdIat);
            Emit(0x3B, 0x05); DataReference(WindowThreadSlot(thunk)); JumpCondition(0x85, fallback);
            LoadPointerRdx(rawM);
            // WM_PAINT has no payload. Do not expose WM_NCCREATE/CREATE or pointer-bearing messages.
            foreach (int id in new[] { 2, 0x0F, 0x10, 0x100, 0x101, 0x111, 0x113, 0x200, 0x201, 0x202, 0x8001 })
            {
                Emit(0x81, 0xFA); Int32(id); JumpCondition(0x84, selected);
            }
            Jump(fallback);
            Mark(selected);
            LoadSlot(rawH); Emit(0x66, 0x48, 0x0F, 0x7E, 0xC0); // raw HWND bits
            CheckForeignExactInteger(ForeignKind.Handle, "window callback argument out of exact range");
            RaxToNumber(); StoreSlot(hwnd);
            LoadPointerRdx(rawM); Emit(0x89, 0xD0); RaxToNumber(); StoreSlot(message);
            Emit(0x83, 0xFA, 0x02); JumpCondition(0x84, noData);
            Emit(0x83, 0xFA, 0x10); JumpCondition(0x84, noData);
            Emit(0x83, 0xFA, 0x0F); JumpCondition(0x84, noData);
            Emit(0x81, 0xFA); Int32(0x111); JumpCondition(0x84, command);
            Emit(0x81, 0xFA); Int32(0x113); JumpCondition(0x84, timer);
            // Keyboard/mouse/application messages: expose only the low DWORDs.
            Emit(0x8B, 0x84, 0x24); Int32(rawW); RaxToNumber(); StoreSlot(w);
            Emit(0x8B, 0x84, 0x24); Int32(rawL); RaxToNumber(); StoreSlot(l); Jump(invoke);
            Mark(command);
            Emit(0x8B, 0x84, 0x24); Int32(rawW); RaxToNumber(); StoreSlot(w);
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(rawL);
            CheckForeignExactInteger(ForeignKind.Handle, "window command control handle out of exact range");
            RaxToNumber(); StoreSlot(l); Jump(invoke);
            Mark(timer);
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(rawW);
            CheckForeignExactInteger(ForeignKind.Handle, "window timer ID out of exact range");
            RaxToNumber(); StoreSlot(w); LoadNumber(0); StoreSlot(l); Jump(invoke);
            Mark(noData); LoadNumber(0); StoreSlot(w); StoreSlot(l);
            Mark(invoke);
            Call(target, hwnd);
            JumpIfFalse(fallback);
            Emit(0x31, 0xC0); Jump(done); // handled, LRESULT=0
            Mark(fallback);
            LoadPointerRcx(rawH); LoadPointerRdx(rawM); LoadR8(rawW); LoadR9(rawL);
            CallImport(defaultProc.IatOffset); // preserve complete LRESULT, not a double
            Mark(done); EndFrame(false);
        }

        public void ForeignCall(ForeignSignature signature, int[] slots, bool discardResult = false)
        {
            // Win64 uses positional registers for the first four arguments.
            // Stack arguments 5..12 use the reserved outgoing area [rsp+32..88].
            // Copy them before loading any volatile argument registers.
            for (int i = 4; i < slots.Length; i++)
            {
                Emit(0x48, 0x8B, 0x84, 0x24); Int32(slots[i]); // mov rax,[rsp+slot]
                Emit(0x48, 0x89, 0x84, 0x24); Int32(i * 8); // mov [rsp+8*i],rax
            }
            for (int i = 0; i < Math.Min(4, slots.Length); i++)
            {
                if (signature.Parameters[i] == ForeignKind.F64 || signature.Parameters[i] == ForeignKind.F32 ||
                    signature.Parameters[i] == ForeignKind.TypedFloat64 || signature.Parameters[i] == ForeignKind.TypedFloat32)
                {
                    Emit(signature.Parameters[i] == ForeignKind.F32 || signature.Parameters[i] == ForeignKind.TypedFloat32 ? (byte)0xF3 : (byte)0xF2,
                        0x0F, 0x10, (byte)(0x84 + i * 8), 0x24); Int32(slots[i]);
                }
                else
                {
                    switch (i)
                    {
                        case 0: LoadPointerRcx(slots[i]); break;
                        case 1: LoadPointerRdx(slots[i]); break;
                        case 2: LoadR8(slots[i]); break;
                        case 3: LoadR9(slots[i]); break;
                    }
                }
            }
            CallImport(signature.IatOffset);
            if (discardResult)
            {
                // The external call already happened; the caller can still copy back buffers.
                LoadNumber(0);
                return;
            }
            switch (signature.Result)
            {
                // Win64 leaves unused return-register bits undefined. Normalize narrow integer returns.
                case ForeignKind.TypedInt8: Emit(0x48, 0x0F, 0xBE, 0xC0); RaxToValue(); break;
                case ForeignKind.TypedUInt8: Emit(0x0F, 0xB6, 0xC0); RaxToValue(); break;
                case ForeignKind.TypedInt16: Emit(0x48, 0x0F, 0xBF, 0xC0); RaxToValue(); break;
                case ForeignKind.TypedUInt16: Emit(0x0F, 0xB7, 0xC0); RaxToValue(); break;
                case ForeignKind.TypedInt32: Emit(0x48, 0x63, 0xC0); RaxToValue(); break;
                case ForeignKind.TypedUInt32: Emit(0x89, 0xC0); RaxToValue(); break;
                case ForeignKind.TypedInt64: case ForeignKind.TypedUInt64: RaxToValue(); break;
                case ForeignKind.TypedFloat32:
                    Emit(0xF3, 0x0F, 0x5A, 0xC0); // cvtss2sd
                    CheckSizedFloat(32, false, "extern " + signature.Alias + " result"); break;
                case ForeignKind.TypedFloat64:
                    CheckSizedFloat(64, false, "extern " + signature.Alias + " result"); break;
                case ForeignKind.I32: Emit(0x48, 0x63, 0xC0); RaxToNumber(); break; // movsxd rax,eax
                case ForeignKind.U32:
                    if (signature.Parameters.Length == 1 && signature.Parameters[0] == ForeignKind.WindowClass)
                        Emit(0x0F, 0xB7, 0xC0); // RegisterClassW returns ATOM (16 bits)
                    else Emit(0x89, 0xC0);
                    RaxToNumber(); break;
                case ForeignKind.Void: LoadNumber(0); break;
                case ForeignKind.F64: break;
                case ForeignKind.F32: Emit(0xF3, 0x0F, 0x5A, 0xC0); break; // cvtss2sd xmm0,xmm0
                case ForeignKind.I64: case ForeignKind.U64: case ForeignKind.Handle:
                    if (signature.IsGdiHandleResult)
                    {
                        Emit(0x89, 0xC0); // mov eax,eax: keep unsigned low 32 significant bits
                        RaxToNumber(); break;
                    }
                    CheckForeignExactInteger(signature.Result, "extern 64-bit result out of exact range: " +
                        signature.Library + "!" + signature.Export + " (" + signature.Alias + ")");
                    RaxToNumber(); break;
                default: throw new InvalidOperationException("Invalid extern return type.");
            }
        }

        public void LoadString(string value)
        {
            if (value.IndexOf('\0') >= 0)
                throw new CompilerException("Native MVP: embedded NUL in string is not supported.", 0);
            int offset = checked(PeWriter.DataSize + strings.Count);
            byte[] bytes = new UTF8Encoding(false, true).GetBytes(value);
            if (bytes.Length > 67108864)
                throw new CompilerException("Native: string literal exceeds 64 MiB.", 0);
            strings.AddRange(bytes);
            strings.Add(0);
            Emit(0x48, 0x8D, 0x05); // lea rax, [rip+disp32]
            DataReference(offset);
            Emit(0x66, 0x48, 0x0F, 0x6E, 0xC0); // movq xmm0, rax
        }

        public void LoadSlot(int offset)
        {
            if (offset < 0) { ReadPackedElement(PackedLocalAddress(offset).Tag); return; }
            Emit(0xF2, 0x0F, 0x10, 0x84, 0x24); // movsd xmm0, [rsp+disp32]
            Int32(offset);
        }

        public void StoreSlot(int offset)
        {
            if (offset < 0) { WritePackedElement(PackedLocalAddress(offset).Tag); return; }
            Emit(0xF2, 0x0F, 0x11, 0x84, 0x24); // movsd [rsp+disp32], xmm0
            Int32(offset);
        }

        private static byte ArithmeticOpcode(string operation)
        {
            switch (operation)
            {
                case "+": return 0x58;
                case "-": return 0x5C;
                case "*": return 0x59;
                case "/": return 0x5E;
                default: throw new CompilerException("Native: unsupported arithmetic operator '" + operation + "'.", 0);
            }
        }

        // Left operand is already in XMM0. Read a numeric right operand directly
        // from immutable data or its local slot; no temporary root is needed.
        public void BinaryConstant(string operation, double value)
        {
            long bits = BitConverter.DoubleToInt64Bits(value);
            int offset;
            if (!numberConstants.TryGetValue(bits, out offset))
            {
                offset = ReserveData(BitConverter.GetBytes(bits), 8);
                numberConstants.Add(bits, offset);
            }
            Emit(0xF2, 0x0F, ArithmeticOpcode(operation), 0x05); // addsd/subsd/mulsd/divsd xmm0,[rip+disp32]
            DataReference(offset);
        }

        public void BinaryRightSlot(string operation, int rightSlot)
        {
            Emit(0xF2, 0x0F, ArithmeticOpcode(operation), 0x84, 0x24); // xmm0,[rsp+disp32]
            Int32(rightSlot);
        }

        // Right operand is in XMM0; the left operand is in a stack slot.
        public void Binary(string operation, int leftSlot)
        {
            Emit(0x66, 0x0F, 0x28, 0xC8); // movapd xmm1, xmm0
            LoadSlot(leftSlot);
            switch (operation)
            {
                case "+": Emit(0xF2, 0x0F, 0x58, 0xC1); break;
                case "-": Emit(0xF2, 0x0F, 0x5C, 0xC1); break;
                case "*": Emit(0xF2, 0x0F, 0x59, 0xC1); break;
                case "/": Emit(0xF2, 0x0F, 0x5E, 0xC1); break;
                default: throw new CompilerException("Native MVP: unsupported binary operator '" + operation + "'.", 0);
            }
        }

        public void Negate()
        {
            // Flip the sign bit rather than subtracting from zero (preserves -0).
            Emit(0x48, 0xB8);
            Int64(long.MinValue);
            Emit(0x66, 0x48, 0x0F, 0x6E, 0xC8); // movq xmm1, rax
            Emit(0x66, 0x0F, 0x57, 0xC1); // xorpd xmm0, xmm1
        }

        // Array layout: uint64 length, then 16-byte cells (binary64 value,
        // uint64 type tag (0=unset, 1=number, 2=string, 3=array)). A reference is carried bitwise in XMM0.
        // The CLR's null entries are represented by a zero type tag.
        private void RuntimeCheck(byte condition, string message)
        {
            var ok = new Label();
            Emit(0x0F, condition); // jcc rel32
            BranchReference(ok);
            RuntimeFailure(message);
            Mark(ok);
        }

        public void RuntimeFailure(string message)
        {
            int offset;
            if (!runtimeMessages.TryGetValue(message, out offset))
            {
                offset = ReserveData(Encoding.UTF8.GetBytes("STL runtime error: " + message + "\0"), 1);
                runtimeMessages.Add(message, offset);
            }
            Emit(0x48, 0x8D, 0x05); DataReference(offset); RaxToValue();
            Write(true, true);
            Emit(0xB9); Int32(2); // mov ecx, 2
            Emit(0xFF, 0x15); DataReference(PeWriter.ExitIat);
            Emit(0x0F, 0x0B); // exit is noreturn
        }

        public void CheckArraySize()
        {
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax, xmm0
            Emit(0x3D); Int32(10000000);
            RuntimeCheck(0x86, "array size out of range (0..10000000)");
        }

        public void CheckPositiveArraySize()
        {
            CheckArraySize();
            Emit(0x85, 0xC0); // test eax,eax
            RuntimeCheck(0x85, "typed array dimensions must be positive");
        }

        // Packed numeric tags correspond to NativeCompiler.ValueKind order.
        // Zero width denotes a bit-packed uint1 array.
        private static int PackedWidth(int tag)
        {
            switch (tag)
            {
                case 4: return 0;
                case 5: case 6: case 13: case 14: return 1;
                case 7: case 8: case 15: case 16: return 2;
                case 9: case 10: case 17: case 18: return 4;
                case 11: case 12: case 19: case 20: return 8;
                default: throw new ArgumentOutOfRangeException(nameof(tag));
            }
        }

        public void NewArray(int packedTag = 0)
        {
            int sizeSlot = NewSlot();
            StoreSlot(sizeSlot);
            CheckArraySize();
            if (packedTag == 0)
            {
                Emit(0x48, 0xC1, 0xE0, 0x04); // shl rax,4
                Emit(0x48, 0x8D, 0x48, 0x08); // lea rcx,[rax+8]
            }
            else
            {
                int width = PackedWidth(packedTag);
                if (width == 0)
                {
                    Emit(0x48, 0x83, 0xC0, 0x07); // add rax,7
                    Emit(0x48, 0xC1, 0xE8, 0x03); // shr rax,3
                }
                else if (width != 1) Emit(0x48, 0xC1, 0xE0, (byte)(width == 2 ? 1 : width == 4 ? 2 : 3));
                Emit(0x48, 0x8D, 0x48, 0x10); // lea rcx,[rax+16]
            }
            CallRaw(heapAllocate);
            Emit(0x48, 0x85, 0xC0); // test rax, rax
            RuntimeCheck(0x85, "array allocation failed"); // jnz
            // Only legacy arrays (flag 2) contain traced references.
            Emit(0xC7, 0x40, 0xFC); Int32(packedTag == 0 ? 2 : 4);
            if (packedTag != 0) { Emit(0x48, 0xC7, 0x40, 0x08); Int32(packedTag); }
            Emit(0x48, 0x89, 0xC2); // mov rdx, rax
            LoadSlot(sizeSlot);
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax, xmm0
            Emit(0x48, 0x89, 0x02); // mov [rdx], rax
            Emit(0x66, 0x48, 0x0F, 0x6E, 0xC2); // movq xmm0, rdx
        }

        public void ArrayLength()
        {
            Emit(0x66, 0x48, 0x0F, 0x7E, 0xC2); // movq rdx, xmm0
            Emit(0x8B, 0x02); // mov eax, [rdx]
            EaxToNumber();
        }

        private void ArrayAddress(int arraySlot, int tag)
        {
            // Index in XMM0; unsigned compare rejects negative/out-of-range
            // and the conversion sentinel for NaN or excessive magnitude.
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax, xmm0
            Emit(0x48, 0x8B, 0x94, 0x24); Int32(arraySlot); // mov rdx, [rsp+slot]
            Emit(0x3B, 0x02); // cmp eax, [rdx]
            RuntimeCheck(0x82, "array index out of range"); // jb
            Emit(0x83, 0x7A, 0xFC, (byte)(tag >= 4 ? 4 : 2)); // cmp allocation flags
            RuntimeCheck(0x84, "array storage kind mismatch");
            if (tag < 4)
            {
                Emit(0x48, 0xC1, 0xE0, 0x04); // shl rax,4
                Emit(0x48, 0x8D, 0x44, 0x02, 0x08); // lea rax,[rdx+rax+8]
                return;
            }
            Emit(0x48, 0x83, 0x7A, 0x08, (byte)tag); // shared element tag
            RuntimeCheck(0x84, "packed array element type mismatch");
            int width = PackedWidth(tag);
            if (width == 0)
            {
                Emit(0x89, 0xC1); // mov ecx,eax
                Emit(0x83, 0xE1, 0x07); // and ecx,7 (bit position)
                Emit(0xC1, 0xE8, 0x03); // shr eax,3 (byte index)
            }
            int scale = width <= 1 ? 0 : width == 2 ? 1 : width == 4 ? 2 : 3;
            Emit(0x48, 0x8D, 0x44, (byte)(0x02 | (scale << 6)), 0x10); // lea rax,[rdx+rax*width+16]
        }

        // E4M3 and binary16 are stored as actual 8/16-bit encodings. The
        // expression ABI remains binary64, and values have already been rounded.
        private void UnpackSmallFloat(int bits)
        {
            int mantissa = bits == 8 ? 3 : 10;
            int bias = bits == 8 ? 7 : 15;
            var subnormal = new Label(); var done = new Label();
            if (bits == 8) Emit(0x0F, 0xB6, 0x00); else Emit(0x0F, 0xB7, 0x00);
            Emit(0x41, 0x89, 0xC3); // mov r11d,eax
            Emit(0x41, 0xC1, 0xEB, (byte)(bits - 1));
            Emit(0x49, 0xC1, 0xE3, 0x3F); // sign in r11 bit 63
            Emit(0x25); Int32((1 << (bits - 1)) - 1);
            Emit(0x3D); Int32(1 << mantissa); JumpCondition(0x82, subnormal);
            Emit(0x05); Int32((1023 - bias) << mantissa);
            Emit(0x48, 0xC1, 0xE0, (byte)(52 - mantissa)); Jump(done);
            Mark(subnormal);
            EaxToNumber(); BinaryConstant("*", bits == 8 ? 1.0 / 512.0 : 1.0 / 16777216.0);
            ValueToRax();
            Mark(done);
            Emit(0x4C, 0x09, 0xD8); // or rax,r11
            RaxToValue();
        }

        private void PackSmallFloat(int bits)
        {
            int mantissa = bits == 8 ? 3 : 10;
            int bias = bits == 8 ? 7 : 15;
            var subnormal = new Label(); var done = new Label();
            ValueToRax();
            Emit(0x49, 0x89, 0xC3); // mov r11,rax
            Emit(0x49, 0xC1, 0xEB, 0x3F);
            Emit(0x41, 0xC1, 0xE3, (byte)(bits - 1));
            Emit(0x48, 0x0F, 0xBA, 0xF0, 0x3F); // btr rax,63
            RaxToValue();
            CompareDoubleConstant(bits == 8 ? 1.0 / 64.0 : 1.0 / 16384.0);
            JumpCondition(0x82, subnormal);
            ValueToRax(); Emit(0x48, 0xC1, 0xE8, (byte)(52 - mantissa));
            Emit(0x2D); Int32((1023 - bias) << mantissa); Jump(done);
            Mark(subnormal);
            BinaryConstant("*", bits == 8 ? 512.0 : 16777216.0);
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax,xmm0 (exact)
            Mark(done);
            Emit(0x44, 0x09, 0xD8); // or eax,r11d
        }

        private void ReadPackedElement(int tag)
        {
            switch (tag)
            {
                case 4:
                    Emit(0x0F, 0xB6, 0x00, 0xD3, 0xE8, 0x83, 0xE0, 0x01); break;
                case 5: Emit(0x48, 0x0F, 0xBE, 0x00); break;
                case 6: Emit(0x0F, 0xB6, 0x00); break;
                case 7: Emit(0x48, 0x0F, 0xBF, 0x00); break;
                case 8: Emit(0x0F, 0xB7, 0x00); break;
                case 9: Emit(0x48, 0x63, 0x00); break;
                case 10: Emit(0x8B, 0x00); break;
                case 11: case 12: Emit(0x48, 0x8B, 0x00); break;
                case 13: case 14: UnpackSmallFloat(8); return;
                case 15: case 16: UnpackSmallFloat(16); return;
                case 17: case 18: Emit(0xF3, 0x0F, 0x5A, 0x00); return; // cvtss2sd
                case 19: case 20: Emit(0xF2, 0x0F, 0x10, 0x00); return;
                default: throw new ArgumentOutOfRangeException(nameof(tag));
            }
            RaxToValue();
        }

        private void WritePackedElement(int tag)
        {
            Emit(0x48, 0x89, 0xC2); // mov rdx,rax (destination)
            if (tag == 17 || tag == 18)
            {
                Emit(0xF2, 0x0F, 0x5A, 0xC0); // cvtsd2ss
                Emit(0xF3, 0x0F, 0x11, 0x02); // movss [rdx],xmm0
                return;
            }
            if (tag == 13 || tag == 14) PackSmallFloat(8);
            else if (tag == 15 || tag == 16) PackSmallFloat(16);
            else ValueToRax();
            switch (PackedWidth(tag))
            {
                case 0:
                    Emit(0x41, 0xB8); Int32(1); // mov r8d,1
                    Emit(0x41, 0xD3, 0xE0); // shl r8d,cl
                    Emit(0x44, 0x0F, 0xB6, 0x0A); // movzx r9d,byte [rdx]
                    Emit(0x41, 0xF7, 0xD0); // not r8d
                    Emit(0x45, 0x21, 0xC1); // and r9d,r8d
                    Emit(0xD3, 0xE0); // shl eax,cl
                    Emit(0x44, 0x09, 0xC8); // or eax,r9d
                    Emit(0x88, 0x02); break;
                case 1: Emit(0x88, 0x02); break;
                case 2: Emit(0x66, 0x89, 0x02); break;
                case 4: Emit(0x89, 0x02); break;
                case 8: Emit(0x48, 0x89, 0x02); break;
            }
        }

        public void ArrayGet(int arraySlot, int expectedTag = 1)
        {
            ArrayAddress(arraySlot, expectedTag);
            if (expectedTag >= 4) { ReadPackedElement(expectedTag); return; }
            Emit(0x48, 0x83, 0x78, 0x08, 0x00); // cmp qword [rax+8], 0
            RuntimeCheck(0x85, "array element is not initialized"); // jne
            Emit(0x48, 0x83, 0x78, 0x08, (byte)expectedTag);
            RuntimeCheck(0x84, "array element type mismatch");
            Emit(0xF2, 0x0F, 0x10, 0x00); // movsd xmm0, [rax]
        }

        public void ArraySet(int arraySlot, int indexSlot, int valueSlot, int tag = 1)
        {
            LoadSlot(indexSlot);
            ArrayAddress(arraySlot, tag);
            LoadSlot(valueSlot); // keep address in RAX, result in XMM0
            if (tag >= 4) { WritePackedElement(tag); return; }
            Emit(0xF2, 0x0F, 0x11, 0x00); // movsd [rax], xmm0
            Emit(0x48, 0xC7, 0x40, 0x08); Int32(tag); // mov qword [rax+8], type tag
        }

        private void JumpCondition(byte condition, Label target)
        {
            Emit(0x0F, condition);
            BranchReference(target);
        }

        private void LoadPointerRcx(int slot)
        {
            Emit(0x48, 0x8B, 0x8C, 0x24); Int32(slot); // mov rcx, [rsp+slot]
        }

        private void LoadPointerRdx(int slot)
        {
            Emit(0x48, 0x8B, 0x94, 0x24); Int32(slot); // mov rdx, [rsp+slot]
        }

        private void RaxToValue()
        {
            Emit(0x66, 0x48, 0x0F, 0x6E, 0xC0); // movq xmm0, rax
        }

        private void CallImport(int address)
        {
            Emit(0xFF, 0x15); DataReference(address);
        }

        // RCX = byte count. The tracked allocator returns a zeroed buffer.
        private void AllocateString()
        {
            CallRaw(heapAllocate);
            Emit(0x48, 0x85, 0xC0); // test rax, rax
            RuntimeCheck(0x85, "string allocation failed");
        }

        private void CallRaw(Label target)
        {
            Emit(0xE8); BranchReference(target);
        }

        private void RaxToNumber()
        {
            Emit(0xF2, 0x48, 0x0F, 0x2A, 0xC0); // cvtsi2sd xmm0, rax
        }

        public void GcLiveBytes()
        {
            Emit(0x48, 0x8B, 0x05); DataReference(PeWriter.GcLive);
            RaxToNumber();
        }

        public void GcCollect()
        {
            CallRaw(heapCollect);
            RaxToNumber();
        }

        // Header: next (8), total size (uint32), flags (uint32).
        // Flags: bit 0 = mark, bit 1 = legacy array, bit 2 = packed numeric array.
        // Strings and packed numeric arrays have no outgoing references.
        // Legacy array cells tagged string/array are traced; literal
        // strings do not appear in the allocation list. Mark to a fixed
        // point before sweeping, so unreachable cycles are reclaimed.
        public void EmitHeapRuntime()
        {
            EmitAllocator();
            EmitCollector();
            EmitUtf8Converter();
        }

        private void EmitAllocator()
        {
            Mark(heapAllocate);
            BeginFrame(false); // helper locals are not STL roots
            int size = NewSlot(); int charge = NewSlot();
            var useSize = new Label(); var allocate = new Label(); var done = new Label();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(size); // requested bytes
            Emit(0x48, 0x89, 0xC8); // mov rax, rcx
            Emit(0x48, 0x3D); Int32(131072); JumpCondition(0x83, useSize);
            Emit(0xB8); Int32(131072); // at least one collection per 64 small allocations
            Mark(useSize);
            Emit(0x48, 0x89, 0x84, 0x24); Int32(charge);
            Emit(0x48, 0x03, 0x05); DataReference(PeWriter.GcBudget);
            Emit(0x48, 0x3D); Int32(8388608); JumpCondition(0x82, allocate);
            CallRaw(heapCollect);
            Mark(allocate);
            LoadPointerRcx(size);
            Emit(0x48, 0x83, 0xC1, 0x10); // add rcx,16
            Emit(0xBA); Int32(1);
            CallImport(PeWriter.CallocIat);
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, done);
            Emit(0x48, 0x8B, 0x0D); DataReference(PeWriter.GcObjects);
            Emit(0x48, 0x89, 0x08); // [rax] = previous allocation
            LoadPointerRcx(size);
            Emit(0x48, 0x83, 0xC1, 0x10);
            Emit(0x48, 0x89, 0x48, 0x08); // [rax+8] = size + header
            Emit(0x48, 0x01, 0x0D); DataReference(PeWriter.GcLive);
            Emit(0x48, 0x89, 0x05); DataReference(PeWriter.GcObjects);
            LoadPointerRcx(charge);
            Emit(0x48, 0x01, 0x0D); DataReference(PeWriter.GcBudget);
            Emit(0x48, 0x83, 0xC0, 0x10); // return payload, not allocation header
            Mark(done);
            EndFrame(false);
        }

        private void EmitCollector()
        {
            Mark(heapCollect);
            BeginFrame(false);
            int link = NewSlot(); int changed = NewSlot();
            var pass = new Label(); var candidate = new Label(); var frame = new Label(); var scan = new Label();
            var nextFrame = new Label(); var mark = new Label(); var advance = new Label(); var passEnd = new Label();
            var heapScan = new Label(); var owner = new Label(); var cell = new Label(); var nextCell = new Label(); var nextOwner = new Label();
            var sweep = new Label(); var keep = new Label(); var done = new Label();
            // RCX = candidate header, RDX = candidate payload. No calls in mark phase.
            Mark(pass);
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(changed); Int32(0);
            Emit(0x48, 0x8B, 0x0D); DataReference(PeWriter.GcObjects);
            Mark(candidate);
            Emit(0x48, 0x85, 0xC9); JumpCondition(0x84, passEnd);
            Emit(0xF6, 0x41, 0x0C, 0x01); JumpCondition(0x85, advance); // already marked
            Emit(0x48, 0x8D, 0x51, 0x10);
            Emit(0x4C, 0x8B, 0x05); DataReference(PeWriter.GcFrames);
            Mark(frame);
            Emit(0x4D, 0x85, 0xC0); JumpCondition(0x84, heapScan);
            Emit(0x4D, 0x8D, 0x48, 0x10);
            Emit(0x4D, 0x8B, 0x50, 0x08);
            Mark(scan);
            Emit(0x4D, 0x39, 0xD1); JumpCondition(0x83, nextFrame);
            Emit(0x49, 0x39, 0x11); JumpCondition(0x84, mark);
            Emit(0x49, 0x83, 0xC1, 0x08); Jump(scan);
            Mark(nextFrame);
            Emit(0x4D, 0x8B, 0x00); Jump(frame);
            Mark(heapScan);
            Emit(0x4C, 0x8B, 0x05); DataReference(PeWriter.GcObjects);
            Mark(owner);
            Emit(0x4D, 0x85, 0xC0); JumpCondition(0x84, advance);
            Emit(0x41, 0x83, 0x78, 0x0C, 0x03); JumpCondition(0x85, nextOwner); // marked array only
            Emit(0x4D, 0x8B, 0x50, 0x10); // r10 = length
            Emit(0x4D, 0x8D, 0x48, 0x18); // r9 = first cell
            Mark(cell);
            Emit(0x4D, 0x85, 0xD2); JumpCondition(0x84, nextOwner);
            Emit(0x49, 0x83, 0x79, 0x08, 0x02); JumpCondition(0x82, nextCell); // unset/number
            Emit(0x49, 0x83, 0x79, 0x08, 0x03); JumpCondition(0x87, nextCell); // only reference tags 2 and 3
            Emit(0x49, 0x39, 0x11); JumpCondition(0x84, mark);
            Mark(nextCell);
            Emit(0x49, 0x83, 0xC1, 0x10);
            Emit(0x49, 0xFF, 0xCA); Jump(cell);
            Mark(nextOwner);
            Emit(0x4D, 0x8B, 0x00); Jump(owner);
            Mark(mark);
            Emit(0x83, 0x49, 0x0C, 0x01); // or flags, 1
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(changed); Int32(1);
            Mark(advance);
            Emit(0x48, 0x8B, 0x09); Jump(candidate);
            Mark(passEnd);
            Emit(0x48, 0x83, 0xBC, 0x24); Int32(changed); Emit(0x00);
            JumpCondition(0x85, pass);
            // Sweep only after reachability has converged.
            Emit(0x48, 0x8D, 0x05); DataReference(PeWriter.GcObjects);
            Emit(0x48, 0x89, 0x84, 0x24); Int32(link);
            Mark(sweep);
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(link);
            Emit(0x48, 0x8B, 0x08);
            Emit(0x48, 0x85, 0xC9); JumpCondition(0x84, done);
            Emit(0xF6, 0x41, 0x0C, 0x01); JumpCondition(0x85, keep);
            Emit(0x48, 0x8B, 0x11);
            Emit(0x48, 0x89, 0x10);
            Emit(0x8B, 0x51, 0x08); // size only, not flags
            Emit(0x48, 0x29, 0x15); DataReference(PeWriter.GcLive);
            CallImport(PeWriter.FreeIat); Jump(sweep);
            Mark(keep);
            Emit(0x83, 0x61, 0x0C, 0xFE); // clear mark, preserve array flag
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(link); Jump(sweep);
            Mark(done);
            Emit(0x31, 0xC0);
            Emit(0x48, 0x89, 0x05); DataReference(PeWriter.GcBudget);
            Emit(0x48, 0x8B, 0x05); DataReference(PeWriter.GcLive);
            EndFrame(false);
        }

        // Private helper: RCX=UTF-8 source, RDX=UTF-16 destination or 0,
        // R8D=destination capacity. Use a non-root frame for the fifth and
        // sixth Win64 arguments: [rsp+32] and [rsp+40] are outgoing slots.
        // No allocation or GC occurs in this helper.
        private void EmitUtf8Converter()
        {
            Mark(utf8Convert);
            BeginFrame(false);
            Emit(0x48, 0x89, 0x54, 0x24, 0x20); // dest
            Emit(0x44, 0x89, 0x44, 0x24, 0x28); // capacity
            Emit(0x49, 0x89, 0xC8); // mov r8,rcx
            Emit(0x41, 0xB9); Int32(-1); // NUL-terminated source
            Emit(0xB9); Int32(65001); // CP_UTF8
            Emit(0xBA); Int32(8); // MB_ERR_INVALID_CHARS
            CallImport(PeWriter.MultiByteToWideCharIat);
            EndFrame(false);
        }

        private void CheckEaxNonzero(string message)
        {
            Emit(0x85, 0xC0); RuntimeCheck(0x85, message);
        }

        private void CheckRaxNonzero(string message)
        {
            Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x85, message);
        }

        private void CheckEaxZero(string message)
        {
            Emit(0x85, 0xC0); RuntimeCheck(0x84, message);
        }

        private int SaveRax()
        {
            RaxToValue(); int slot = NewSlot(); StoreSlot(slot); return slot;
        }

        private void LoadR8(int slot)
        {
            Emit(0x4C, 0x8B, 0x84, 0x24); Int32(slot);
        }

        private void LoadR9(int slot)
        {
            Emit(0x4C, 0x8B, 0x8C, 0x24); Int32(slot);
        }

        private void CheckRaxEqualsSlot(int slot, string message)
        {
            Emit(0x48, 0x3B, 0x84, 0x24); Int32(slot);
            RuntimeCheck(0x84, message);
        }

        private int WidePath(int source)
        {
            // Query UTF-16 size including terminator; preserve the source
            // in its root slot across allocation of the destination.
            LoadPointerRcx(source);
            Emit(0x31, 0xD2, 0x45, 0x31, 0xC0);
            CallRaw(utf8Convert);
            CheckEaxNonzero("invalid UTF-8 file path");
            Emit(0x3D); Int32(32768); RuntimeCheck(0x86, "file path too long");
            Emit(0x89, 0xC0); // zero-extend the Win32 int result
            int count = SaveRax();
            Emit(0x8D, 0x0C, 0x00); // lea ecx,[rax+rax]
            AllocateString(); int wide = SaveRax();
            LoadPointerRcx(source); LoadPointerRdx(wide); LoadR8(count);
            CallRaw(utf8Convert); CheckEaxNonzero("file path conversion failed");
            return wide;
        }

        private void LoadWideMode(string mode)
        {
            if ((strings.Count & 1) != 0) strings.Add(0);
            int offset = checked(PeWriter.DataSize + strings.Count);
            strings.AddRange(Encoding.Unicode.GetBytes(mode + "\0"));
            Emit(0x48, 0x8D, 0x15); DataReference(offset); // lea rdx, mode
        }

        private int OpenFile(int widePath, string mode)
        {
            LoadPointerRcx(widePath); LoadWideMode(mode);
            CallImport(PeWriter.WfopenIat); CheckRaxNonzero("cannot open file");
            return SaveRax();
        }

        private void CloseFile(int file)
        {
            LoadPointerRcx(file); CallImport(PeWriter.FcloseIat);
            CheckEaxZero("file close failed");
        }

        public void FileRead(int path)
        {
            int file = OpenFile(WidePath(path), "rb");
            LoadPointerRcx(file); Emit(0x31, 0xD2, 0x41, 0xB8); Int32(2);
            CallImport(PeWriter.FseekIat); CheckEaxZero("file seek failed");
            LoadPointerRcx(file); CallImport(PeWriter.FtellIat);
            Emit(0x85, 0xC0); RuntimeCheck(0x89, "file size unavailable");
            Emit(0x3D); Int32(67108864); RuntimeCheck(0x86, "file exceeds 64 MiB");
            // ftell returns a 32-bit signed long in Windows; zero-extend.
            Emit(0x89, 0xC0); int size = SaveRax();
            LoadPointerRcx(file); Emit(0x31, 0xD2, 0x45, 0x31, 0xC0);
            CallImport(PeWriter.FseekIat); CheckEaxZero("file seek failed");
            LoadPointerRcx(size); Emit(0x48, 0xFF, 0xC1);
            AllocateString(); int buffer = SaveRax();
            LoadPointerRcx(buffer); Emit(0xBA); Int32(1);
            LoadR8(size); LoadR9(file); CallImport(PeWriter.FreadIat);
            CheckRaxEqualsSlot(size, "file read failed or file size changed");
            CloseFile(file);
            // Reject embedded NUL: native strings are NUL-terminated.
            LoadPointerRcx(buffer); CallImport(PeWriter.StrlenIat);
            CheckRaxEqualsSlot(size, "NUL in text file");
            // Strip an optional UTF-8 BOM without returning an interior
            // pointer (the GC recognizes only allocation base addresses).
            var noBom = new Label();
            LoadPointerRcx(size); Emit(0x48, 0x83, 0xF9, 0x03); JumpCondition(0x82, noBom);
            LoadPointerRcx(buffer);
            Emit(0x66, 0x81, 0x39, 0xEF, 0xBB); JumpCondition(0x85, noBom);
            Emit(0x80, 0x79, 0x02, 0xBF); JumpCondition(0x85, noBom);
            Emit(0x48, 0x8D, 0x51, 0x03); LoadR8(size);
            Emit(0x49, 0x83, 0xE8, 0x02); // len - 3 + terminator
            CallImport(PeWriter.MemmoveIat);
            Mark(noBom);
            LoadPointerRcx(buffer); Emit(0x31, 0xD2, 0x45, 0x31, 0xC0);
            CallRaw(utf8Convert); CheckEaxNonzero("text file is not valid UTF-8");
            LoadSlot(buffer);
        }

        public void FileWrite(int path, int text, bool append)
        {
            int file = OpenFile(WidePath(path), append ? "ab" : "wb");
            if (text >= 0)
            {
                LoadPointerRcx(text); CallImport(PeWriter.StrlenIat);
                int count = SaveRax();
                LoadPointerRcx(text); Emit(0xBA); Int32(1);
                LoadR8(count); LoadR9(file); CallImport(PeWriter.FwriteIat);
                CheckRaxEqualsSlot(count, "file write failed");
            }
            CloseFile(file); LoadNumber(0);
        }

        public void FileExists(int path)
        {
            LoadPointerRcx(WidePath(path)); CallImport(PeWriter.GetFileAttributesWIat);
            // INVALID_FILE_ATTRIBUTES and directories are not files.
            var missing = new Label(); var done = new Label();
            Emit(0x83, 0xF8, 0xFF); JumpCondition(0x84, missing);
            Emit(0xA9); Int32(16); JumpCondition(0x85, missing);
            Emit(0xB8); Int32(1); Jump(done);
            Mark(missing); Emit(0x31, 0xC0); Mark(done); EaxToNumber();
        }

        public void FileTransfer(int source, int destination, bool copy)
        {
            int from = WidePath(source); int to = WidePath(destination);
            LoadPointerRcx(from); LoadPointerRdx(to);
            if (copy)
            {
                Emit(0x41, 0xB8); Int32(1); // bFailIfExists
                CallImport(PeWriter.CopyFileWIat);
            }
            else CallImport(PeWriter.MoveFileWIat);
            CheckEaxNonzero(copy ? "file copy failed" : "file move failed");
            LoadNumber(0);
        }

        public void FileDelete(int path)
        {
            LoadPointerRcx(WidePath(path)); CallImport(PeWriter.DeleteFileWIat);
            var done = new Label(); Emit(0x85, 0xC0); JumpCondition(0x85, done);
            CallImport(PeWriter.GetLastErrorIat);
            Emit(0x83, 0xF8, 0x02); RuntimeCheck(0x84, "file delete failed");
            Mark(done); LoadNumber(0);
        }

        // Exact Windows x64 signatures for the small supported WinAPI surface.
        // Unsigned DWORD results are zero-extended before conversion to double.
        public void Kernel32(string name)
        {
            switch (name)
            {
                case "GetTickCount64":
                    CallImport(PeWriter.GetTickCount64Iat);
                    // Practical uptime is far below INT64_MAX milliseconds.
                    RaxToNumber();
                    break;
                case "GetCurrentProcessId":
                case "GetCurrentThreadId":
                    CallImport(name == "GetCurrentProcessId" ? PeWriter.GetCurrentProcessIdIat : PeWriter.GetCurrentThreadIdIat);
                    Emit(0x89, 0xC0); // mov eax,eax: zero-extend DWORD to RAX
                    RaxToNumber();
                    break;
                case "Sleep":
                    Emit(0xF2, 0x0F, 0x2C, 0xC8); // cvttsd2si ecx,xmm0
                    Emit(0x81, 0xF9); Int32(60000);
                    RuntimeCheck(0x86, "Sleep duration out of range (0..60000 ms)");
                    CallImport(PeWriter.SleepIat);
                    LoadNumber(0);
                    break;
                default: throw new CompilerException("Native: unsupported kernel32 function '" + name + "'.", 0);
            }
        }

        public void Bitwise(string operation, int leftSlot)
        {
            // C# DoubleValue.ToInt truncates to int32; x86 CVTTSD2SI
            // yields INT_MIN for NaN and out-of-range input on this target.
            Emit(0xF2, 0x0F, 0x2C, 0xC8); // cvttsd2si ecx,xmm0
            LoadSlot(leftSlot);
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax,xmm0
            switch (operation)
            {
                case "&": Emit(0x21, 0xC8); break;
                case "|": Emit(0x09, 0xC8); break;
                case "^": Emit(0x31, 0xC8); break;
                case "<<": Emit(0xD3, 0xE0); break;
                case ">>": Emit(0xD3, 0xF8); break;
                default: throw new ArgumentException("Unknown bitwise operation.");
            }
            EaxToNumber();
        }

        public void BitwiseNot()
        {
            Emit(0xF2, 0x0F, 0x2C, 0xC0, 0xF7, 0xD0);
            EaxToNumber();
        }

        public void MathUnary(string name)
        {
            // Win64 scalar-double argument and result are both XMM0.
            switch (name)
            {
                case "sin": CallImport(PeWriter.SinIat); break;
                case "cos": CallImport(PeWriter.CosIat); break;
                case "tan": CallImport(PeWriter.TanIat); break;
                default: throw new ArgumentException("Unknown math function.");
            }
        }

        public void StringToNumber()
        {
            int text = NewSlot(); StoreSlot(text);
            int endPointer = NewSlot();
            // Restrict strtod to ASCII decimal syntax (no hex, NaN or inf).
            // Its own parser validates signs, exponent and decimal point.
            var scan = new Label(); var next = new Label(); var parse = new Label();
            LoadPointerRcx(text);
            Mark(scan);
            Emit(0x0F, 0xB6, 0x01); // movzx eax, byte [rcx]
            Emit(0x85, 0xC0); JumpCondition(0x84, parse);
            Emit(0x83, 0xF8, 0x30); var notDigit = new Label(); JumpCondition(0x82, notDigit);
            Emit(0x83, 0xF8, 0x39); JumpCondition(0x86, next);
            Mark(notDigit);
            foreach (byte allowed in new byte[] { 43, 45, 46, 69, 101, 32, 9, 10, 11, 12, 13 })
            {
                Emit(0x83, 0xF8, allowed); JumpCondition(0x84, next);
            }
            // No allowed character matched; force the error path (ZF=1).
            Emit(0x31, 0xC0); RuntimeCheck(0x85, "invalid numeric string");
            Mark(next);
            Emit(0x48, 0xFF, 0xC1); Jump(scan);
            Mark(parse);
            LoadPointerRcx(text);
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(endPointer); // lea rdx,[rsp+end]
            CallImport(PeWriter.StrtodIat);
            LoadPointerRcx(endPointer);
            Emit(0x48, 0x3B, 0x8C, 0x24); Int32(text);
            RuntimeCheck(0x85, "invalid numeric string");
            // Only trailing ASCII whitespace is permitted. Keep XMM0 intact.
            var tail = new Label(); var skip = new Label(); var done = new Label();
            Mark(tail);
            Emit(0x0F, 0xB6, 0x01); Emit(0x85, 0xC0); JumpCondition(0x84, done);
            foreach (byte space in new byte[] { 32, 9, 10, 11, 12, 13 })
            {
                Emit(0x83, 0xF8, space); JumpCondition(0x84, skip);
            }
            Emit(0x31, 0xC0); RuntimeCheck(0x85, "invalid numeric string");
            Mark(skip); Emit(0x48, 0xFF, 0xC1); Jump(tail);
            Mark(done);
            // .NET Framework rejects decimal overflow. Underflow to zero is OK.
            Emit(0x66, 0x48, 0x0F, 0x7E, 0xC0); // movq rax,xmm0
            Emit(0x48, 0xC1, 0xE8, 0x34); // shr rax,52
            Emit(0x25); Int32(0x7FF);
            Emit(0x3D); Int32(0x7FF); RuntimeCheck(0x85, "numeric string overflow");
        }

        public void ReadLine()
        {
            // getchar is a CRT text-mode byte reader. Flush pending prompts.
            Emit(0x31, 0xC9); CallImport(PeWriter.FflushIat);
            Emit(0xB9); Int32(65536); AllocateString();
            RaxToValue(); int buffer = NewSlot(); StoreSlot(buffer);
            int count = NewSlot();
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(count); Int32(0);
            var loop = new Label(); var eof = new Label(); var done = new Label();
            Mark(loop);
            CallImport(PeWriter.GetcharIat);
            Emit(0x83, 0xF8, 0xFF); JumpCondition(0x84, eof);
            Emit(0x83, 0xF8, 0x0A); JumpCondition(0x84, done);
            Emit(0x85, 0xC0); RuntimeCheck(0x85, "NUL in console input");
            Emit(0x48, 0x8B, 0x94, 0x24); Int32(count);
            Emit(0x48, 0x81, 0xFA); Int32(65535); RuntimeCheck(0x82, "input line exceeds 65535 bytes");
            LoadPointerRcx(buffer);
            Emit(0x88, 0x04, 0x11); // mov [rcx+rdx],al
            Emit(0x48, 0xFF, 0x84, 0x24); Int32(count); Jump(loop);
            Mark(eof);
            Emit(0x48, 0x83, 0xBC, 0x24); Int32(count); Emit(0);
            RuntimeCheck(0x85, "end of console input");
            Mark(done);
            // Buffer was zeroed, so a terminator is always available.
            LoadSlot(buffer);
        }

        public void NumberToString()
        {
            int number = NewSlot();
            StoreSlot(number);
            Emit(0xB9); Int32(64); // mov ecx, 64
            AllocateString();
            RaxToValue();
            int buffer = NewSlot();
            StoreSlot(buffer);
            LoadPointerRcx(buffer);
            Emit(0x48, 0x8D, 0x15); DataReference(PeWriter.Format); // lea rdx, format
            LoadSlot(number);
            Emit(0x66, 0x0F, 0x28, 0xD0); // movapd xmm2, xmm0
            Emit(0x66, 0x49, 0x0F, 0x7E, 0xC0); // movq r8, xmm0 (Win64 varargs)
            CallImport(PeWriter.SprintfIat);
            LoadSlot(buffer);
        }

        public void StringConcat(int left, int right)
        {
            int leftLength = NewSlot();
            int rightLength = NewSlot();
            int destination = NewSlot();
            LoadPointerRcx(left);
            CallImport(PeWriter.StrlenIat);
            RaxToValue(); StoreSlot(leftLength);
            LoadPointerRcx(right);
            CallImport(PeWriter.StrlenIat);
            RaxToValue(); StoreSlot(rightLength);
            Emit(0x48, 0x03, 0x84, 0x24); Int32(leftLength); // add rax, [rsp+leftLength]
            RuntimeCheck(0x83, "string size overflow"); // jnc
            Emit(0x48, 0x3D); Int32(67108864); // cmp rax, 64 MiB
            RuntimeCheck(0x86, "string exceeds 64 MiB");
            Emit(0x48, 0x8D, 0x48, 0x01); // lea rcx, [rax+1]
            AllocateString();
            RaxToValue(); StoreSlot(destination);
            LoadPointerRcx(destination); LoadPointerRdx(left);
            Emit(0x4C, 0x8B, 0x84, 0x24); Int32(leftLength); // mov r8, [rsp+leftLength]
            CallImport(PeWriter.MemcpyIat);
            LoadPointerRcx(destination);
            Emit(0x48, 0x03, 0x8C, 0x24); Int32(leftLength); // add rcx, [rsp+leftLength]
            LoadPointerRdx(right);
            Emit(0x4C, 0x8B, 0x84, 0x24); Int32(rightLength);
            CallImport(PeWriter.MemcpyIat);
            LoadSlot(destination);
        }

        public void StringCompare(ConditionalExpression.Operator operation, int left, int right)
        {
            LoadPointerRcx(left); LoadPointerRdx(right);
            CallImport(PeWriter.StrcmpIat);
            Emit(0x85, 0xC0); // test eax, eax
            switch (operation)
            {
                case ConditionalExpression.Operator.Equals: Emit(0x0F, 0x94, 0xC0); break;
                case ConditionalExpression.Operator.NotEquals: Emit(0x0F, 0x95, 0xC0); break;
                case ConditionalExpression.Operator.LT: Emit(0x0F, 0x9C, 0xC0); break;
                case ConditionalExpression.Operator.LTEQ: Emit(0x0F, 0x9E, 0xC0); break;
                case ConditionalExpression.Operator.GT: Emit(0x0F, 0x9F, 0xC0); break;
                case ConditionalExpression.Operator.GTEQ: Emit(0x0F, 0x9D, 0xC0); break;
                default: throw new CompilerException("Native: unsupported string comparison.", 0);
            }
            Emit(0x0F, 0xB6, 0xC0);
            EaxToNumber();
        }

        // Count UTF-16 code units, as StringValue.Length does. All strings
        // originate from validated UTF-8 literals, formatting or concatenation.
        public void StringLength()
        {
            var loop = new Label(); var next = new Label(); var done = new Label();
            Emit(0x66, 0x48, 0x0F, 0x7E, 0xC2); // movq rdx, xmm0
            Emit(0x31, 0xC0); // xor eax, eax
            Mark(loop);
            Emit(0x0F, 0xB6, 0x0A); // movzx ecx, byte [rdx]
            Emit(0x85, 0xC9); JumpCondition(0x84, done);
            Emit(0x48, 0xFF, 0xC2); // inc rdx
            Emit(0x80, 0xF9, 0x80); JumpCondition(0x82, next); // ascii
            Emit(0x80, 0xF9, 0xC0); JumpCondition(0x82, loop); // continuation
            Emit(0x80, 0xF9, 0xF0); JumpCondition(0x82, next); // BMP lead
            Emit(0xFF, 0xC0); // supplementary: extra UTF-16 unit
            Mark(next); Emit(0xFF, 0xC0); Jump(loop);
            Mark(done); EaxToNumber();
        }

        // UTF-16 index semantics for BMP characters. A surrogate half has
        // no valid UTF-8 representation; reject selecting one explicitly.
        public void StringIndex(int textSlot)
        {
            int pointer = NewSlot(); int count = NewSlot(); int buffer = NewSlot();
            var loop = new Label(); var one = new Label(); var two = new Label();
            var three = new Label(); var width = new Label(); var found = new Label();
            var supplementary = new Label();
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax, xmm0
            Emit(0x85, 0xC0); RuntimeCheck(0x89, "string index out of range"); // jns
            LoadPointerRdx(textSlot);
            Mark(loop);
            Emit(0x0F, 0xB6, 0x0A); // movzx ecx, byte [rdx]
            Emit(0x85, 0xC9); RuntimeCheck(0x85, "string index out of range");
            Emit(0x80, 0xF9, 0x80); JumpCondition(0x82, one);
            Emit(0x80, 0xF9, 0xE0); JumpCondition(0x82, two);
            Emit(0x80, 0xF9, 0xF0); JumpCondition(0x82, three);
            // A supplementary character occupies four bytes and two units.
            Emit(0x83, 0xF8, 0x02); JumpCondition(0x82, supplementary);
            Emit(0x83, 0xE8, 0x02); Emit(0x48, 0x83, 0xC2, 0x04); Jump(loop);
            Mark(supplementary);
            Emit(0x85, 0xC0); RuntimeCheck(0x88, "string index selects a UTF-16 surrogate"); // always fails for 0 or 1
            Mark(one); Emit(0xB9); Int32(1); Jump(width);
            Mark(two); Emit(0xB9); Int32(2); Jump(width);
            Mark(three); Emit(0xB9); Int32(3);
            Mark(width);
            Emit(0x85, 0xC0); JumpCondition(0x84, found);
            Emit(0xFF, 0xC8); Emit(0x48, 0x01, 0xCA); Jump(loop); // dec eax; add rdx, rcx
            Mark(found);
            Emit(0x48, 0x89, 0x94, 0x24); Int32(pointer);
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(count);
            Emit(0xB9); Int32(4); AllocateString();
            RaxToValue(); StoreSlot(buffer);
            LoadPointerRcx(buffer); LoadPointerRdx(pointer);
            Emit(0x4C, 0x8B, 0x84, 0x24); Int32(count);
            CallImport(PeWriter.MemcpyIat);
            LoadSlot(buffer);
        }

        // Convert a UTF-8 STL string into a GC-managed array of BMP character strings.
        // Reuse StringIndex so UTF-16 surrogate handling matches direct indexing.
        public void StringToArray()
        {
            int text = NewSlot(); StoreSlot(text);
            StringLength();
            int length = NewSlot(); StoreSlot(length);
            NewArray();
            int array = NewSlot(); StoreSlot(array);
            int index = NewSlot(); LoadNumber(0); StoreSlot(index);
            int character = NewSlot();
            var loop = new Label(); var done = new Label();
            Mark(loop);
            LoadSlot(length);
            Compare(ConditionalExpression.Operator.LT, index);
            JumpIfFalse(done);
            LoadSlot(index); StringIndex(text); StoreSlot(character);
            ArraySet(array, index, character, 2);
            LoadSlot(index); BinaryConstant("+", 1); StoreSlot(index);
            Jump(loop);
            Mark(done); LoadSlot(array);
        }

        public void Write(bool newLine, bool isString)
        {
            // printf(format, double): Win64 varargs duplicates the second
            // argument in XMM1 and RDX. RCX holds the format pointer.
            Emit(0x66, 0x0F, 0x28, 0xC8); // movapd xmm1, xmm0
            Emit(0x66, 0x48, 0x0F, 0x7E, 0xC2); // movq rdx, xmm0
            Emit(0x48, 0x8D, 0x0D); // lea rcx, [rip+disp32]
            DataReference(isString
                ? (newLine ? PeWriter.StringNewLineFormat : PeWriter.StringFormat)
                : (newLine ? PeWriter.NewLineFormat : PeWriter.Format));
            Emit(0xFF, 0x15); // call qword ptr [rip+disp32]
            DataReference(PeWriter.PrintfIat);
        }

        public byte[] Finish()
        {
            if (frameStart >= 0) throw new InvalidOperationException("Unclosed frame.");
            foreach (BranchFixup branch in branches)
            {
                if (branch.Target.Position < 0) throw new InvalidOperationException("Unbound branch label.");
                Patch32(branch.Position, checked(branch.Target.Position - (branch.Position + 4)));
            }
            int dataRva = PeWriter.DataRva(code.Count);
            foreach (Fixup fixup in fixups)
            {
                int offset = fixup.DataOffset;
                if (ForeignIatStart != 0 && offset >= PeWriter.PrintfIat && offset < PeWriter.PrintfIat + PeWriter.IatSize)
                    offset = checked(ForeignIatStart + offset - PeWriter.PrintfIat);
                Patch32(fixup.Position, checked(dataRva + offset -
                    (PeWriter.TextRva + fixup.Position + 4)));
            }
            return code.ToArray();
        }

        private void DataReference(int dataOffset)
        {
            fixups.Add(new Fixup { Position = code.Count, DataOffset = dataOffset });
            Int32(0);
        }

        private void Emit(params byte[] bytes) { code.AddRange(bytes); }
        private void Int32(int value)
        {
            for (int i = 0; i < 4; i++) code.Add((byte)(value >> (i * 8)));
        }
        private void Int64(long value)
        {
            for (int i = 0; i < 8; i++) code.Add((byte)(value >> (i * 8)));
        }
        private void Patch32(int position, int value)
        {
            for (int i = 0; i < 4; i++) code[position + i] = (byte)(value >> (i * 8));
        }
    }
}

using System;
using System.Collections.Generic;
using System.Text;
using STL.Expressions;

namespace STL.Compiler.Native
{
    // Windows x64: XMM0 is the expression result; slots are RSP-relative.
    internal sealed partial class X64Emitter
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
        private readonly Label rawAllocate = new Label();
        private readonly Label rawReallocate = new Label();
        private readonly Label rawFree = new Label();
        private readonly Label rawFind = new Label();
        private int rawTracker = -1;

        // Three independent static words: list head, live payload bytes, count.
        // The actual 24-byte metadata nodes are separate CRT allocations.
        private int RawTracker()
        {
            if (rawTracker < 0) rawTracker = ReserveData(new byte[24], 8);
            return rawTracker;
        }
        // Owner-thread-only registry for dedicated native workers. Stable
        // slots live in PE data, not a stack frame, GC object or manual heap.
        // Header: owner DWORD (offset 0), next token (8), live count (16).
        // Each 64-byte slot: four arguments (0..31), result (32), token (40),
        // Win32 thread handle (48), reserved (56). Only the worker writes result.
        private const int ThreadCapacity = 64, ThreadSlotSize = 64, ThreadHeaderSize = 32;
        private readonly Label threadFind = new Label();
        private readonly Label threadJoinSlot = new Label();
        private readonly Label threadJoinAll = new Label();
        private int threadRegistry = -1;
        private bool nativeThreadFrame;
        private ForeignSignature threadStdHandle, threadWriteFile, threadExitProcess;
        private readonly Dictionary<string, int> threadRuntimeMessages = new Dictionary<string, int>(StringComparer.Ordinal);

        public void ConfigureNativeThreadFailure(ForeignSignature stdHandle, ForeignSignature write, ForeignSignature exit)
        {
            threadStdHandle = stdHandle; threadWriteFile = write; threadExitProcess = exit;
        }

        private int ThreadRegistry()
        {
            if (threadRegistry < 0)
                threadRegistry = ReserveData(new byte[ThreadHeaderSize + ThreadCapacity * ThreadSlotSize], 16);
            return threadRegistry;
        }

        // Synchronization records are stable while any dedicated worker
        // remains unjoined. The top token bits 10 separate them from threads/sockets.
        // Header: low-62-bit sequence, live count. Slot: token, handle, kind,
        // reserved (32 bytes), with kind 1=event, 2=semaphore, 3=mutex.
        private const int SyncCapacity = 64, SyncSlotSize = 32, SyncHeaderSize = 16;
        private int syncRegistry = -1;
        private readonly Label syncFind = new Label();
        private readonly Label syncCloseSlot = new Label();
        private readonly Label syncCloseAll = new Label();

        private int SyncRegistry()
        {
            if (syncRegistry < 0)
                syncRegistry = ReserveData(new byte[SyncHeaderSize + SyncCapacity * SyncSlotSize], 16);
            return syncRegistry;
        }

        private const int SlotBase = 112; // 12 outgoing ABI slots + 16-byte root frame header
        private readonly List<Frame> frames = new List<Frame>();
        internal IList<Fixup> References { get { return fixups.AsReadOnly(); } }

        internal sealed class Frame
        {
            internal int Start, End, Size, BlobBytes;
        }

        internal IList<Frame> Frames { get { return frames.AsReadOnly(); } }

        internal sealed class Fixup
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

        public void BeginFrame(bool roots = true, bool nativeThread = false)
        {
            if (frameStart >= 0) throw new InvalidOperationException("Previous frame is open.");
            RecordEmbeddedCode();
            frameStart = code.Count;
            slots = peakSlots = scratchDepth = 0;
            directWords.Clear(); BeginCpuFrame();
            persistentSlots.Clear();
            packedLocals.Clear(); packedReferences.Clear();
            packedBytes = 0; flagByte = 0; nextFlagBit = 8;
            registerFrame = roots;
            nativeThreadFrame = nativeThread;
            Emit(0x48, 0x81, 0xEC); // sub rsp, imm32
            Int32(0);
            if (roots)
            {
                int saveRoot = code.Count;
                // Root frame header: previous header, exclusive end of slots.
                // Preserve RCX (private ABI argument pointer) and all nonvolatile registers.
                Emit(0x48, 0x8B, 0x05); DataReference(PeWriter.GcFrames);
                Emit(0x48, 0x89, 0x44, 0x24, 0x60); // mov [rsp+96], rax
                RootOnly(saveRoot);
                clearStart = code.Count;
                Emit(0x4C, 0x8D, 0x94, 0x24); // lea r10, [rsp+frameSize]
                frameClearFixup = code.Count; Int32(0);
                Emit(0x48, 0x8D, 0x44, 0x24, 0x70); // lea rax, [rsp+112]
                var clear = new Label(); var done = new Label();
                Mark(clear);
                Emit(0x4C, 0x39, 0xD0); JumpCondition(0x83, done); // cmp rax,r10; jae
                Emit(0x48, 0xC7, 0x00); Int32(0); // mov qword [rax],0
                Emit(0x48, 0x83, 0xC0, 0x08); Jump(clear);
                Mark(done);
                clearEnd = code.Count;
                // The compact numeric tail is initialized but not traced by GC.
                Emit(0x4C, 0x8D, 0x94, 0x24); // lea r10,[rsp+rootEnd]
                frameBoundFixup = code.Count; Int32(0);
                Emit(0x4C, 0x89, 0x54, 0x24, 0x68);
                Emit(0x48, 0x8D, 0x44, 0x24, 0x60);
                Emit(0x48, 0x89, 0x05); DataReference(PeWriter.GcFrames);
                RootOnly(clearEnd);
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
            FinishCpuFrame();
            if (entryPoint && Target != NativeTarget.Windows)
            {
                if (Target == NativeTarget.Raw && directWords.ContainsKey(0)) DirectWord(0, true);
                else Emit(0x31, 0xC0); // EFI_SUCCESS or default raw result
                entryPoint = false; // return through the host ABI adapter
            }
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
                if (peakSlots == 0 && packedBytes == 0)
                    rootOnly.Add(new KeyValuePair<int,int>(clearStart, clearEnd));
                int restoreRoot = code.Count;
                // Restore previous root frame without changing the XMM0 result.
                Emit(0x48, 0x8B, 0x44, 0x24, 0x60);
                Emit(0x48, 0x89, 0x05); DataReference(PeWriter.GcFrames);
                RootOnly(restoreRoot);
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
            int start = code.Count;
            for (int i = first; i < slots; i++)
            {
                int offset = SlotBase + i * 8;
                if (persistentSlots.Contains(offset)) continue;
                Emit(0x48, 0xC7, 0x84, 0x24); Int32(offset); Int32(0);
            }
            if (registerFrame) RootOnly(start);
        }

        // Sized integers use the raw 64-bit ABI word in XMM0, never binary64.
        public void LoadInteger(ulong value)
        {
            if (value == 0) { Emit(0x66, 0x0F, 0xEF, 0xC0); return; } // pxor xmm0,xmm0
            if (value <= uint.MaxValue) { Emit(0xB8); Int32(unchecked((int)value)); }
            else { Emit(0x48, 0xB8); Int64(unchecked((long)value)); }
            RaxToValue();
        }

        // Unmanaged memory belongs to the program, not the STL heap/GC.
        // The address and all payloads travel as exact uint64 machine words.
        private readonly Label sharedDispatch = new Label();
        private int sharedWorld = -1;

        public void InitializeShared(ForeignSignature[] imports)
        {
            if (imports.Length != 4) throw new InvalidOperationException("Shared memory ABI");
            sharedWorld = ReserveData(new byte[SharedMemoryBlob.WorldSize], 16);
            for (int i = 0; i < imports.Length; i++)
            {
                Emit(0x48, 0x8B, 0x05); DataReference(imports[i].IatOffset);
                Emit(0x48, 0x89, 0x05); DataReference(sharedWorld + i * 8);
            }
        }

        public int SharedArguments()
        {
            // Reserve before evaluating nested calls. Each invocation owns
            // five contiguous words, including the full-width result slot.
            int first = NewSlot();
            for (int i = 1; i < 5; i++) NewSlot();
            for (int i = 0; i < 5; i++)
            { Emit(0x48, 0xC7, 0x84, 0x24); Int32(first + i * 8); Int32(0); }
            return first;
        }

        public void SharedCall(int op, int frame)
        {
            if (sharedWorld < 0) throw new InvalidOperationException("Missing shared memory imports.");
            Emit(0x48, 0x8D, 0x0D); DataReference(sharedWorld);
            Emit(0xBA); Int32(op);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(frame);
            CallRaw(sharedDispatch);
            CheckEaxZero(op == 0 || op == 8 ? "shared: release failed" :
                "shared: invalid handle or range");
            LoadSlot(frame);
        }

        // Count alignment padding and opaque runtime code separately from x64
        // unwind ranges. Two adjacent blobs may follow the same generated frame.
        private void RecordEmbeddedCode()
        {
            if (frames.Count == 0) return;
            Frame previous = frames[frames.Count - 1];
            previous.BlobBytes = code.Count - previous.End;
        }

        public void EmitSharedRuntime()
        {
            while (code.Count % SharedMemoryBlob.Alignment != 0) Emit(0x90);
            Mark(sharedDispatch);
            Emit(SharedMemoryBlob.Code);
        }

        private readonly Label workerMemoryDispatch = new Label();
        private int workerMemory = -1;
        public bool HasWorkerMemory { get { return workerMemory >= 0; } }

        public void BeginWorkerMemory(ForeignSignature[] imports)
        {
            if (!nativeThreadFrame || HasWorkerMemory || imports.Length != 5)
                throw new InvalidOperationException("Worker memory ABI mismatch.");
            // Persistent rootless slots hold the private dispatch context.
            workerMemory = NewVariableSlot();
            for (int offset = 8; offset < WorkerMemoryBlob.WorldSize; offset += 8)
                NewVariableSlot();
            for (int i = 0; i < imports.Length; i++)
            {
                Emit(0x48, 0x8B, 0x05); DataReference(imports[i].IatOffset);
                Emit(0x48, 0x89, 0x84, 0x24); Int32(workerMemory + i * 8);
            }
            Emit(0x31, 0xC0);
            for (int offset = 40; offset < WorkerMemoryBlob.WorldSize; offset += 8)
            { Emit(0x48, 0x89, 0x84, 0x24); Int32(workerMemory + offset); }
            if (workerNet)
            {
                Emit(0x49, 0x8D, 0x87); Int32(WorkerData);
                Emit(0x48, 0x89, 0x84, 0x24); Int32(workerMemory + 72);
            }
        }

        public void WorkerMemoryCall(int op, int first = -1, int second = -1, int third = -1)
        {
            if (!HasWorkerMemory) throw new InvalidOperationException();
            Emit(0x48, 0x8D, 0x8C, 0x24); Int32(workerMemory);
            Emit(0xBA); Int32(op);
            if (first < 0) Emit(0x45, 0x31, 0xC0); else LoadR8(first);
            if (second < 0) Emit(0x45, 0x31, 0xC9); else LoadR9(second);
            if (third < 0) Emit(0x31, 0xC0);
            else { Emit(0x48, 0x8B, 0x84, 0x24); Int32(third); }
            Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            CallRaw(workerMemoryDispatch);
            Emit(0x48, 0x83, 0xBC, 0x24); Int32(workerMemory + 80); Emit(0);
            string message = op == 0 ? "worker heap cleanup failed" :
                op == 2 ? "worker heap requires a live allocation base" :
                op == 1 || op == 3 ? "worker heap allocation failed (check base and size 1..64 MiB)" :
                op == 13 ? "worker heap clone failed" : "worker memory range invalid";
            RuntimeCheck(0x84, message);
            RaxToValue();
        }

        public void EndWorkerMemory()
        {
            int saved = NewSlot(); StoreSlot(saved);
            WorkerMemoryCall(0);
            LoadSlot(saved);
            workerMemory = -1;
        }

        public void EmitWorkerMemoryRuntime()
        {
            while (code.Count % WorkerMemoryBlob.Alignment != 0) Emit(0x90);
            Mark(workerMemoryDispatch);
            Emit(WorkerMemoryBlob.Code);
        }

        public void MachineAlloc()
        {
            ValueToRax();
            CheckRaxNonzero("memAlloc: zero size");
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "memAlloc: size exceeds 64 MiB");
            RawTracker();
            Emit(0x48, 0x89, 0xC1); // rcx=size
            CallRaw(rawAllocate);
            RaxToValue();
        }

        public void MachineRealloc(int addressSlot)
        {
            ValueToRax();
            CheckRaxNonzero("memRealloc: zero size");
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "memRealloc: size exceeds 64 MiB");
            RawTracker();
            Emit(0x48, 0x89, 0xC2); // rdx=new size
            LoadPointerRcx(addressSlot);
            CallRaw(rawReallocate);
            RaxToValue();
        }

        public void MachineClone(int addressSlot)
        {
            // Validate source and count before allocating.
            ValueToRax();
            Emit(0x48, 0x85, 0xC0); RuntimeCheck(0x85, "memClone: zero size");
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "memClone: size exceeds 64 MiB");
            int count = SaveRax();
            CheckBinaryBuffer(addressSlot, count, "memClone");
            LoadSlot(count); MachineAlloc();
            int destination = NewSlot(); StoreSlot(destination);
            LoadSlot(count); MachineCopy(destination, addressSlot);
        }

        public void MachinePointerIndex(int address, int index)
        {
            ValueToRax(); // stride
            Emit(0x4C, 0x8B, 0x94, 0x24); Int32(index); // mov r10,[rsp+index]
            Emit(0x49, 0xF7, 0xE2); // mul r10 -> rdx:rax
            Emit(0x48, 0x85, 0xD2); RuntimeCheck(0x84, "ptrIndex: multiplication overflow");
            Emit(0x48, 0x03, 0x84, 0x24); Int32(address); // add rax,[rsp+address]
            RuntimeCheck(0x83, "ptrIndex: address overflow"); // jnc
            RaxToValue();
        }

        public void RawStructureAlloc(int size)
        {
            ValueToRax();
            CheckRaxNonzero("structAlloc: zero record count");
            CompareRaxConstant((64UL * 1024 * 1024) / (ulong)size);
            RuntimeCheck(0x86, "structAlloc: allocation exceeds 64 MiB");
            Emit(0x48, 0x69, 0xC0); Int32(size); // mul bounded count by stride
            RaxToValue();
            MachineAlloc();
        }

        public void RequireRawStructureBase()
        {
            ValueToRax();
            CheckRaxNonzero("raw structure: null address");
        }

        public void RawStructureAddress(int offset, int size)
        {
            ValueToRax();
            CheckRaxNonzero("raw structure: null address");
            if (offset != 0)
            {
                Emit(0x48, 0x05); Int32(offset); // add rax,offset
                RuntimeCheck(0x83, "raw structure: field address overflow");
            }
            if (size > 1)
            {
                // Check the last byte without changing the returned pointer.
                Emit(0x48, 0x89, 0xC2); // mov rdx,rax
                Emit(0x48, 0x81, 0xC2); Int32(size - 1);
                RuntimeCheck(0x83, "raw structure: address range overflow");
            }
            RaxToValue();
        }

        public void CheckRawElementIndex(int count)
        {
            ValueToRax();
            CompareRaxConstant((ulong)count);
            RuntimeCheck(0x82, "raw structure: element index out of bounds"); // jb, unsigned
        }

        public void RawStructureRead(int tag)
        {
            ValueToRax();
            if (tag == 4)
            {
                Emit(0x0F, 0xB6, 0x00); // uint1 is a full byte in structs
                CompareRaxConstant(1);
                RuntimeCheck(0x86, "structRead: invalid uint1 byte");
                RaxToValue();
            }
            else ReadPackedElement(tag);
        }

        public void RawStructureWrite(int field, int tag)
        {
            // Float encoders may change XMM0; return the original converted value.
            if (tag == 4) { MachineStore(field, 8, false); return; }
            int value = NewSlot(); StoreSlot(value);
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(field);
            WritePackedElement(tag);
            LoadSlot(value);
        }

        public void MachineFree()
        {
            RawTracker();
            ValueToRax();
            Emit(0x48, 0x89, 0xC1);
            CallRaw(rawFree);
            LoadNumber(0);
        }

        public void MachineMemoryStats(bool count)
        {
            Emit(0x48, 0x8B, 0x05); DataReference(RawTracker() + (count ? 16 : 8));
            RaxToValue();
        }

        // Base/size/remaining return zero for untracked addresses. Interior
        // addresses are accepted; one-past-end is not an owned byte.
        public void MachineMemoryQuery(string name)
        {
            RawTracker(); ValueToRax();
            Emit(0x48, 0x89, 0xC1); CallRaw(rawFind);
            var done = new Label();
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, done);
            if (name == "memBase") Emit(0x48, 0x8B, 0x40, 0x08);
            else
            {
                Emit(0x48, 0x8B, 0x40, 0x10);
                if (name == "memRemaining") Emit(0x48, 0x29, 0xD0);
            }
            Mark(done); RaxToValue();
        }

        public void MachineMemoryCheck(int address, bool predicate)
        {
            RawTracker();
            int count = NewSlot(); StoreSlot(count);
            LoadPointerRcx(address); CallRaw(rawFind);
            var done = new Label();
            if (predicate)
            {
                // On miss RAX is already zero.
                Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, done);
            }
            else CheckRaxNonzero("memCheck: address not in a live STL allocation");
            Emit(0x48, 0x8B, 0x40, 0x10); // size
            Emit(0x48, 0x29, 0xD0); // remaining=size-offset
            Emit(0x48, 0x3B, 0x84, 0x24); Int32(count);
            if (predicate)
            {
                Emit(0x0F, 0x93, 0xC0, 0x0F, 0xB6, 0xC0); // setae; movzx
                Mark(done); RaxToValue();
            }
            else
            {
                RuntimeCheck(0x83, "memCheck: range exceeds allocation");
                LoadSlot(address);
            }
        }

        // Check that offset + nonempty length fits the SAME allocation as
        // the incoming address, not merely any allocation at the result.
        public void MachineMemorySlice(int address, int offset, int count)
        {
            RawTracker();
            LoadSlot(count); ValueToRax();
            CheckRaxNonzero("memSlice: zero length");
            LoadPointerRcx(address); CallRaw(rawFind);
            CheckRaxNonzero("memSlice: address not in a live STL allocation");
            Emit(0x48, 0x8B, 0x40, 0x10);
            Emit(0x48, 0x29, 0xD0); // remaining
            Emit(0x48, 0x3B, 0x84, 0x24); Int32(offset);
            RuntimeCheck(0x83, "memSlice: offset outside allocation");
            Emit(0x48, 0x2B, 0x84, 0x24); Int32(offset);
            Emit(0x48, 0x3B, 0x84, 0x24); Int32(count);
            RuntimeCheck(0x83, "memSlice: range exceeds allocation");
            // The byte range is now known to be within one live allocation.
            LoadSlot(address); ValueToRax();
            Emit(0x48, 0x03, 0x84, 0x24); Int32(offset);
            RuntimeCheck(0x83, "memSlice: address overflow");
            RaxToValue();
        }

        public void MachineCheckedPointerIndex(int address, int index)
        {
            int stride = NewSlot(); StoreSlot(stride);
            ValueToRax(); CheckRaxNonzero("ptrCheckedIndex: zero stride");
            Emit(0x48, 0xF7, 0xA4, 0x24); Int32(index); // mul qword [rsp+index]
            Emit(0x48, 0x85, 0xD2);
            RuntimeCheck(0x84, "ptrCheckedIndex: multiplication overflow");
            int offset = SaveRax();
            MachineMemorySlice(address, offset, stride);
        }

        public void MachineLoad(int width, bool signed, bool bigEndian)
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
            if (bigEndian) MachineByteSwap(width);
            if (signed)
            {
                switch (width)
                {
                    case 8: Emit(0x48, 0x0F, 0xBE, 0xC0); break; // movsx rax,al
                    case 16: Emit(0x48, 0x0F, 0xBF, 0xC0); break;
                    case 32: Emit(0x48, 0x63, 0xC0); break; // movsxd rax,eax
                }
            }
            RaxToValue();
        }

        // Explicit bit slices within a checked unsigned scalar storage unit.
        // All shifts are compile-time constants, with width=64 handled separately.
        public void RawStructureBits(int field, int storage, int offset, int width, int value)
        {
            ulong mask = width == 64 ? ulong.MaxValue : (1UL << width) - 1;
            if (value >= 0)
            {
                LoadSlot(value); ValueToRax();
                CompareRaxConstant(mask);
                RuntimeCheck(0x86, "structBitsWrite: value exceeds bit width");
            }
            LoadSlot(field); MachineLoad(storage, false, false); ValueToRax();
            if (value < 0)
            {
                if (offset != 0) Emit(0x48, 0xC1, 0xE8, (byte)offset);
                if (width < 64)
                {
                    Emit(0x49, 0xBA); Int64(unchecked((long)mask));
                    Emit(0x4C, 0x21, 0xD0); // and rax,r10
                }
                RaxToValue();
            }
            else
            {
                Emit(0x49, 0xBA); Int64(unchecked((long)~(mask << offset)));
                Emit(0x4C, 0x21, 0xD0);
                LoadPointerRdx(value);
                if (offset != 0) Emit(0x48, 0xC1, 0xE2, (byte)offset);
                Emit(0x48, 0x09, 0xD0); // or rax,rdx
                RaxToValue();
                MachineStore(field, storage, false);
                LoadSlot(value); // return the unshifted written value
            }
        }

        // Width-specific integer instructions use DL/DX/EDX/RDX and AL/AX/
        // EAX/RAX. Atomic instructions operate on normal, cacheable memory only.
        private void FixedWordPrefix(int width, bool locked = false)
        {
            if (locked) Emit(0xF0);
            if (width == 16) Emit(0x66);
            else if (width == 64) Emit(0x48);
        }

        private void ZeroExtendWordRax(int width)
        {
            switch (width)
            {
                case 8: Emit(0x0F, 0xB6, 0xC0); break; // movzx eax,al
                case 16: Emit(0x0F, 0xB7, 0xC0); break; // movzx eax,ax
                case 32: Emit(0x89, 0xC0); break; // mov eax,eax
                case 64: break;
                default: throw new InvalidOperationException("Invalid word width.");
            }
        }

        private void AtomicReadRax(int width)
        {
            switch (width)
            {
                case 8: Emit(0x0F, 0xB6, 0x01); break;
                case 16: Emit(0x0F, 0xB7, 0x01); break;
                case 32: Emit(0x8B, 0x01); break;
                case 64: Emit(0x48, 0x8B, 0x01); break;
                default: throw new InvalidOperationException("Invalid atomic width.");
            }
        }

        private void AtomicCompareExchangeRdx(int width)
        {
            FixedWordPrefix(width, true);
            Emit(0x0F, width == 8 ? (byte)0xB0 : (byte)0xB1, 0x11); // lock cmpxchg [rcx],rdx
        }

        public void MachineSynchronization(bool fence)
        {
            if (fence) Emit(0x0F, 0xAE, 0xF0); // mfence
            else Emit(0xF3, 0x90); // pause (spin-loop hint)
            LoadInteger(0);
        }

        public void MachineAtomic(string operation, int width, int address, int first, int second)
        {
            LoadPointerRcx(address);
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, "atomic: null address");
            if (width > 8)
            {
                Emit(0xF6, 0xC1, (byte)(width / 8 - 1)); // test cl, alignment mask
                RuntimeCheck(0x84, "atomic: misaligned address");
            }
            // These operations intentionally do not consult the main-thread
            // manual-heap registry. A live, naturally aligned word is required.
            if (operation == "atomicLoad")
            {
                Emit(0x0F, 0xAE, 0xF0); // full fence before and after an aligned load
                AtomicReadRax(width);
                Emit(0x0F, 0xAE, 0xF0);
            }
            else if (operation == "atomicCompareExchange")
            {
                LoadSlot(first); ValueToRax(); // expected
                LoadPointerRdx(second); // replacement
                AtomicCompareExchangeRdx(width);
            }
            else if (operation == "atomicStore" || operation == "atomicExchange")
            {
                LoadPointerRdx(first);
                FixedWordPrefix(width);
                Emit(width == 8 ? (byte)0x86 : (byte)0x87, 0x11); // memory XCHG is implicitly locked
                if (operation == "atomicStore") { LoadSlot(first); return; }
                Emit(0x48, 0x89, 0xD0); // old word into RAX
            }
            else if (operation == "atomicFetchAdd" || operation == "atomicFetchSub")
            {
                LoadPointerRdx(first);
                if (operation == "atomicFetchSub") Emit(0x48, 0xF7, 0xDA); // neg rdx, low width wraps
                FixedWordPrefix(width, true);
                Emit(0x0F, width == 8 ? (byte)0xC0 : (byte)0xC1, 0x11); // lock xadd [rcx],rdx
                Emit(0x48, 0x89, 0xD0);
            }
            else
            {
                // Bitwise RMW must return the actual prior word, not a stale
                // separate load. On contention CMPXCHG reloads the observed
                // value in the accumulator, so retry without losing updates.
                LoadR8(first); AtomicReadRax(width);
                var retry = new Label(); Mark(retry);
                Emit(0x48, 0x89, 0xC2); // mov rdx,rax
                switch (operation)
                {
                    case "atomicFetchAnd": Emit(0x4C, 0x21, 0xC2); break;
                    case "atomicFetchOr": Emit(0x4C, 0x09, 0xC2); break;
                    case "atomicFetchXor": Emit(0x4C, 0x31, 0xC2); break;
                    default: throw new InvalidOperationException("Invalid atomic operation.");
                }
                AtomicCompareExchangeRdx(width);
                JumpCondition(0x85, retry); // jne
            }
            ZeroExtendWordRax(width);
            RaxToValue();
        }

        // Baseline x64 instructions only: no dependency on optional POPCNT,
        // LZCNT, TZCNT or BMI extensions. Width is the logical unsigned width.
        public void MachineWordBits(string operation, int width, int count)
        {
            ValueToRax();
            if (operation == "bitPopCount")
            {
                Emit(0x31, 0xC9); // xor ecx,ecx
                var loop = new Label(); var done = new Label();
                Mark(loop);
                Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, done);
                Emit(0x48, 0x8D, 0x50, 0xFF); // lea rdx,[rax-1]
                Emit(0x48, 0x21, 0xD0); // and rax,rdx (clear lowest set bit)
                Emit(0xFF, 0xC1); Jump(loop);
                Mark(done); Emit(0x89, 0xC8); // mov eax,ecx
            }
            else if (operation == "bitClz" || operation == "bitCtz")
            {
                var empty = new Label(); var done = new Label();
                Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, empty);
                Emit(0x48, 0x0F, operation == "bitClz" ? (byte)0xBD : (byte)0xBC, 0xC0);
                if (operation == "bitClz")
                {
                    Emit(0xBA); Int32(width - 1); // mov edx,width-1
                    Emit(0x48, 0x29, 0xC2, 0x48, 0x89, 0xD0);
                }
                Jump(done);
                Mark(empty); Emit(0xB8); Int32(width); // defined result for zero
                Mark(done);
            }
            else if (operation == "bitRotl" || operation == "bitRotr")
            {
                LoadPointerRcx(count); // only CL is used; rotate count modulo width
                FixedWordPrefix(width);
                Emit(width == 8 ? (byte)0xD2 : (byte)0xD3,
                    operation == "bitRotl" ? (byte)0xC0 : (byte)0xC8);
                ZeroExtendWordRax(width);
            }
            else if (operation == "bitByteSwap")
            {
                if (width != 8) MachineByteSwap(width); // 8-bit identity
                ZeroExtendWordRax(width);
            }
            else throw new InvalidOperationException("Invalid bit operation.");
            RaxToValue();
        }

        private void MachineByteSwap(int width)
        {
            switch (width)
            {
                case 16: Emit(0x66, 0xC1, 0xC8, 0x08); break; // ror ax,8
                case 32: Emit(0x0F, 0xC8); break; // bswap eax
                case 64: Emit(0x48, 0x0F, 0xC8); break; // bswap rax
                default: throw new InvalidOperationException("Invalid endian width.");
            }
        }

        public void MachineStore(int addressSlot, int width, bool bigEndian)
        {
            ValueToRax();
            LoadPointerRcx(addressSlot);
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, "memStore: null address");
            if (bigEndian)
            {
                Emit(0x48, 0x89, 0xC2); // preserve original (including sign extension)
                MachineByteSwap(width);
            }
            switch (width)
            {
                case 8: Emit(0x88, 0x01); break; // mov [rcx],al
                case 16: Emit(0x66, 0x89, 0x01); break;
                case 32: Emit(0x89, 0x01); break;
                case 64: Emit(0x48, 0x89, 0x01); break;
                default: throw new InvalidOperationException("Invalid machine width.");
            }
            if (bigEndian) Emit(0x48, 0x89, 0xD0); // restore original return value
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

        public void MachineFill(int destinationSlot, int valueSlot)
        {
            ValueToRax();
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "memFill: size exceeds 64 MiB");
            Emit(0x49, 0x89, 0xC0); // mov r8,rax (count)
            LoadPointerRcx(destinationSlot);
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, "memFill: null destination");
            LoadPointerRdx(valueSlot);
            Emit(0x48, 0x89, 0xC8); // mov rax,rcx (return original address)
            Emit(0x4D, 0x85, 0xC0); // test r8,r8
            Emit(0x74, 0x0A);       // jz end
            Emit(0x88, 0x11);       // mov [rcx],dl
            Emit(0x48, 0xFF, 0xC1); // inc rcx
            Emit(0x49, 0xFF, 0xC8); // dec r8
            Emit(0x75, 0xF6);       // jnz loop
            RaxToValue();
        }

        public void MachineCompare(int firstSlot, int secondSlot, bool equalOnly)
        {
            ValueToRax();
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "memCompare: size exceeds 64 MiB");
            Emit(0x49, 0x89, 0xC0);
            LoadPointerRcx(firstSlot);
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, "memCompare: null first address");
            LoadPointerRdx(secondSlot);
            Emit(0x48, 0x85, 0xD2); RuntimeCheck(0x85, "memCompare: null second address");
            // Unsigned byte comparison; signed result -1, 0 or 1.
            Emit(0x31, 0xC0, 0x4D, 0x85, 0xC0, 0x74, 0x25, 0x44, 0x8A, 0x09, 0x44, 0x3A, 0x0A, 0x72, 0x0F, 0x77, 0x16, 0x48, 0xFF, 0xC1, 0x48, 0xFF, 0xC2, 0x49, 0xFF, 0xC8, 0x75, 0xEB, 0xEB, 0x0E, 0x48, 0xC7, 0xC0, 0xFF, 0xFF, 0xFF, 0xFF, 0xEB, 0x05, 0xB8, 0x01, 0x00, 0x00, 0x00);
            if (equalOnly) Emit(0x48, 0x85, 0xC0, 0x0F, 0x94, 0xC0, 0x0F, 0xB6, 0xC0);
            RaxToValue();
        }

        public void MachineScan(int addressSlot, int valueSlot, string operation)
        {
            ValueToRax();
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, operation + ": size exceeds 64 MiB");
            Emit(0x49, 0x89, 0xC0); // mov r8,rax (length)
            LoadPointerRcx(addressSlot);
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, operation + ": null address");
            LoadPointerRdx(valueSlot);
            var loop = new Label(); var end = new Label(); var miss = new Label();
            bool last = operation == "memFindLast";
            bool count = operation == "memCount";
            Emit(0x31, 0xC0); // xor eax,eax (offset/count)
            if (last) Emit(0x4C, 0x89, 0xC0); // mov rax,r8 (one past last)
            Emit(0x4D, 0x85, 0xC0); JumpCondition(0x84, count ? end : miss);
            Emit(0x4E, 0x8D, 0x5C, 0x01, 0xFF); // lea r11,[rcx+r8-1]
            Emit(0x49, 0x39, 0xCB); RuntimeCheck(0x83, operation + ": address range overflow");
            if (count) Emit(0x45, 0x31, 0xC9); // xor r9d,r9d (matches)
            Mark(loop);
            if (last) Emit(0x48, 0xFF, 0xC8); // dec rax
            Emit(0x38, 0x14, 0x01); // cmp byte [rcx+rax],dl
            if (count)
            {
                Emit(0x41, 0x0F, 0x94, 0xC2); // sete r10b
                Emit(0x45, 0x0F, 0xB6, 0xD2); // movzx r10d,r10b
                Emit(0x4D, 0x01, 0xD1); // add r9,r10
            }
            else JumpCondition(0x84, end);
            if (last)
            {
                Emit(0x48, 0x85, 0xC0); JumpCondition(0x85, loop);
            }
            else
            {
                Emit(0x48, 0xFF, 0xC0); // inc rax
                Emit(0x4C, 0x39, 0xC0); JumpCondition(0x82, loop);
            }
            if (count) Emit(0x4C, 0x89, 0xC8); // mov rax,r9
            else
            {
                Mark(miss);
                Emit(0x48, 0xC7, 0xC0, 0xFF, 0xFF, 0xFF, 0xFF);
            }
            Mark(end);
            RaxToValue();
        }

        public void MachineReverse(int addressSlot)
        {
            ValueToRax();
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "memReverse: size exceeds 64 MiB");
            Emit(0x49, 0x89, 0xC0); // mov r8,rax
            LoadPointerRcx(addressSlot);
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, "memReverse: null address");
            Emit(0x48, 0x89, 0xC8); // original address is the result
            var loop = new Label(); var end = new Label();
            Emit(0x49, 0x83, 0xF8, 0x01); JumpCondition(0x86, end); // count <= 1
            Emit(0x4A, 0x8D, 0x54, 0x01, 0xFF); // lea rdx,[rcx+r8-1]
            Emit(0x48, 0x39, 0xCA); RuntimeCheck(0x83, "memReverse: address range overflow");
            Mark(loop);
            Emit(0x44, 0x8A, 0x09); // mov r9b,[rcx]
            Emit(0x44, 0x8A, 0x12); // mov r10b,[rdx]
            Emit(0x44, 0x88, 0x11); // mov [rcx],r10b
            Emit(0x44, 0x88, 0x0A); // mov [rdx],r9b
            Emit(0x48, 0xFF, 0xC1); // inc rcx
            Emit(0x48, 0xFF, 0xCA); // dec rdx
            Emit(0x48, 0x39, 0xD1); JumpCondition(0x82, loop);
            Mark(end);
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
                case "adc": opcode = 0x11; break;
                case "sbb": opcode = 0x19; break;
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

        // XMM0 contains the right raw integer (or an unsigned shift count).
        // The result is normalized to its declared width, not checked for arithmetic overflow.
        public void SizedBitwise(string operation, int leftSlot, bool unsigned, int bits)
        {
            LoadSizedOperands(leftSlot);
            switch (operation)
            {
                case "&": Emit(0x4C, 0x21, 0xD0); break; // and rax,r10
                case "|": Emit(0x4C, 0x09, 0xD0); break; // or rax,r10
                case "^": Emit(0x4C, 0x31, 0xD0); break; // xor rax,r10
                case "<<": case ">>":
                    Emit(0x49, 0x83, 0xFA, (byte)bits); // cmp r10,width
                    RuntimeCheck(0x82, "shift count outside operand width"); // jb
                    Emit(0x4C, 0x89, 0xD1); // mov rcx,r10
                    Emit(0x48, 0xD3, operation == "<<" ? (byte)0xE0 :
                        unsigned ? (byte)0xE8 : (byte)0xF8);
                    break;
                default: throw new ArgumentException("Unknown sized bitwise operation.");
            }
            NormalizeBitwise(bits, unsigned);
        }

        public void PointerAlign(int addressSlot, bool up)
        {
            LoadSizedOperands(addressSlot);
            Emit(0x4D, 0x85, 0xD2); // test r10,r10
            RuntimeCheck(0x85, "alignment must be a nonzero power of two");
            Emit(0x4D, 0x8D, 0x5A, 0xFF); // lea r11,[r10-1]
            Emit(0x4D, 0x85, 0xDA); // test r10,r11
            RuntimeCheck(0x84, "alignment must be a nonzero power of two");
            if (up)
            {
                Emit(0x4C, 0x01, 0xD8); // add rax,r11
                RuntimeCheck(0x83, "pointer alignment overflow");
            }
            Emit(0x49, 0xF7, 0xD3); // not r11
            Emit(0x4C, 0x21, 0xD8); // and rax,r11
            RaxToValue();
        }

        public void SizedBitwiseNot(bool unsigned, int bits)
        {
            ValueToRax();
            Emit(0x48, 0xF7, 0xD0); // not rax
            NormalizeBitwise(bits, unsigned);
        }

        private void NormalizeBitwise(int bits, bool unsigned)
        {
            if (bits < 64)
            {
                byte shift = (byte)(64 - bits);
                Emit(0x48, 0xC1, 0xE0, shift); // shl rax,shift
                Emit(0x48, 0xC1, unsigned ? (byte)0xE8 : (byte)0xF8, shift); // shr/sar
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

        private readonly int[] integerFormats = new int[4];
        private int SizedFormat(bool unsigned, bool newline)
        {
            // msvcrt's I64 length modifier works on the target Windows CRT.
            int key = (unsigned ? 2 : 0) | (newline ? 1 : 0);
            if (integerFormats[key] == 0)
                integerFormats[key] = ReserveData(Encoding.ASCII.GetBytes((unsigned ? "%I64u" : "%I64d") + (newline ? "\n\0" : "\0")), 1);
            return integerFormats[key];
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
            if (bits == 0) { LoadInteger(0); return; } // Preserve negative zero.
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

        // Negative keys are disjoint from runtime keys and data offsets.
        internal IList<PeWriter.ForeignLibrary> PrepareForeignImports(IList<ForeignSignature> declarations)
        {
            var groups = new List<PeWriter.ForeignLibrary>();
            var lookup = new Dictionary<string, PeWriter.ForeignLibrary>(StringComparer.OrdinalIgnoreCase);
            int next = -1;
            foreach (ForeignSignature signature in declarations)
            {
                PeWriter.ForeignLibrary group;
                if (!lookup.TryGetValue(signature.Library, out group))
                {
                    group = new PeWriter.ForeignLibrary();
                    lookup.Add(signature.Library, group); groups.Add(group);
                }
                signature.IatOffset = next--;
                group.Signatures.Add(signature);
            }
            return groups;
        }

        // Arguments are copied before ABI registers are assigned because
        // conversions can call the tracked allocator/CRT, so all words are rooted.
        // The source must be a live tracked STL range. The small ABI values
        // are loaded exactly once. Larger ones get private 16-byte aligned
        // CRT copies (Win64 calloc alignment), not aliases of user memory.
        public int PrepareForeignAggregate(int source, int size)
        {
            LoadInteger((ulong)size);
            MachineMemoryCheck(source, false);
            if (ForeignSignature.IsRegisterAggregate(size))
            {
                MachineLoad(size * 8, false, false);
                int word = NewSlot(); StoreSlot(word); return word;
            }
            Emit(0xB9); Int32(1);
            Emit(0xBA); Int32(size);
            CallImport(PeWriter.CallocIat);
            CheckRaxNonzero("extern: aggregate temporary allocation failed");
            Emit(0xA8, 0x0F); RuntimeCheck(0x84, "extern: aggregate temporary alignment");
            int copy = SaveRax();
            LoadPointerRcx(copy); LoadPointerRdx(source);
            Emit(0x41, 0xB8); Int32(size);
            CallImport(PeWriter.MemmoveIat);
            return copy;
        }

        public void ReleaseForeignAggregate(int copy)
        {
            LoadPointerRcx(copy); CallImport(PeWriter.FreeIat);
        }

        public int PrepareForeignAggregateResult(int size)
        {
            LoadInteger((ulong)size);
            MachineAlloc();
            if (!ForeignSignature.IsRegisterAggregate(size))
            {
                ValueToRax(); Emit(0xA8, 0x0F);
                RuntimeCheck(0x84, "extern: aggregate result alignment");
                RaxToValue();
            }
            int result = NewSlot(); StoreSlot(result); return result;
        }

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
                Emit(0x80, 0x7A, 0x08, 0x06); RuntimeCheck(0x84, "extern packed byte buffer requires uint8");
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
        public void DecodeUtf16(int arraySlot, bool packedByte = false)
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
            int source = PrepareForeignBuffer(arraySlot, true, 1, "", packedByte);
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

        // Dedicated Win32 threads. The private worker ABI
        // receives an RCX pointer to the slot's first four uint64 arguments.
        // The exposed token is monotonic, never a handle or dereferenceable pointer.
        public void InitializeNativeThreads(ForeignSignature id)
        {
            CallImport(id.IatOffset);
            Emit(0x89, 0x05); DataReference(ThreadRegistry()); // store owner DWORD
        }

        private void CheckThreadOwner(ForeignSignature id)
        {
            CallImport(id.IatOffset);
            Emit(0x3B, 0x05); DataReference(ThreadRegistry());
            RuntimeCheck(0x84, "thread: lifecycle operation requires the owner thread");
        }

        public void MachineThreadId(ForeignSignature id)
        {
            CallImport(id.IatOffset);
            Emit(0x89, 0xC0); // zero-extend DWORD result
            RaxToValue();
        }

        public void MachineThreadSleep(ForeignSignature sleep)
        {
            ValueToRax();
            CompareRaxConstant(60000UL);
            RuntimeCheck(0x86, "threadSleep: milliseconds must be 0..60000");
            Emit(0x89, 0xC1); // mov ecx,eax
            CallImport(sleep.IatOffset);
            LoadInteger(0);
        }

        public void MachineThreadStart(Label thunk, int[] args, ForeignSignature id, ForeignSignature create)
        {
            if (args.Length > 4) throw new InvalidOperationException("Native thread argument limit.");
            CheckThreadOwner(id);
            int registry = ThreadRegistry();
            // Find a free slot without exposing its address as the token.
            Emit(0x48, 0x8D, 0x05); DataReference(registry + ThreadHeaderSize);
            Emit(0xBA); Int32(ThreadCapacity);
            var loop = new Label(); var found = new Label();
            Mark(loop);
            Emit(0x48, 0x83, 0x78, 0x28, 0x00); // cmp qword [rax+40],0
            JumpCondition(0x84, found);
            Emit(0x48, 0x83, 0xC0, ThreadSlotSize);
            Emit(0xFF, 0xCA); JumpCondition(0x85, loop);
            RuntimeFailure("thread: limit of 64 unjoined workers exceeded");
            Mark(found);
            int context = SaveRax();
            LoadPointerRcx(context);
            for (int i = 0; i < 4; i++)
            {
                byte offset = (byte)(i * 8);
                if (i < args.Length)
                {
                    LoadSlot(args[i]); ValueToRax();
                    Emit(0x48, 0x89, 0x41, offset);
                }
                else { Emit(0x48, 0xC7, 0x41, offset); Int32(0); }
            }
            Emit(0x48, 0xC7, 0x41, 0x20); Int32(0); // clear result
            // Never recycle a token (even if the same static slot is reused).
            Emit(0x48, 0x8B, 0x05); DataReference(registry + 8);
            Emit(0x48, 0xFF, 0xC0);
            Emit(0x48, 0x85, 0xC0);
            RuntimeCheck(0x8F, "thread: token space exhausted"); // positive, high bit reserved by sync/TCP
            Emit(0x48, 0x89, 0x05); DataReference(registry + 8);
            Emit(0x48, 0x89, 0x41, 0x28); // publish nonzero slot token
            // HANDLE CreateThread(NULL,0,entry,context,0,NULL).
            // Complete argument initialization before the worker can start.
            Emit(0x31, 0xC9, 0x31, 0xD2);
            Emit(0x4C, 0x8D, 0x05); BranchReference(thunk); // r8 = entry
            LoadR9(context);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0); // initflag
            Emit(0x48, 0xC7, 0x44, 0x24, 0x28); Int32(0); // thread id pointer
            CallImport(create.IatOffset);
            CheckRaxNonzero("thread: CreateThread failed");
            LoadPointerRcx(context);
            Emit(0x48, 0x89, 0x41, 0x30); // handle; worker never accesses it
            Emit(0x48, 0xFF, 0x05); DataReference(registry + 16); // ++live count
            Emit(0x48, 0x8B, 0x41, 0x28); RaxToValue();
        }

        public void MachineThreadWait(int token, int timeout, ForeignSignature id, ForeignSignature wait)
        {
            CheckThreadOwner(id);
            LoadPointerRcx(token); CallRaw(threadFind);
            Emit(0x48, 0x8B, 0x48, 0x30); // rcx = validated thread handle
            if (timeout < 0) Emit(0x31, 0xD2); // threadReady: poll
            else LoadPointerRdx(timeout);
            CallImport(wait.IatOffset);
            var ready = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x84, ready); // WAIT_OBJECT_0
            Emit(0x3D); Int32(258); // WAIT_TIMEOUT
            RuntimeCheck(0x84, "thread: WaitForSingleObject failed");
            LoadInteger(0); Jump(done);
            Mark(ready); LoadInteger(1);
            Mark(done);
        }

        // Only the owner can change the registry. The wait is non-alertable,
        // so one process-local snapshot suffices for all group wait sites.
        private int groupSnapshot = -1;

        public void MachineThreadGroupWait(int timeout, bool all, ForeignSignature id, ForeignSignature wait)
        {
            CheckThreadOwner(id);
            if (groupSnapshot < 0) groupSnapshot = ReserveData(new byte[ThreadCapacity * 16], 16);
            int registry = ThreadRegistry();
            int handles = groupSnapshot, tokens = handles + ThreadCapacity * 8;
            var scan = new Label(); var next = new Label(); var empty = new Label();
            var timedOut = new Label(); var done = new Label();
            Emit(0x48, 0x8D, 0x05); DataReference(registry + ThreadHeaderSize);
            Emit(0x48, 0x8D, 0x15); DataReference(handles);
            Emit(0x4C, 0x8D, 0x05); DataReference(tokens);
            Emit(0x31, 0xC9, 0x41, 0xB9); Int32(ThreadCapacity);
            Mark(scan);
            Emit(0x4C, 0x8B, 0x50, 0x28); // r10 = token, zero for an empty slot
            Emit(0x4D, 0x85, 0xD2); JumpCondition(0x84, next);
            Emit(0x4C, 0x8B, 0x58, 0x30); // r11 = handle
            Emit(0x4C, 0x89, 0x1C, 0xCA); // handles[count]
            Emit(0x4D, 0x89, 0x14, 0xC8); // tokens[count]
            Emit(0xFF, 0xC1);
            Mark(next);
            Emit(0x48, 0x83, 0xC0, ThreadSlotSize);
            Emit(0x41, 0xFF, 0xC9); JumpCondition(0x85, scan);
            Emit(0x85, 0xC9); JumpCondition(0x84, empty);
            Emit(0x41, 0xB8); Int32(all ? 1 : 0);
            if (timeout < 0) Emit(0x45, 0x31, 0xC9);
            else LoadR9(timeout);
            CallImport(wait.IatOffset);
            Emit(0x3D); Int32(258); JumpCondition(0x84, timedOut);
            // Compare the unsigned DWORD before using it as an array index.
            Emit(0x89, 0xC0);
            Emit(0x3B, 0x05); DataReference(registry + 16);
            RuntimeCheck(0x82, "thread: WaitForMultipleObjects failed");
            if (all) LoadInteger(1);
            else
            {
                Emit(0x48, 0x8D, 0x15); DataReference(tokens);
                Emit(0x48, 0x8B, 0x04, 0xC2); RaxToValue();
            }
            Jump(done);
            Mark(empty); LoadInteger(all ? 1UL : 0UL); Jump(done);
            Mark(timedOut); LoadInteger(0);
            Mark(done);
        }

        public void MachineThreadResult(int token, ForeignSignature id, ForeignSignature wait)
        {
            CheckThreadOwner(id);
            LoadPointerRcx(token); CallRaw(threadFind);
            int context = SaveRax();
            Emit(0x48, 0x8B, 0x48, 0x30);
            Emit(0xBA); Int32(-1);
            CallImport(wait.IatOffset);
            Emit(0x85, 0xC0); RuntimeCheck(0x84, "thread: result wait failed");
            LoadPointerRcx(context);
            Emit(0xF2, 0x0F, 0x10, 0x41, 0x20);
        }

        public void MachineThreadJoin(int token, ForeignSignature id)
        {
            CheckThreadOwner(id);
            LoadPointerRcx(token); CallRaw(threadFind);
            Emit(0x48, 0x89, 0xC1); CallRaw(threadJoinSlot);
            PollAfterJoin();
        }

        public void MachineThreadJoinAll(ForeignSignature id)
        {
            CheckThreadOwner(id);
            CallRaw(threadJoinAll);
            PollAfterJoin();
        }

        public void MachineThreadCount(ForeignSignature id)
        {
            CheckThreadOwner(id);
            Emit(0x48, 0x8B, 0x05); DataReference(ThreadRegistry() + 16);
            RaxToValue();
        }

        // DWORD WINAPI entry(void *context), Win64. The worker has no CRT
        // dependencies. Its uint64 result is recorded separately; the OS
        // thread exit status is zero when it returns normally.
        public void EmitNativeThreadEntry(Label thunk, Label target)
        {
            Mark(thunk); BeginFrame(false);
            int context = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(context);
            CallRaw(target);
            LoadPointerRcx(context);
            Emit(0xF2, 0x0F, 0x11, 0x41, 0x20); // movsd [rcx+32],xmm0
            Emit(0x31, 0xC0);
            EndFrame(false);
        }

        public void EmitNativeThreadRuntime(ForeignSignature wait, ForeignSignature close)
        {
            int registry = ThreadRegistry();

            // RCX=token, RAX=slot. Owner has already been checked. Lookup
            // by identity before any OS handle use; stale tokens are fatal.
            Mark(threadFind); BeginFrame(false);
            Emit(0x48, 0x85, 0xC9);
            RuntimeCheck(0x85, "thread: invalid or consumed token");
            Emit(0x48, 0x8D, 0x05); DataReference(registry + ThreadHeaderSize);
            Emit(0xBA); Int32(ThreadCapacity);
            var scan = new Label(); var found = new Label();
            Mark(scan);
            Emit(0x48, 0x39, 0x48, 0x28);
            JumpCondition(0x84, found);
            Emit(0x48, 0x83, 0xC0, ThreadSlotSize);
            Emit(0xFF, 0xCA); JumpCondition(0x85, scan);
            RuntimeFailure("thread: invalid or consumed token");
            Mark(found); EndFrame(false);

            // RCX=live slot. Join first, then close exactly once. The result
            // is read only after the Windows thread object is signaled.
            Mark(threadJoinSlot); BeginFrame(false);
            int context = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(context);
            Emit(0x48, 0x8B, 0x49, 0x30);
            Emit(0xBA); Int32(-1); // INFINITE
            CallImport(wait.IatOffset);
            Emit(0x85, 0xC0); RuntimeCheck(0x84, "thread: join failed");
            LoadPointerRcx(context);
            Emit(0x48, 0x8B, 0x49, 0x30);
            CallImport(close.IatOffset);
            Emit(0x85, 0xC0); RuntimeCheck(0x85, "thread: CloseHandle failed");
            LoadPointerRcx(context);
            Emit(0xF2, 0x0F, 0x10, 0x41, 0x20); // uint64 payload in XMM0
            Emit(0x48, 0xC7, 0x41, 0x28); Int32(0);
            Emit(0x48, 0xC7, 0x41, 0x30); Int32(0);
            Emit(0x48, 0xFF, 0x0D); DataReference(registry + 16); // --live count
            EndFrame(false);

            // Owner-only join-all; no worker can create new slots. The
            // cursor, remaining count and joined count survive arbitrary waits.
            Mark(threadJoinAll); BeginFrame(false);
            Emit(0x48, 0x8D, 0x05); DataReference(registry + ThreadHeaderSize);
            int cursor = SaveRax();
            LoadInteger(ThreadCapacity);
            int remaining = NewSlot(); StoreSlot(remaining);
            LoadInteger(0);
            int joined = NewSlot(); StoreSlot(joined);
            var next = new Label(); var skip = new Label();
            Mark(next);
            LoadPointerRcx(cursor);
            Emit(0x48, 0x83, 0x79, 0x28, 0x00);
            JumpCondition(0x84, skip);
            CallRaw(threadJoinSlot);
            Emit(0x48, 0xFF, 0x84, 0x24); Int32(joined);
            Mark(skip);
            Emit(0x48, 0x83, 0x84, 0x24); Int32(cursor); Emit(ThreadSlotSize);
            Emit(0x48, 0xFF, 0x8C, 0x24); Int32(remaining);
            JumpCondition(0x85, next);
            LoadSlot(joined); EndFrame(false);
        }

        // Mutations belong to the thread owner and are only allowed when
        // every dedicated worker has been joined (including finished ones).
        // Thus no other supported caller can race a table mutation or close.
        private void CheckSyncMutation(ForeignSignature id)
        {
            CheckThreadOwner(id);
            Emit(0x48, 0x8B, 0x05); DataReference(ThreadRegistry() + 16);
            Emit(0x48, 0x85, 0xC0);
            RuntimeCheck(0x84, "sync: create/close requires all threads joined");
        }

        public void MachineSyncCreate(int kind, int first, int second, ForeignSignature id, ForeignSignature create)
        {
            CheckSyncMutation(id);
            if (kind == 2)
            {
                LoadSlot(second); ValueToRax();
                CheckRaxNonzero("semaphoreCreate: maximum must be positive");
                CompareRaxConstant(2147483647UL);
                RuntimeCheck(0x86, "semaphoreCreate: maximum exceeds LONG");
                LoadSlot(first); ValueToRax();
                Emit(0x48, 0x3B, 0x84, 0x24); Int32(second);
                RuntimeCheck(0x86, "semaphoreCreate: initial exceeds maximum");
            }
            int registry = SyncRegistry();
            Emit(0x48, 0x8D, 0x05); DataReference(registry + SyncHeaderSize);
            Emit(0xBA); Int32(SyncCapacity);
            var scan = new Label(); var found = new Label();
            Mark(scan);
            Emit(0x48, 0x83, 0x38, 0x00); // cmp qword [rax],0
            JumpCondition(0x84, found);
            Emit(0x48, 0x83, 0xC0, SyncSlotSize);
            Emit(0xFF, 0xCA); JumpCondition(0x85, scan);
            RuntimeFailure("sync: limit of 64 live objects exceeded");
            Mark(found);
            int context = SaveRax();
            LoadPointerRcx(context);
            Emit(0x48, 0xC7, 0x41, 0x10); Int32(kind);

            // Allocate an opaque high-bit-tagged token, without wrap/reuse.
            Emit(0x48, 0x8B, 0x05); DataReference(registry);
            Emit(0x48, 0xFF, 0xC0);
            CompareRaxConstant(0x2FFFFFFFFFFFFFFFUL); // reserve 0xB for shared views
            RuntimeCheck(0x86, "sync: token space exhausted");
            Emit(0x48, 0x89, 0x05); DataReference(registry);
            Emit(0x48, 0x0F, 0xBA, 0xE8, 0x3F); // bts rax,63
            Emit(0x48, 0x89, 0x01); // slot token

            // Unnamed, noninheritable, process-local Win32 objects.
            // CreateEventW(NULL, manualReset, initialState, NULL)
            // CreateSemaphoreW(NULL, initial, max, NULL)
            // CreateMutexW(NULL, FALSE, NULL)
            Emit(0x31, 0xC9);
            if (kind == 3) Emit(0x31, 0xD2, 0x45, 0x31, 0xC0);
            else { LoadPointerRdx(first); LoadR8(second); }
            Emit(0x45, 0x31, 0xC9);
            CallImport(create.IatOffset);
            CheckRaxNonzero("sync: Win32 object creation failed");
            LoadPointerRcx(context);
            Emit(0x48, 0x89, 0x41, 0x08); // slot handle
            Emit(0x48, 0xFF, 0x05); DataReference(registry + 8);
            Emit(0x48, 0x8B, 0x01); RaxToValue();
        }

        // The shared lookup routine never fails through the CRT. By
        // returning zero on a miss, the caller emits a guard appropriate
        // to its frame (Win32-only diagnostic inside dedicated workers).
        private void LoadSyncObject(int token, int expectedKind)
        {
            LoadPointerRcx(token); CallRaw(syncFind);
            CheckRaxNonzero("sync: invalid or closed token");
            if (expectedKind != 0)
            {
                Emit(0x48, 0x83, 0x78, 0x10, (byte)expectedKind);
                RuntimeCheck(0x84, "sync: incompatible object kind");
            }
        }

        public void MachineSyncWait(int token, int timeout, ForeignSignature wait)
        {
            LoadSyncObject(token, 0);
            Emit(0x48, 0x8B, 0x48, 0x08); // rcx = OS handle
            if (timeout < 0) Emit(0x31, 0xD2);
            else LoadPointerRdx(timeout);
            CallImport(wait.IatOffset);
            var signaled = new Label(); var timedOut = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x84, signaled); // WAIT_OBJECT_0
            Emit(0x3D); Int32(258); JumpCondition(0x84, timedOut); // WAIT_TIMEOUT
            Emit(0x3D); Int32(128); // WAIT_ABANDONED (mutex acquired)
            RuntimeCheck(0x84, "sync: WaitForSingleObject failed");
            LoadInteger(2); Jump(done);
            Mark(signaled); LoadInteger(1); Jump(done);
            Mark(timedOut); LoadInteger(0);
            Mark(done);
        }

        public void MachineSyncSignal(int token, int kind, ForeignSignature signal)
        {
            LoadSyncObject(token, kind);
            Emit(0x48, 0x8B, 0x48, 0x08);
            CallImport(signal.IatOffset);
            CheckEaxNonzero(kind == 3 ? "mutexRelease: caller does not own mutex or Win32 failure" :
                "event: SetEvent/ResetEvent failed");
            LoadInteger(1);
        }

        public void MachineSemaphoreRelease(int token, int amount, ForeignSignature release)
        {
            LoadSlot(amount); ValueToRax();
            CheckRaxNonzero("semaphoreRelease: count must be positive");
            CompareRaxConstant(2147483647UL);
            RuntimeCheck(0x86, "semaphoreRelease: count exceeds LONG");
            LoadSyncObject(token, 2);
            Emit(0x48, 0x8B, 0x48, 0x08);
            LoadPointerRdx(amount);
            int previous = NewSlot();
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(previous); // r8 = LONG*
            CallImport(release.IatOffset);
            CheckEaxNonzero("semaphoreRelease: maximum exceeded or Win32 failure");
            Emit(0x8B, 0x84, 0x24); Int32(previous); // zero-extend LONG result
            RaxToValue();
        }

        public void MachineSyncClose(int token, ForeignSignature id)
        {
            CheckSyncMutation(id);
            LoadSyncObject(token, 0);
            Emit(0x48, 0x89, 0xC1); CallRaw(syncCloseSlot);
            LoadInteger(1);
        }

        public void MachineSyncCloseAll(ForeignSignature id)
        {
            CheckSyncMutation(id);
            CallRaw(syncCloseAll);
        }

        public void MachineSyncCount(ForeignSignature id)
        {
            CheckThreadOwner(id);
            Emit(0x48, 0x8B, 0x05); DataReference(SyncRegistry() + 8);
            RaxToValue();
        }

        public void MachinePerformanceClock(ForeignSignature query, bool frequency)
        {
            int word = NewSlot();
            Emit(0x48, 0x8D, 0x8C, 0x24); Int32(word); // LARGE_INTEGER*
            CallImport(query.IatOffset);
            CheckEaxNonzero("clock: QueryPerformanceCounter/Frequency failed");
            LoadSlot(word); ValueToRax();
            Emit(0x48, 0x85, 0xC0);
            RuntimeCheck(frequency ? (byte)0x8F : (byte)0x89, "clock: counter/frequency out of range");
            RaxToValue();
        }

        public void EmitSyncRuntime(ForeignSignature close)
        {
            int registry = SyncRegistry();

            // Immutable during dedicated workers' lifetime: RCX=token,
            // RAX=slot or zero. No allocation, no imports, no failure calls.
            Mark(syncFind); BeginFrame(false);
            var scan = new Label(); var found = new Label(); var miss = new Label();
            Emit(0x48, 0x89, 0xC8, 0x48, 0xC1, 0xE8, 0x3E, 0x83, 0xF8, 0x02);
            JumpCondition(0x85, miss); // require top token bits 10
            Emit(0x48, 0x8D, 0x05); DataReference(registry + SyncHeaderSize);
            Emit(0xBA); Int32(SyncCapacity);
            Mark(scan);
            Emit(0x48, 0x39, 0x08); // cmp [rax],rcx
            JumpCondition(0x84, found);
            Emit(0x48, 0x83, 0xC0, SyncSlotSize);
            Emit(0xFF, 0xCA); JumpCondition(0x85, scan);
            Mark(miss); Emit(0x31, 0xC0);
            Mark(found); EndFrame(false);

            // Owner-only, after all workers joined. Each handle closes once.
            Mark(syncCloseSlot); BeginFrame(false);
            int context = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(context);
            Emit(0x48, 0x8B, 0x49, 0x08);
            CallImport(close.IatOffset);
            CheckEaxNonzero("sync: CloseHandle failed");
            LoadPointerRcx(context);
            Emit(0x48, 0xC7, 0x01); Int32(0);
            Emit(0x48, 0xC7, 0x41, 0x08); Int32(0);
            Emit(0x48, 0xC7, 0x41, 0x10); Int32(0);
            Emit(0x48, 0xFF, 0x0D); DataReference(registry + 8);
            EndFrame(false);

            Mark(syncCloseAll); BeginFrame(false);
            Emit(0x48, 0x8D, 0x05); DataReference(registry + SyncHeaderSize);
            int cursor = SaveRax();
            LoadInteger(SyncCapacity);
            int remaining = NewSlot(); StoreSlot(remaining);
            LoadInteger(0);
            int closed = NewSlot(); StoreSlot(closed);
            var next = new Label(); var skip = new Label();
            Mark(next);
            LoadPointerRcx(cursor);
            Emit(0x48, 0x83, 0x39, 0x00);
            JumpCondition(0x84, skip);
            CallRaw(syncCloseSlot);
            Emit(0x48, 0xFF, 0x84, 0x24); Int32(closed);
            Mark(skip);
            Emit(0x48, 0x83, 0x84, 0x24); Int32(cursor); Emit(SyncSlotSize);
            Emit(0x48, 0xFF, 0x8C, 0x24); Int32(remaining);
            JumpCondition(0x85, next);
            LoadSlot(closed); EndFrame(false);
        }

        // Owner-only Winsock IPv4/IPv6 TCP/UDP registry (64 sockets total).
        // Header: sequence (0), TCP live count (8), shared DWORD last error
        // (16), padding, UDP live count (24). Each 64-byte slot:
        // token (0), SOCKET (8), kind DWORD (16: 1 TCP, 2 UDP), sender-valid
        // DWORD (20), last UDP IPv4 address DWORD (24), port DWORD (28),
        // family DWORD (32: AF_INET=2, AF_INET6=23), padding, and
        // last UDP IPv6 endpoint record (40..63).
        private const int TcpCapacity = 64, TcpSlotSize = 64, TcpHeaderSize = 32;
        private const int Ipv6EndpointSize = 24, Ipv6SockaddrSize = 28;
        private int tcpRegistry = -1;
        private readonly Label tcpFind = new Label();
        private readonly Label tcpCloseSlot = new Label();
        private readonly Label tcpCloseAll = new Label();

        private int TcpRegistry()
        {
            if (tcpRegistry < 0)
                tcpRegistry = ReserveData(new byte[TcpHeaderSize + TcpCapacity * TcpSlotSize], 16);
            return tcpRegistry;
        }

        public void InitializeTcp(ForeignSignature startup)
        {
            // WSADATA is 408 bytes on Win64. Reserve an aligned 512-byte
            // writable region to avoid depending on the caller's locals.
            int data = ReserveData(new byte[512], 16);
            Emit(0xB9); Int32(0x0202);
            Emit(0x48, 0x8D, 0x15); DataReference(data);
            CallImport(startup.IatOffset);
            CheckEaxZero("tcp: WSAStartup failed");
            Emit(0x0F, 0xB7, 0x05); DataReference(data);
            Emit(0x3D); Int32(0x0202);
            RuntimeCheck(0x84, "tcp: Winsock 2.2 required");
        }

        public void FinishTcp(ForeignSignature cleanup)
        {
            CallImport(cleanup.IatOffset);
            CheckEaxZero("tcp: WSACleanup failed");
        }

        public void MachineIpv4(int[] octets)
        {
            // Host-order 0xAABBCCDD, exact uint32, independent of Winsock.
            Emit(0x8B, 0x84, 0x24); Int32(octets[0]);
            for (int i = 1; i < 4; i++)
            {
                Emit(0xC1, 0xE0, 0x08); // shl eax,8
                Emit(0x0B, 0x84, 0x24); Int32(octets[i]);
            }
            RaxToValue();
        }

        // Private scope of a network worker. R15 is nonvolatile in the Win64 ABI.
        // Only numeric, rootless worker functions and their private socket
        // helpers use this register. No arbitrary callbacks can run here.
        private const int WorkerData = TcpHeaderSize + TcpCapacity * TcpSlotSize;
        private const int WorkerBytes = 65536;
        private int savedNetworkRegister;
        private bool workerNet;

        public void BeginWorkerNetwork(ForeignSignature alloc)
        {
            if (!nativeThreadFrame || workerNet) throw new InvalidOperationException();
            workerNet = true;
            savedNetworkRegister = NewVariableSlot();
            Emit(0x4C, 0x89, 0xBC, 0x24); Int32(savedNetworkRegister);
            Emit(0x31, 0xC9, 0xBA); Int32(WorkerData + WorkerBytes);
            Emit(0x41, 0xB8); Int32(0x3000); // MEM_COMMIT | MEM_RESERVE
            Emit(0x41, 0xB9); Int32(4); // PAGE_READWRITE
            CallImport(alloc.IatOffset);
            CheckRaxNonzero("thread: network allocation failed");
            Emit(0x49, 0x89, 0xC7); // r15 = zeroed registry
        }

        public void EndWorkerNetwork(ForeignSignature free)
        {
            int result = NewSlot(); StoreSlot(result);
            Emit(0x31, 0xC9); CallRaw(workerCloseAll);
            Emit(0x4C, 0x89, 0xF9, 0x31, 0xD2, 0x41, 0xB8); Int32(0x8000);
            CallImport(free.IatOffset);
            Emit(0x85, 0xC0); RuntimeCheck(0x85, "thread: network release failed");
            Emit(0x4C, 0x8B, 0xBC, 0x24); Int32(savedNetworkRegister);
            LoadSlot(result);
            workerNet = false;
        }

        public void WorkerNetworkBuffer(bool capacity)
        {
            if (!workerNet) throw new CompilerException("Native: threadNetBuffer and threadNetCapacity require a threadStart worker.", 0);
            if (capacity) LoadInteger(WorkerBytes);
            else { Emit(0x49, 0x8D, 0x87); Int32(WorkerData); RaxToValue(); }
        }

        private void CheckNetworkRange(int address)
        {
            if (!workerNet) { MachineMemoryCheck(address, false); return; }
            if (HasWorkerMemory)
            {
                int length = NewSlot(); StoreSlot(length);
                WorkerMemoryCall(10, address, length);
                return;
            }
            // XMM0 contains length. Check unsigned offset first, then remaining
            // bytes, so neither ptr+len nor the caller's address can wrap.
            ValueToRax();
            LoadPointerRcx(address);
            Emit(0x49, 0x8D, 0x97); Int32(WorkerData); // rdx = buffer
            Emit(0x48, 0x29, 0xD1, 0xBA); Int32(WorkerBytes);
            Emit(0x48, 0x39, 0xD1);
            RuntimeCheck(0x82, "thread: expected an address inside threadNetBuffer");
            Emit(0x48, 0x29, 0xCA, 0x48, 0x39, 0xD0);
            RuntimeCheck(0x86, "thread: range exceeds threadNetBuffer");
            LoadSlot(address);
        }

        private void SocketTableStart()
        {
            if (workerNet) Emit(0x49, 0x8D, 0x47, TcpHeaderSize);
            else { Emit(0x48, 0x8D, 0x05); DataReference(TcpRegistry() + TcpHeaderSize); }
        }

        private void SocketCountChange(int offset, bool increment)
        {
            if (workerNet) Emit(0x49, 0xFF, increment ? (byte)0x47 : (byte)0x4F, (byte)offset);
            else
            {
                Emit(0x48, 0xFF, increment ? (byte)0x05 : (byte)0x0D);
                DataReference(TcpRegistry() + offset);
            }
        }

        private readonly Label workerFind = new Label(), workerCloseSlot = new Label(),
            workerCloseAll = new Label(), workerPoll = new Label();

        private void ClearWorkerSocketError()
        {
            Emit(0x31, 0xD2, 0x41, 0x89, 0x57, 0x10);
        }

        private void TcpClearError()
        {
            // Preserve RAX (socket/byte count from the previous call).
            if (workerNet) { ClearWorkerSocketError(); return; }
            Emit(0x31, 0xD2, 0x89, 0x15); DataReference(TcpRegistry() + 16);
        }

        private void TcpSaveError(ForeignSignature error)
        {
            // Must be the next imported call after the failed Winsock call.
            CallImport(error.IatOffset);
            if (workerNet) Emit(0x41, 0x89, 0x47, 0x10);
            else { Emit(0x89, 0x05); DataReference(TcpRegistry() + 16); }
        }

        private void TcpBoolResult(ForeignSignature error)
        {
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x85, failed);
            TcpClearError(); LoadInteger(1); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(0);
            Mark(done);
        }

        private int TcpFreeSlot()
        {
            SocketTableStart();
            Emit(0xBA); Int32(TcpCapacity);
            var scan = new Label(); var found = new Label();
            Mark(scan);
            Emit(0x48, 0x83, 0x38, 0x00);
            JumpCondition(0x84, found);
            Emit(0x48, 0x83, 0xC0, TcpSlotSize);
            Emit(0xFF, 0xCA); JumpCondition(0x85, scan);
            RuntimeFailure("tcp: limit of 64 live sockets exceeded");
            Mark(found);
            return SaveRax();
        }

        private void TcpPublish(int context, ForeignSignature error, int kind = 1, int family = 2, int familySlot = -1)
        {
            var failed = new Label(); var done = new Label();
            Emit(0x48, 0x83, 0xF8, 0xFF); // INVALID_SOCKET == UINT64_MAX, not zero
            JumpCondition(0x84, failed);
            LoadPointerRcx(context);
            Emit(0x48, 0x89, 0x41, 0x08);
            Emit(0x48, 0xC7, 0x41, 0x10); Int32(kind);
            Emit(0x48, 0xC7, 0x41, 0x18); Int32(0);
            if (familySlot < 0) { Emit(0xBA); Int32(family); }
            else { Emit(0x8B, 0x94, 0x24); Int32(familySlot); }
            Emit(0x48, 0x89, 0x51, 0x20); // family DWORD + zero padding
            for (int offset = 40; offset < TcpSlotSize; offset += 8)
            { Emit(0x48, 0xC7, 0x41, (byte)offset); Int32(0); }
            // One process-wide sequence prevents cross-thread and stale aliases.
            Emit(0xB8); Int32(1);
            Emit(0xF0, 0x48, 0x0F, 0xC1, 0x05); DataReference(TcpRegistry()); // lock xadd
            Emit(0x48, 0xFF, 0xC0);
            CompareRaxConstant(0x0FFFFFFFFFFFFFFFUL);
            RuntimeCheck(0x86, "tcp: token space exhausted");
            Emit(0x48, 0x0F, 0xBA, 0xE8, 0x3E, 0x48, 0x0F, 0xBA, 0xE8, 0x3F);
            Emit(0x48, 0x89, 0x01);
            SocketCountChange(kind == 2 ? 24 : 8, true);
            TcpClearError(); RaxToValue(); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(0);
            Mark(done);
        }

        // Resolve the full SOCKET, which may be zero. Only the token
        // lookup result (record pointer) is tested for nonzero.
        private void LoadTcpSocket(int token, ForeignSignature owner, int kind = 1, int family = 0)
        {
            if (!workerNet) CheckThreadOwner(owner);
            LoadPointerRcx(token); CallRaw(workerNet ? workerFind : tcpFind);
            CheckRaxNonzero("tcp: invalid or closed token");
            if (kind != 0)
            {
                Emit(0x83, 0x78, 0x10, (byte)kind);
                RuntimeCheck(0x84, "network: incompatible socket kind");
            }
            if (family != 0)
            {
                Emit(0x83, 0x78, 0x20, (byte)family);
                RuntimeCheck(0x84, "network: incompatible address family");
            }
            Emit(0x48, 0x8B, 0x48, 0x08);
        }

        public void MachineTcpOpen(ForeignSignature owner, ForeignSignature open, ForeignSignature error, int kind = 1, int family = 2)
        {
            if (!workerNet) CheckThreadOwner(owner);
            int context = TcpFreeSlot();
            // WSASocketW(AF_INET/AF_INET6, SOCK_STREAM/DGRAM, IPPROTO_TCP/UDP, NULL, 0,
            // WSA_FLAG_NO_HANDLE_INHERIT | WSA_FLAG_OVERLAPPED).
            // Blocking calls remain synchronous; the overlapped attribute
            // is required for SO_RCVTIMEO/SO_SNDTIMEO to work.
            Emit(0xB9); Int32(family);
            Emit(0xBA); Int32(kind == 2 ? 2 : 1);
            Emit(0x41, 0xB8); Int32(kind == 2 ? 17 : 6);
            Emit(0x45, 0x31, 0xC9);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x28); Int32(0x81);
            CallImport(open.IatOffset);
            TcpPublish(context, error, kind, family);
        }

        public void MachineTcpAccept(int token, ForeignSignature owner, ForeignSignature accept, ForeignSignature error)
        {
            if (!workerNet) CheckThreadOwner(owner);
            int context = TcpFreeSlot();
            LoadTcpSocket(token, owner);
            // accept inherits the listener's family, including dual-stack sockets.
            int family = NewSlot();
            Emit(0x8B, 0x50, 0x20);
            Emit(0x48, 0x89, 0x94, 0x24); Int32(family);
            Emit(0x31, 0xD2, 0x45, 0x31, 0xC0); // no peer sockaddr requested
            CallImport(accept.IatOffset);
            TcpPublish(context, error, 1, 2, family);
        }

        private int TcpSockaddr(int bytes = 16)
        {
            int address = NewSlot(); ClearNamedRoot(address);
            for (int i = 8; i < bytes; i += 8)
            {
                int word = NewSlot(); ClearNamedRoot(word);
            }
            return address;
        }

        private int TcpMakeAddress(int ip, int port)
        {
            int address = TcpSockaddr();
            // sockaddr_in layout: little-endian family, network-order
            // uint16 port and uint32 address, then eight zero bytes.
            Emit(0x66, 0xC7, 0x84, 0x24); Int32(address); Emit(0x02, 0x00);
            Emit(0x8B, 0x84, 0x24); Int32(port);
            Emit(0x66, 0xC1, 0xC0, 0x08); // rol ax,8
            Emit(0x66, 0x89, 0x84, 0x24); Int32(address + 2);
            Emit(0x8B, 0x84, 0x24); Int32(ip);
            Emit(0x0F, 0xC8); // bswap eax
            Emit(0x89, 0x84, 0x24); Int32(address + 4);
            return address;
        }

        // Public IPv6 endpoint record: 16 address bytes in network order,
        // host uint16 port, zero uint16 reserved, host uint32 scope ID.
        // This is not a cast of sockaddr_in6, whose layout is 28 bytes.
        private void CheckIpv6EndpointBuffer(int endpoint)
        {
            LoadInteger(Ipv6EndpointSize);
            CheckNetworkRange(endpoint);
        }

        private void CopyIpv6Endpoint()
        {
            // RCX=source, RDX=destination (nonoverlapping private output).
            for (int offset = 0; offset < Ipv6EndpointSize; offset += 8)
                Emit(0x48, 0x8B, 0x41, (byte)offset, 0x48, 0x89, 0x42, (byte)offset);
        }

        private void WriteIpv6Endpoint()
        {
            // RCX=sockaddr_in6, RDX=24-byte endpoint. Keep RCX and RDX.
            Emit(0x4C, 0x8B, 0x41, 0x08, 0x4C, 0x89, 0x02);
            Emit(0x4C, 0x8B, 0x41, 0x10, 0x4C, 0x89, 0x42, 0x08);
            Emit(0x44, 0x0F, 0xB7, 0x41, 0x02); // movzx r8d,word [rcx+2]
            Emit(0x66, 0x41, 0xC1, 0xC0, 0x08, 0x44, 0x89, 0x42, 0x10);
            Emit(0x44, 0x8B, 0x41, 0x18, 0x44, 0x89, 0x42, 0x14);
        }

        private void CheckSocketAddress(int address, int length, bool ipv6)
        {
            Emit(0x83, 0xBC, 0x24); Int32(length); Emit(ipv6 ? (byte)Ipv6SockaddrSize : (byte)16);
            RuntimeCheck(0x84, "network: unexpected endpoint length");
            Emit(0x66, 0x83, 0xBC, 0x24); Int32(address); Emit(ipv6 ? (byte)23 : (byte)2);
            RuntimeCheck(0x84, "network: unexpected endpoint family");
        }

        private int MakeIpv6Sockaddr(int endpoint)
        {
            CheckIpv6EndpointBuffer(endpoint);
            int address = TcpSockaddr(32);
            LoadPointerRdx(endpoint);
            Emit(0x66, 0x83, 0x7A, 0x12, 0x00); // reserved word must be zero
            RuntimeCheck(0x84, "ipv6: endpoint reserved word must be zero");
            Emit(0x66, 0xC7, 0x84, 0x24); Int32(address); Emit(0x17, 0);
            Emit(0x0F, 0xB7, 0x42, 0x10, 0x66, 0xC1, 0xC0, 0x08);
            Emit(0x66, 0x89, 0x84, 0x24); Int32(address + 2);
            // sin6_flowinfo at offset 4 remains zero.
            Emit(0x48, 0x8B, 0x02, 0x48, 0x89, 0x84, 0x24); Int32(address + 8);
            Emit(0x48, 0x8B, 0x42, 0x08, 0x48, 0x89, 0x84, 0x24); Int32(address + 16);
            Emit(0x8B, 0x42, 0x14, 0x89, 0x84, 0x24); Int32(address + 24);
            return address;
        }

        public void MachineIpv6Parse(int text, int port, int scope, int endpoint,
            ForeignSignature owner, ForeignSignature parse, ForeignSignature error)
        {
            if (!workerNet) CheckThreadOwner(owner);
            CheckIpv6EndpointBuffer(endpoint);
            int scratch = TcpSockaddr(Ipv6EndpointSize);
            Emit(0xB9); Int32(23);
            LoadPointerRdx(text);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(scratch);
            CallImport(parse.IatOffset);
            var invalid = new Label(); var failed = new Label(); var done = new Label();
            Emit(0x83, 0xF8, 0x01); JumpCondition(0x85, failed);
            Emit(0x8B, 0x84, 0x24); Int32(port);
            Emit(0x89, 0x84, 0x24); Int32(scratch + 16);
            Emit(0x8B, 0x84, 0x24); Int32(scope);
            Emit(0x89, 0x84, 0x24); Int32(scratch + 20);
            Emit(0x48, 0x8D, 0x8C, 0x24); Int32(scratch);
            LoadPointerRdx(endpoint);
            CopyIpv6Endpoint();
            TcpClearError(); LoadInteger(1); Jump(done);
            Mark(failed);
            // InetPtonW returns 0 for invalid syntax, -1 for an API error.
            Emit(0x85, 0xC0); JumpCondition(0x84, invalid);
            TcpSaveError(error); LoadInteger(0); Jump(done);
            Mark(invalid);
            Emit(0xB8); Int32(10022); // WSAEINVAL, stable for invalid address text
            if (workerNet) Emit(0x41, 0x89, 0x47, 0x10);
            else { Emit(0x89, 0x05); DataReference(TcpRegistry() + 16); }
            LoadInteger(0);
            Mark(done);
        }

        public void MachineIpv6Text(int endpoint, ForeignSignature owner, ForeignSignature format, ForeignSignature error)
        {
            if (!workerNet) CheckThreadOwner(owner);
            CheckIpv6EndpointBuffer(endpoint);
            // INET6_ADDRSTRLEN = 46 UTF-16 code units including NUL.
            int wide = TcpSockaddr(96);
            Emit(0xB9); Int32(23);
            LoadPointerRdx(endpoint);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(wide);
            Emit(0x41, 0xB9); Int32(46);
            CallImport(format.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, failed);
            // The formatted address is ASCII and therefore <=46 UTF-8 bytes
            // including its NUL. Allocate a normal GC-owned STL string.
            Emit(0xB9); Int32(46); AllocateString();
            int result = SaveRax();
            Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x28); Int32(46);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x30); Int32(0);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x38); Int32(0);
            Emit(0xB9); Int32(65001);
            Emit(0x31, 0xD2);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(wide);
            Emit(0x41, 0xB9); Int32(-1);
            CallImport(PeWriter.WideCharToMultiByteIat);
            CheckEaxNonzero("ipv6: address text conversion failed");
            TcpClearError(); LoadSlot(result); Jump(done);
            Mark(failed); TcpSaveError(error); LoadString("");
            Mark(done);
        }

        public void MachineSocketFamily(int token, ForeignSignature owner)
        {
            LoadTcpSocket(token, owner, 0);
            Emit(0x83, 0x78, 0x20, 0x17); // compare family with AF_INET6
            Emit(0xB8); Int32(4);
            Emit(0xBA); Int32(6);
            Emit(0x0F, 0x44, 0xC2); // cmove eax,edx
            RaxToValue();
        }

        public void MachineIpv6AddressOperation(int token, int endpoint,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, int kind)
        {
            if (!workerNet) CheckThreadOwner(owner);
            int address = MakeIpv6Sockaddr(endpoint);
            LoadTcpSocket(token, owner, kind, 23);
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(address);
            Emit(0x41, 0xB8); Int32(Ipv6SockaddrSize);
            CallImport(operation.IatOffset);
            TcpBoolResult(error);
        }

        public void MachineIpv6Endpoint(int token, int endpoint,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, int kind)
        {
            if (!workerNet) CheckThreadOwner(owner);
            CheckIpv6EndpointBuffer(endpoint);
            int address = TcpSockaddr(32), length = NewSlot();
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(length); Int32(Ipv6SockaddrSize);
            LoadTcpSocket(token, owner, kind, 23);
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(address);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(length);
            CallImport(operation.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x85, failed);
            CheckSocketAddress(address, length, true);
            Emit(0x48, 0x8D, 0x8C, 0x24); Int32(address);
            LoadPointerRdx(endpoint);
            WriteIpv6Endpoint();
            TcpClearError(); LoadInteger(1); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(0);
            Mark(done);
        }

        public void MachineUdpSender6(int token, int endpoint, ForeignSignature owner)
        {
            if (!workerNet) CheckThreadOwner(owner);
            CheckIpv6EndpointBuffer(endpoint);
            LoadTcpSocket(token, owner, 2, 23);
            var absent = new Label(); var done = new Label();
            Emit(0x83, 0x78, 0x14, 0); JumpCondition(0x84, absent);
            Emit(0x48, 0x8D, 0x48, 0x28); // RCX=private 24-byte sender record
            LoadPointerRdx(endpoint); CopyIpv6Endpoint();
            LoadInteger(1); Jump(done);
            Mark(absent); LoadInteger(0);
            Mark(done);
        }

        public void MachineTcpAddressOperation(int token, int ip, int port,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, int kind = 1)
        {
            int address = TcpMakeAddress(ip, port);
            LoadTcpSocket(token, owner, kind, 2);
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(address);
            Emit(0x41, 0xB8); Int32(16);
            CallImport(operation.IatOffset);
            TcpBoolResult(error);
        }

        public void MachineTcpControl(int token, int argument, bool listen,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error)
        {
            LoadSlot(argument); ValueToRax();
            if (listen) CheckRaxNonzero("tcpListen: backlog must be positive");
            CompareRaxConstant(listen ? 2147483647UL : 2UL);
            RuntimeCheck(0x86, listen ? "tcpListen: backlog exceeds INT_MAX" : "tcpShutdown: invalid direction");
            LoadTcpSocket(token, owner);
            LoadPointerRdx(argument);
            CallImport(operation.IatOffset);
            TcpBoolResult(error);
        }

        private void CheckSocketTransfer(int buffer, int count, int kind, bool send)
        {
            LoadSlot(count); ValueToRax();
            // A zero-byte UDP send is a valid empty datagram. Require an
            // actual live pointer even for zero length; receives need space.
            if (kind == 1 || !send)
                CheckRaxNonzero(kind == 2 ? "udp: receive length must be positive" : "tcp: transfer length must be positive");
            CompareRaxConstant(kind == 2 ? 65507UL : 2147483647UL);
            RuntimeCheck(0x86, kind == 2 ? "udp: length exceeds 65507" : "tcp: transfer length exceeds INT_MAX");
            LoadSlot(count); CheckNetworkRange(buffer);
        }

        public void MachineTcpTransfer(int token, int buffer, int count,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, int kind = 1, bool send = false)
        {
            if (!workerNet) CheckThreadOwner(owner);
            CheckSocketTransfer(buffer, count, kind, send);
            LoadTcpSocket(token, owner, kind);
            if (kind == 2 && !send)
            {
                // Only recvfrom establishes fresh sender metadata.
                Emit(0xC7, 0x40, 0x14); Int32(0);
            }
            LoadPointerRdx(buffer); LoadR8(count);
            Emit(0x45, 0x31, 0xC9); // flags=0
            CallImport(operation.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x88, failed);
            TcpClearError();
            Emit(0x89, 0xC0); // exact, zero-extended nonnegative byte count
            RaxToValue(); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineUdpSendTo(int token, int buffer, int count, int ip, int port,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, bool ipv6 = false)
        {
            if (!workerNet) CheckThreadOwner(owner);
            CheckSocketTransfer(buffer, count, 2, true);
            int address = ipv6 ? MakeIpv6Sockaddr(ip) : TcpMakeAddress(ip, port);
            LoadTcpSocket(token, owner, 2, ipv6 ? 23 : 2);
            LoadPointerRdx(buffer); LoadR8(count);
            Emit(0x45, 0x31, 0xC9); // flags=0
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(address);
            Emit(0x48, 0x89, 0x44, 0x24, 0x20); // fifth arg sockaddr*
            Emit(0x48, 0xC7, 0x44, 0x24, 0x28); Int32(ipv6 ? Ipv6SockaddrSize : 16); // sixth arg int
            CallImport(operation.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x88, failed);
            TcpClearError(); Emit(0x89, 0xC0); RaxToValue(); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineUdpReceiveFrom(int token, int buffer, int count,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, bool ipv6 = false)
        {
            if (!workerNet) CheckThreadOwner(owner);
            CheckSocketTransfer(buffer, count, 2, false);
            int address = TcpSockaddr(ipv6 ? 32 : 16);
            int length = NewSlot();
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(length); Int32(ipv6 ? Ipv6SockaddrSize : 16);
            LoadTcpSocket(token, owner, 2, ipv6 ? 23 : 2);
            // Invalidate earlier sender data before this receive attempt.
            // RAX is the slot, RCX the complete native SOCKET.
            Emit(0xC7, 0x40, 0x14); Int32(0);
            int context = SaveRax();
            LoadPointerRdx(buffer); LoadR8(count);
            Emit(0x45, 0x31, 0xC9);
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(address);
            Emit(0x48, 0x89, 0x44, 0x24, 0x20); // sockaddr*
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(length);
            Emit(0x48, 0x89, 0x44, 0x24, 0x28); // int*
            CallImport(operation.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x88, failed);
            // Even a zero-length datagram has a valid source endpoint.
            Emit(0x89, 0xC0);
            int received = SaveRax();
            Emit(0x83, 0xBC, 0x24); Int32(length); Emit(ipv6 ? (byte)Ipv6SockaddrSize : (byte)16);
            RuntimeCheck(0x84, "udp: unexpected sender address length");
            Emit(0x66, 0x83, 0xBC, 0x24); Int32(address); Emit(ipv6 ? (byte)23 : (byte)2);
            RuntimeCheck(0x84, "udp: unexpected sender family");
            LoadPointerRcx(context);
            if (ipv6)
            {
                Emit(0x48, 0x8D, 0x51, 0x28); // RDX = registry endpoint
                Emit(0x48, 0x8D, 0x8C, 0x24); Int32(address);
                WriteIpv6Endpoint();
                LoadPointerRcx(context);
            }
            else
            {
                Emit(0x8B, 0x84, 0x24); Int32(address + 4);
                Emit(0x0F, 0xC8, 0x89, 0x41, 0x18); // bswap eax; address
            }
            Emit(0x0F, 0xB7, 0x84, 0x24); Int32(address + 2);
            Emit(0x66, 0xC1, 0xC0, 0x08, 0x89, 0x41, 0x1C);
            Emit(0xC7, 0x41, 0x14); Int32(1);
            TcpClearError(); LoadSlot(received); Jump(done);
            // WSAEMSGSIZE discards the remainder for UDP; report -1 and
            // leave sender metadata invalid even if partial bytes arrived.
            Mark(failed); TcpSaveError(error); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineUdpSender(int token, bool port, ForeignSignature owner)
        {
            LoadTcpSocket(token, owner, 2, port ? 0 : 2);
            var absent = new Label(); var done = new Label();
            Emit(0x83, 0x78, 0x14, 0x00); JumpCondition(0x84, absent);
            Emit(0x8B, 0x40, (byte)(port ? 28 : 24));
            RaxToValue(); Jump(done);
            Mark(absent); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineTcpTimeout(int token, int duration, bool receive,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, int kind = 1)
        {
            MachineTcpSetOption(token, duration, 0xFFFF, receive ? 0x1006 : 0x1005, owner, operation, error, kind);
        }

        public void MachineTcpSetOption(int token, int value, int level, int option,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, int kind = 1, int family = 0)
        {
            SocketSetOptionBuffer(token, value, 4, level, option, owner, operation, error, kind, family);
        }

        // Multicast uses private Winsock option buffers. No raw SOCKET
        // escapes; owner, protocol, family and tracked pointers are checked.
        private void SocketSetOptionBuffer(int token, int address, int length, int level, int option,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error, int kind, int family)
        {
            LoadTcpSocket(token, owner, kind, family);
            Emit(0xBA); Int32(level);
            Emit(0x41, 0xB8); Int32(option);
            Emit(0x4C, 0x8D, 0x8C, 0x24); Int32(address);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(length);
            CallImport(operation.IatOffset);
            TcpBoolResult(error);
        }

        // STL IPv4 words are host-order 0xAABBCCDD. All IN_ADDR fields
        // (including the IPv4 encoded interface selector) are network-order.
        private void WriteMulticastIpv4(int value, int address)
        {
            Emit(0x8B, 0x84, 0x24); Int32(value);
            Emit(0x0F, 0xC8);
            Emit(0x89, 0x84, 0x24); Int32(address);
        }

        public void MachineUdpMembership4(int token, int group, int source, int local, int option,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error)
        {
            if (!workerNet) CheckThreadOwner(owner);
            LoadSlot(group); ValueToRax();
            Emit(0xC1, 0xE8, 0x1C, 0x83, 0xF8, 0x0E); // 224.0.0.0/4
            RuntimeCheck(0x84, "multicast: IPv4 group must be in 224.0.0.0/4");
            if (source >= 0)
            {
                LoadSlot(source); ValueToRax();
                Emit(0xC1, 0xE8, 0x18, 0x85, 0xC0);
                RuntimeCheck(0x85, "multicast: IPv4 source must be unicast");
                Emit(0x3D); Int32(224);
                RuntimeCheck(0x82, "multicast: IPv4 source must be unicast");
            }
            // Windows ip_mreq is {group, interface}; ip_mreq_source is
            // {group, source, interface} (Linux's structure order differs).
            int request = TcpSockaddr(source < 0 ? 8 : 16);
            WriteMulticastIpv4(group, request);
            if (source >= 0) WriteMulticastIpv4(source, request + 4);
            WriteMulticastIpv4(local, request + (source < 0 ? 4 : 8));
            SocketSetOptionBuffer(token, request, source < 0 ? 8 : 12, 0, option,
                owner, operation, error, 2, 2);
        }

        // RDX points to a checked STL IPv6 endpoint. Port is ignored for
        // membership. Copy 16 network-order address bytes + host scope ID.
        private void WriteMulticastMreq6(int address)
        {
            Emit(0x48, 0x8B, 0x02, 0x48, 0x89, 0x84, 0x24); Int32(address);
            Emit(0x48, 0x8B, 0x42, 0x08, 0x48, 0x89, 0x84, 0x24); Int32(address + 8);
            Emit(0x8B, 0x42, 0x14, 0x89, 0x84, 0x24); Int32(address + 16);
        }

        // RDX -> endpoint; address -> zero-filled 128-byte SOCKADDR_STORAGE.
        // The sockaddr_in6 port/flowinfo and storage padding remain zero.
        private void WriteMulticastSockaddr6(int address)
        {
            Emit(0x66, 0xC7, 0x84, 0x24); Int32(address); Emit(0x17, 0);
            Emit(0x48, 0x8B, 0x02, 0x48, 0x89, 0x84, 0x24); Int32(address + 8);
            Emit(0x48, 0x8B, 0x42, 0x08, 0x48, 0x89, 0x84, 0x24); Int32(address + 16);
            Emit(0x8B, 0x42, 0x14, 0x89, 0x84, 0x24); Int32(address + 24);
        }

        private void CheckMulticastEndpoint6(int endpoint)
        {
            LoadPointerRdx(endpoint);
            Emit(0x66, 0x83, 0x7A, 0x12, 0);
            RuntimeCheck(0x84, "ipv6: endpoint reserved word must be zero");
        }

        public void MachineUdpMembership6(int token, int group, int source, int option,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error)
        {
            if (!workerNet) CheckThreadOwner(owner);
            CheckIpv6EndpointBuffer(group);
            if (source >= 0) CheckIpv6EndpointBuffer(source);
            // ipv6_mreq = 20 bytes. GROUP_SOURCE_REQ (Win64) = 264:
            // index DWORD, padding DWORD, group STORAGE, source STORAGE.
            int request = TcpSockaddr(source < 0 ? 24 : 264);
            CheckMulticastEndpoint6(group);
            Emit(0x80, 0x3A, 0xFF);
            RuntimeCheck(0x84, "multicast: IPv6 group must start with ff");
            if (source < 0)
            {
                WriteMulticastMreq6(request);
                SocketSetOptionBuffer(token, request, 20, 41, option, owner, operation, error, 2, 23);
            }
            else
            {
                Emit(0x8B, 0x42, 0x14, 0x89, 0x84, 0x24); Int32(request);
                WriteMulticastSockaddr6(request + 8);
                CheckMulticastEndpoint6(source);
                Emit(0x80, 0x3A, 0xFF);
                RuntimeCheck(0x85, "multicast: IPv6 source must be unicast");
                Emit(0x48, 0x8B, 0x02, 0x48, 0x0B, 0x42, 0x08);
                CheckRaxNonzero("multicast: IPv6 source must be unicast");
                Emit(0x8B, 0x42, 0x14, 0x85, 0xC0);
                var scopeOk = new Label(); JumpCondition(0x84, scopeOk);
                Emit(0x3B, 0x84, 0x24); Int32(request);
                RuntimeCheck(0x84, "multicast: IPv6 source scope must match group interface");
                Mark(scopeOk);
                WriteMulticastSockaddr6(request + 136);
                SocketSetOptionBuffer(token, request, 264, 41, option, owner, operation, error, 2, 23);
            }
        }

        public void MachineUdpMulticastSet(int token, int value, int level, int option, int family,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error)
        {
            if (family == 2 && level == 0 && option == 9)
            {
                int network = NewSlot(); ClearNamedRoot(network);
                WriteMulticastIpv4(value, network);
                value = network;
            }
            SocketSetOptionBuffer(token, value, 4, level, option, owner, operation, error, 2, family);
        }

        public void MachineUdpMulticastGet(int token, int level, int option, int family, bool boolean,
            ForeignSignature owner, ForeignSignature operation, ForeignSignature error)
        {
            int value = NewSlot(), length = NewSlot();
            ClearNamedRoot(value);
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(length); Int32(4);
            LoadTcpSocket(token, owner, 2, family);
            Emit(0xBA); Int32(level);
            Emit(0x41, 0xB8); Int32(option);
            Emit(0x4C, 0x8D, 0x8C, 0x24); Int32(value);
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(length);
            Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            CallImport(operation.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x85, failed);
            Emit(0x83, 0xBC, 0x24); Int32(length); Emit(4);
            RuntimeCheck(0x84, "multicast: unexpected socket option length");
            Emit(0x8B, 0x84, 0x24); Int32(value);
            // Winsock IP_MULTICAST_IF getter returns a host-order interface
            // index, not the address accepted by the setter. Do not swap.
            if (boolean) Emit(0x85, 0xC0, 0x0F, 0x95, 0xC0, 0x0F, 0xB6, 0xC0);
            TcpClearError(); RaxToValue(); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        private readonly Label tcpPollRuntime = new Label();
        private readonly Label tcpResolveRuntime = new Label();
        private readonly Label ipv6ResolveRuntime = new Label();

        public void MachineTcpBlocking(int token, int enabled, ForeignSignature owner,
            ForeignSignature ioctl, ForeignSignature error, int kind = 1)
        {
            // FIONBIO expects 1 to enable *nonblocking*, opposite to API flag.
            LoadSlot(enabled); ValueToRax();
            Emit(0x83, 0xF0, 0x01);
            int mode = SaveRax();
            LoadTcpSocket(token, owner, kind);
            Emit(0xBA); Int32(unchecked((int)0x8004667E));
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(mode);
            CallImport(ioctl.IatOffset);
            TcpBoolResult(error);
        }

        public void MachineTcpPending(int token, ForeignSignature owner,
            ForeignSignature ioctl, ForeignSignature error, int kind = 1)
        {
            int value = NewSlot(); ClearNamedRoot(value);
            LoadTcpSocket(token, owner, kind);
            Emit(0xBA); Int32(0x4004667F); // FIONREAD
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(value);
            CallImport(ioctl.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x85, failed);
            Emit(0x8B, 0x84, 0x24); Int32(value); // unsigned 32 -> signed 64
            TcpClearError(); RaxToValue(); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineTcpSocketError(int token, ForeignSignature owner,
            ForeignSignature getOption, ForeignSignature error, int kind = 1)
        {
            int value = NewSlot(), length = NewSlot();
            ClearNamedRoot(value);
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(length); Int32(4);
            LoadTcpSocket(token, owner, kind);
            Emit(0xBA); Int32(0xFFFF); // SOL_SOCKET
            Emit(0x41, 0xB8); Int32(0x1007); // SO_ERROR
            Emit(0x4C, 0x8D, 0x8C, 0x24); Int32(value);
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(length);
            Emit(0x48, 0x89, 0x44, 0x24, 0x20); // int* optlen (5th arg)
            CallImport(getOption.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x85, failed);
            Emit(0x83, 0xBC, 0x24); Int32(length); Emit(4);
            RuntimeCheck(0x84, "tcp: unexpected SO_ERROR length");
            Emit(0x48, 0x63, 0x84, 0x24); Int32(value);
            TcpClearError(); RaxToValue(); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        // Count is a checked uint32. The whole byte range must be a live
        // tracked allocation before any record is read or written.
        private void TcpCheckRecords(int buffer, int count, int shift, string context, bool triple = false)
        {
            LoadSlot(count); ValueToRax();
            CheckRaxNonzero(context + ": count must be 1..64");
            CompareRaxConstant(64);
            RuntimeCheck(0x86, context + ": count must be 1..64");
            Emit(0x48, 0xC1, 0xE0, (byte)shift);
            if (triple) Emit(0x48, 0x6B, 0xC0, 0x03); // count * 8 * 3
            RaxToValue(); CheckNetworkRange(buffer);
        }

        // poll record: uint64 token, uint32 requested mask, uint32 result.
        // Single-socket API uses the same helper with a private stack record.
        public void MachineTcpPoll(int token, int mask, int timeout, ForeignSignature owner, int kind = 1)
        {
            if (!workerNet) CheckThreadOwner(owner);
            int record = NewSlot(), interests = NewSlot();
            LoadSlot(token); StoreSlot(record);
            LoadSlot(mask); StoreSlot(interests); // clears result DWORD as well
            Emit(0x48, 0x8D, 0x8C, 0x24); Int32(record);
            Emit(0xBA); Int32(1);
            LoadR8(timeout);
            Emit(0x41, 0xB9); Int32(kind); // 0 mixed, 1 TCP, 2 UDP
            CallRaw(workerNet ? workerPoll : tcpPollRuntime);
            ValueToRax();
            var done = new Label();
            Emit(0x48, 0x83, 0xF8, 0xFF); JumpCondition(0x84, done);
            Emit(0x8B, 0x84, 0x24); Int32(record + 12);
            RaxToValue();
            Mark(done);
        }

        public void MachineTcpPollMany(int buffer, int count, int timeout, ForeignSignature owner, int kind = 1)
        {
            if (!workerNet) CheckThreadOwner(owner);
            TcpCheckRecords(buffer, count, 4, "tcpPollMany");
            LoadPointerRcx(buffer); LoadPointerRdx(count); LoadR8(timeout);
            Emit(0x41, 0xB9); Int32(kind); // 0 mixed, 1 TCP, 2 UDP
            CallRaw(workerNet ? workerPoll : tcpPollRuntime);
        }

        // Private helper accepts RCX=records, RDX=count, R8D=milliseconds, R9D=kind.
        // It uses full Win64 fd_set objects (DWORD count, 4-byte padding,
        // 64 SOCKET words) in its own rootless stack frame; no caller
        // frame growth, allocation or shared scratch memory is required.
        public void EmitTcpPollRuntime(ForeignSignature select, ForeignSignature isSet, ForeignSignature error, bool worker = false)
        {
            workerNet = worker;
            Mark(workerNet ? workerPoll : tcpPollRuntime); BeginFrame(false, workerNet);
            int original = NewSlot(), count = NewSlot(), timeout = NewSlot(), kind = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(original);
            Emit(0x48, 0x89, 0x94, 0x24); Int32(count);
            Emit(0x4C, 0x89, 0x84, 0x24); Int32(timeout);
            Emit(0x4C, 0x89, 0x8C, 0x24); Int32(kind);
            int cursor = NewSlot(), remaining = NewSlot(), handle = NewSlot(), mask = NewSlot();
            int seen = NewSlot(), ready = NewSlot(), time = NewSlot();
            ClearNamedRoot(seen); ClearNamedRoot(ready);
            var sets = new int[3];
            for (int i = 0; i < sets.Length; i++)
            {
                sets[i] = NewSlot();
                for (int j = 0; j < TcpCapacity; j++) NewSlot();
                ClearNamedRoot(sets[i]); // fd_count + padding; only live entries are read
            }
            LoadSlot(original); StoreSlot(cursor);
            LoadSlot(count); StoreSlot(remaining);
            var build = new Label();
            Mark(build);
            LoadPointerRcx(cursor);
            Emit(0x48, 0x8B, 0x09);
            CallRaw(workerNet ? workerFind : tcpFind);
            CheckRaxNonzero("tcpPoll: invalid or closed token");
            var anyKind = new Label();
            Emit(0x8B, 0x94, 0x24); Int32(kind);
            Emit(0x85, 0xD2); JumpCondition(0x84, anyKind);
            Emit(0x39, 0x50, 0x10); // record kind vs requested kind
            RuntimeCheck(0x84, "network: incompatible socket kind");
            Mark(anyKind);
            Emit(0x48, 0x8B, 0x50, 0x08);
            Emit(0x48, 0x89, 0x94, 0x24); Int32(handle);
            // One bit per registry slot. Reject duplicate tokens instead of
            // creating duplicate descriptor entries inside a set.
            if (workerNet) Emit(0x4D, 0x8D, 0x57, TcpHeaderSize);
            else { Emit(0x4C, 0x8D, 0x15); DataReference(TcpRegistry() + TcpHeaderSize); }
            Emit(0x4C, 0x29, 0xD0, 0x48, 0xC1, 0xE8, 0x06);
            Emit(0x48, 0x0F, 0xAB, 0x84, 0x24); Int32(seen);
            RuntimeCheck(0x83, "tcpPoll: duplicate token");
            LoadPointerRcx(cursor);
            Emit(0x8B, 0x41, 0x08);
            CheckRaxNonzero("tcpPoll: mask must be 1..7");
            CompareRaxConstant(7);
            RuntimeCheck(0x86, "tcpPoll: mask must be 1..7");
            Emit(0x89, 0x84, 0x24); Int32(mask);
            for (int i = 0; i < sets.Length; i++)
            {
                var skip = new Label();
                Emit(0xF7, 0x84, 0x24); Int32(mask); Int32(1 << i);
                JumpCondition(0x84, skip);
                Emit(0x8B, 0x84, 0x24); Int32(sets[i]);
                Emit(0x4C, 0x8D, 0x94, 0x24); Int32(sets[i] + 8);
                LoadPointerRdx(handle);
                Emit(0x49, 0x89, 0x14, 0xC2); // mov [r10+rax*8],rdx
                Emit(0xFF, 0x84, 0x24); Int32(sets[i]);
                Mark(skip);
            }
            Emit(0x48, 0x83, 0x84, 0x24); Int32(cursor); Emit(16);
            Emit(0x48, 0xFF, 0x8C, 0x24); Int32(remaining);
            JumpCondition(0x85, build);

            // TIMEVAL uses two signed 32-bit longs on Win64. UINT32_MAX
            // selects NULL/infinite wait, other values divide into s/us.
            LoadSlot(timeout); ValueToRax();
            var infinite = new Label(); var timeDone = new Label();
            Emit(0x83, 0xF8, 0xFF); JumpCondition(0x84, infinite);
            Emit(0x31, 0xD2, 0xB9); Int32(1000);
            Emit(0xF7, 0xF1); // div ecx -> eax seconds, edx remainder
            Emit(0x89, 0x84, 0x24); Int32(time);
            Emit(0x69, 0xD2); Int32(1000);
            Emit(0x89, 0x94, 0x24); Int32(time + 4);
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(time); Jump(timeDone);
            Mark(infinite); Emit(0x31, 0xC0);
            Mark(timeDone); Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            Emit(0x31, 0xC9, 0x31, 0xD2, 0x45, 0x31, 0xC0, 0x45, 0x31, 0xC9);
            for (int i = 0; i < sets.Length; i++)
            {
                var empty = new Label();
                Emit(0x83, 0xBC, 0x24); Int32(sets[i]); Emit(0);
                JumpCondition(0x84, empty);
                if (i == 0) Emit(0x48, 0x8D, 0x94, 0x24);
                else if (i == 1) Emit(0x4C, 0x8D, 0x84, 0x24);
                else Emit(0x4C, 0x8D, 0x8C, 0x24);
                Int32(sets[i]);
                Mark(empty);
            }
            CallImport(select.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x88, failed);
            // Do not use select's return count: a descriptor can be present
            // in multiple result sets. Count distinct nonzero result records.
            // No output record has been modified on an OS failure.
            LoadSlot(original); StoreSlot(cursor);
            LoadSlot(count); StoreSlot(remaining);
            var output = new Label();
            Mark(output);
            LoadPointerRcx(cursor);
            Emit(0x48, 0x8B, 0x09); CallRaw(workerNet ? workerFind : tcpFind);
            CheckRaxNonzero("tcpPoll: invalid or closed token");
            Emit(0x48, 0x8B, 0x50, 0x08);
            Emit(0x48, 0x89, 0x94, 0x24); Int32(handle);
            ClearNamedRoot(mask);
            for (int i = 0; i < sets.Length; i++)
            {
                var skip = new Label();
                Emit(0x83, 0xBC, 0x24); Int32(sets[i]); Emit(0);
                JumpCondition(0x84, skip);
                LoadPointerRcx(handle);
                Emit(0x48, 0x8D, 0x94, 0x24); Int32(sets[i]);
                CallImport(isSet.IatOffset);
                Emit(0x85, 0xC0); JumpCondition(0x84, skip);
                Emit(0x83, 0x8C, 0x24); Int32(mask); Emit((byte)(1 << i));
                Mark(skip);
            }
            Emit(0x8B, 0x84, 0x24); Int32(mask);
            LoadPointerRcx(cursor);
            Emit(0x89, 0x41, 0x0C);
            var noReady = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x84, noReady);
            Emit(0x48, 0xFF, 0x84, 0x24); Int32(ready);
            Mark(noReady);
            Emit(0x48, 0x83, 0x84, 0x24); Int32(cursor); Emit(16);
            Emit(0x48, 0xFF, 0x8C, 0x24); Int32(remaining);
            JumpCondition(0x85, output);
            TcpClearError();
            LoadSlot(ready); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(ulong.MaxValue);
            Mark(done); EndFrame(false);
            workerNet = false;
        }

        public void MachineTcpResolveOne(int host, ForeignSignature owner)
        {
            if (!workerNet) CheckThreadOwner(owner);
            int address = NewSlot(); ClearNamedRoot(address);
            LoadPointerRcx(host);
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(address);
            Emit(0x41, 0xB8); Int32(1);
            CallRaw(tcpResolveRuntime);
            ValueToRax();
            var done = new Label();
            Emit(0x48, 0x83, 0xF8, 0xFF); JumpCondition(0x84, done);
            Emit(0x8B, 0x84, 0x24); Int32(address);
            RaxToValue();
            Mark(done);
        }

        public void MachineTcpResolveAll(int host, int buffer, int capacity, ForeignSignature owner, bool ipv6 = false)
        {
            if (!workerNet) CheckThreadOwner(owner);
            TcpCheckRecords(buffer, capacity, ipv6 ? 3 : 2, ipv6 ? "netResolve6" : "tcpResolveAll4", ipv6);
            LoadPointerRcx(host); LoadPointerRdx(buffer); LoadR8(capacity);
            CallRaw(ipv6 ? ipv6ResolveRuntime : tcpResolveRuntime);
        }

        // Private RCX=UTF-16 host, RDX=IPv4 words or IPv6 endpoint records, R8=capacity.
        // GetAddrInfoW returns an error code directly, unlike most Winsock
        // calls. Free the entire system-allocated list exactly once.
        public void EmitTcpResolveRuntime(ForeignSignature resolve, ForeignSignature free, bool ipv6 = false)
        {
            Mark(ipv6 ? ipv6ResolveRuntime : tcpResolveRuntime); BeginFrame(false);
            int output = NewSlot(), capacity = NewSlot(), written = NewSlot();
            Emit(0x48, 0x89, 0x94, 0x24); Int32(output);
            Emit(0x4C, 0x89, 0x84, 0x24); Int32(capacity);
            ClearNamedRoot(written);
            int hints = NewSlot(); ClearNamedRoot(hints);
            for (int i = 1; i < 6; i++) { int word = NewSlot(); ClearNamedRoot(word); }
            int head = NewSlot(), cursor = NewSlot(); ClearNamedRoot(head);
            // ADDRINFOW Win64 layout: four INTs, size_t ai_addrlen,
            // ai_canonname, ai_addr, ai_next (48 bytes).
            Emit(0xC7, 0x84, 0x24); Int32(hints + 4); Int32(ipv6 ? 23 : 2); // address family
            Emit(0xC7, 0x84, 0x24); Int32(hints + 8); Int32(1); // SOCK_STREAM
            Emit(0xC7, 0x84, 0x24); Int32(hints + 12); Int32(6); // IPPROTO_TCP
            Emit(0x31, 0xD2);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(hints);
            Emit(0x4C, 0x8D, 0x8C, 0x24); Int32(head);
            CallImport(resolve.IatOffset);
            var failed = new Label(); var scan = new Label(); var next = new Label();
            var release = new Label(); var noData = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x85, failed);
            LoadSlot(head); StoreSlot(cursor);
            Mark(scan);
            LoadSlot(cursor); ValueToRax();
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, release);
            Emit(0x83, 0x78, 0x04, ipv6 ? (byte)23 : (byte)2); JumpCondition(0x85, next);
            Emit(0x48, 0x83, 0x78, 0x10, ipv6 ? (byte)Ipv6SockaddrSize : (byte)16); JumpCondition(0x82, next);
            Emit(0x48, 0x8B, 0x48, 0x20);
            Emit(0x48, 0x85, 0xC9); JumpCondition(0x84, next);
            Emit(0x66, 0x83, 0x39, ipv6 ? (byte)23 : (byte)2); JumpCondition(0x85, next);
            if (ipv6)
            {
                LoadPointerRdx(output);
                WriteIpv6Endpoint();
            }
            else
            {
                Emit(0x8B, 0x51, 0x04, 0x0F, 0xCA); // ipv4 -> host order
                LoadPointerRcx(output);
                Emit(0x89, 0x11);
            }
            Emit(0x48, 0x83, 0x84, 0x24); Int32(output); Emit(ipv6 ? (byte)Ipv6EndpointSize : (byte)4);
            Emit(0x48, 0xFF, 0x84, 0x24); Int32(written);
            LoadSlot(written); ValueToRax();
            Emit(0x48, 0x3B, 0x84, 0x24); Int32(capacity);
            JumpCondition(0x83, release);
            Mark(next);
            LoadSlot(cursor); ValueToRax();
            Emit(0x48, 0x8B, 0x40, 0x28); RaxToValue(); StoreSlot(cursor);
            Jump(scan);
            Mark(release);
            LoadPointerRcx(head);
            var freed = new Label();
            Emit(0x48, 0x85, 0xC9); JumpCondition(0x84, freed);
            CallImport(free.IatOffset);
            Mark(freed);
            LoadSlot(written); ValueToRax();
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, noData);
            TcpClearError(); RaxToValue(); Jump(done);
            Mark(noData);
            Emit(0xB8); Int32(11004); // WSANO_DATA, no usable address
            Mark(failed);
            if (workerNet) Emit(0x41, 0x89, 0x47, 0x10);
            else { Emit(0x89, 0x05); DataReference(TcpRegistry() + 16); }
            LoadInteger(ulong.MaxValue);
            Mark(done); EndFrame(false);
        }

        public void MachineTcpEndpoint(int token, bool port, ForeignSignature owner,
            ForeignSignature operation, ForeignSignature error, int kind = 1)
        {
            int address = TcpSockaddr(port ? 32 : 16);
            int length = NewSlot();
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(length); Int32(port ? Ipv6SockaddrSize : 16);
            LoadTcpSocket(token, owner, kind, port ? 0 : 2);
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(address);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(length);
            CallImport(operation.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x85, failed);
            if (port)
            {
                var v4 = new Label(); var familyDone = new Label();
                Emit(0x66, 0x83, 0xBC, 0x24); Int32(address); Emit(23);
                JumpCondition(0x85, v4);
                CheckSocketAddress(address, length, true);
                Jump(familyDone);
                Mark(v4); CheckSocketAddress(address, length, false);
                Mark(familyDone);
            }
            else CheckSocketAddress(address, length, false);
            if (port)
            {
                Emit(0x0F, 0xB7, 0x84, 0x24); Int32(address + 2);
                Emit(0x66, 0xC1, 0xC0, 0x08);
            }
            else
            {
                Emit(0x8B, 0x84, 0x24); Int32(address + 4);
                Emit(0x0F, 0xC8);
            }
            TcpClearError(); RaxToValue(); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineTcpClose(int token, ForeignSignature owner, int kind = 1)
        {
            LoadTcpSocket(token, owner, kind);
            Emit(0x48, 0x89, 0xC1); CallRaw(workerNet ? workerCloseSlot : tcpCloseSlot);
        }

        public void MachineTcpStats(ForeignSignature owner, bool error, int kind = 1)
        {
            if (!workerNet) CheckThreadOwner(owner);
            if (workerNet)
            {
                if (error) Emit(0x49, 0x63, 0x47, 0x10);
                else Emit(0x49, 0x8B, 0x47, kind == 2 ? (byte)24 : (byte)8);
            }
            else if (error) { Emit(0x48, 0x63, 0x05); DataReference(TcpRegistry() + 16); }
            else { Emit(0x48, 0x8B, 0x05); DataReference(TcpRegistry() + (kind == 2 ? 24 : 8)); }
            RaxToValue();
        }

        public void MachineTcpCloseAll(ForeignSignature owner, int kind = 1)
        {
            if (!workerNet) CheckThreadOwner(owner);
            Emit(0xB9); Int32(kind); // 0 all, otherwise one protocol
            CallRaw(workerNet ? workerCloseAll : tcpCloseAll);
        }

        public void EmitTcpRuntime(ForeignSignature close, ForeignSignature error, bool worker = false)
        {
            workerNet = worker;
            // RCX=token; RAX=record or zero. Top four bits must be 1100.
            Mark(workerNet ? workerFind : tcpFind); BeginFrame(false, workerNet);
            var scan = new Label(); var found = new Label(); var miss = new Label();
            Emit(0x48, 0x89, 0xC8, 0x48, 0xC1, 0xE8, 0x3C, 0x83, 0xF8, 0x0C);
            JumpCondition(0x85, miss);
            SocketTableStart();
            Emit(0xBA); Int32(TcpCapacity);
            Mark(scan);
            Emit(0x48, 0x39, 0x08); JumpCondition(0x84, found);
            Emit(0x48, 0x83, 0xC0, TcpSlotSize);
            Emit(0xFF, 0xCA); JumpCondition(0x85, scan);
            Mark(miss); Emit(0x31, 0xC0);
            Mark(found); EndFrame(false);

            // RCX=record. Failed closes keep the record live, so caller may
            // inspect the cached error and retry. Success reclaims the slot.
            Mark(workerNet ? workerCloseSlot : tcpCloseSlot); BeginFrame(false, workerNet);
            int context = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(context);
            Emit(0x48, 0x8B, 0x49, 0x08);
            CallImport(close.IatOffset);
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x85, failed);
            LoadPointerRcx(context);
            var isUdp = new Label(); var counted = new Label();
            Emit(0x83, 0x79, 0x10, 0x02); JumpCondition(0x84, isUdp);
            SocketCountChange(8, false); Jump(counted);
            Mark(isUdp);
            SocketCountChange(24, false);
            Mark(counted);
            Emit(0x48, 0xC7, 0x01); Int32(0);
            Emit(0x48, 0xC7, 0x41, 0x08); Int32(0);
            Emit(0x48, 0xC7, 0x41, 0x10); Int32(0);
            for (int offset = 24; offset < TcpSlotSize; offset += 8)
            { Emit(0x48, 0xC7, 0x41, (byte)offset); Int32(0); }
            TcpClearError(); LoadInteger(1); Jump(done);
            Mark(failed); TcpSaveError(error); LoadInteger(0);
            Mark(done); EndFrame(false);

            Mark(workerNet ? workerCloseAll : tcpCloseAll); BeginFrame(false, workerNet);
            int kind = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(kind);
            SocketTableStart();
            int cursor = SaveRax();
            LoadInteger(TcpCapacity);
            int remaining = NewSlot(); StoreSlot(remaining);
            LoadInteger(0);
            int closed = NewSlot(); StoreSlot(closed);
            var next = new Label(); var skip = new Label();
            Mark(next);
            LoadPointerRcx(cursor);
            Emit(0x48, 0x83, 0x39, 0x00); JumpCondition(0x84, skip);
            var closeThis = new Label();
            Emit(0x8B, 0x84, 0x24); Int32(kind);
            Emit(0x85, 0xC0); JumpCondition(0x84, closeThis);
            Emit(0x39, 0x41, 0x10); JumpCondition(0x85, skip);
            Mark(closeThis);
            CallRaw(workerNet ? workerCloseSlot : tcpCloseSlot);
            ValueToRax(); CheckRaxNonzero("tcp: close-all failed");
            Emit(0x48, 0xFF, 0x84, 0x24); Int32(closed);
            Mark(skip);
            Emit(0x48, 0x83, 0x84, 0x24); Int32(cursor); Emit(TcpSlotSize);
            Emit(0x48, 0xFF, 0x8C, 0x24); Int32(remaining);
            JumpCondition(0x85, next);
            LoadSlot(closed); EndFrame(false);
            workerNet = false;
        }

        // Native owner-only IOCP runtime. The private C blob owns all
        // overlapped storage; user allocations are only touched during
        // submission (send copy) and explicit completed receive copy.
        private int netAsyncWorld = -1;
        private readonly Label netAsyncDispatch = new Label();

        private int NetAsyncWorld()
        {
            if (netAsyncWorld < 0)
                netAsyncWorld = ReserveData(new byte[AsyncRuntimeBlob.WorldSize], 16);
            return netAsyncWorld;
        }

        public void InitializeNetAsync(ForeignSignature[] imports, bool tlsEnabled)
        {
            if (imports.Length != 25) throw new InvalidOperationException("IOCP import table mismatch.");
            int world = NetAsyncWorld();
            if (tlsEnabled)
            {
                // TLS dispatch entry point and immutable import prefix.
                // Each async transport gets its own private TLS registry.
                Emit(0x48, 0x8D, 0x05); BranchReference(tlsDispatch);
                Emit(0x48, 0x89, 0x05); DataReference(world + 1504);
                Emit(0x48, 0x8D, 0x05); DataReference(TlsWorld());
                Emit(0x48, 0x89, 0x05); DataReference(world + 1512);
            }
            for (int i = 0; i < imports.Length; i++)
            {
                Emit(0x48, 0x8B, 0x05); DataReference(imports[i].IatOffset);
                Emit(0x48, 0x89, 0x05); DataReference(world + i * 8);
            }
        }

        public void MachineNetAsyncCall(int operation, int first, int second, int third, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            Emit(0x48, 0x8D, 0x0D); DataReference(NetAsyncWorld());
            Emit(0xBA); Int32(operation);
            if (first < 0) Emit(0x45, 0x31, 0xC0); else LoadR8(first);
            if (second < 0) Emit(0x45, 0x31, 0xC9); else LoadR9(second);
            if (third < 0)
            {
                Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0);
            }
            else
            {
                Emit(0x48, 0x8B, 0x84, 0x24); Int32(third);
                Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            }
            CallRaw(netAsyncDispatch);
            CompareRaxConstant(ulong.MaxValue - 1);
            RuntimeCheck(0x85, "netAsync: invalid or closed token or arguments");
            CompareRaxConstant(ulong.MaxValue - 2);
            RuntimeCheck(0x85, "netAsync: resource cleanup failed");
            CompareRaxConstant(ulong.MaxValue - 3);
            RuntimeCheck(0x85, "netAsync: invalid completion packet");
            RaxToValue();
        }

        public void MachineNetAsyncAttach(int token, ForeignSignature owner)
        {
            // Consume the synchronous token, including on attach failure.
            // LoadTcpSocket returns the record in RAX and full handle in RCX.
            LoadTcpSocket(token, owner, 0);
            int socket = NewSlot(), kind = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(socket);
            Emit(0x8B, 0x50, 0x10);
            Emit(0x48, 0x89, 0x94, 0x24); Int32(kind);
            for (int offset = 0; offset < TcpSlotSize; offset += 8)
            {
                Emit(0x48, 0xC7, 0x40, (byte)offset); Int32(0);
            }
            var isUdp = new Label(); var counted = new Label();
            Emit(0x83, 0xFA, 0x02); JumpCondition(0x84, isUdp);
            Emit(0x48, 0xFF, 0x0D); DataReference(TcpRegistry() + 8); Jump(counted);
            Mark(isUdp);
            Emit(0x48, 0xFF, 0x0D); DataReference(TcpRegistry() + 24);
            Mark(counted);
            TcpClearError();
            MachineNetAsyncCall(0, socket, kind, -1, owner);
        }

        private void CheckNetAsyncCapacity(int count)
        {
            LoadSlot(count); ValueToRax();
            CompareRaxConstant(1048576UL);
            RuntimeCheck(0x86, "netAsync: buffer exceeds 1 MiB");
        }

        public void MachineNetAsyncBuffer(int operation, int token, int buffer, int count, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            CheckNetAsyncCapacity(count);
            var empty = new Label();
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, empty);
            LoadSlot(count); MachineMemoryCheck(buffer, false);
            Mark(empty);
            MachineNetAsyncCall(operation, token, buffer, count, owner);
        }

        public void MachineNetAsyncReceive(int operation, int token, int count, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            CheckNetAsyncCapacity(count);
            CheckRaxNonzero("netAsync: receive capacity must be positive");
            MachineNetAsyncCall(operation, token, count, -1, owner);
        }

        private int NetAsyncStackPointer(int offset)
        {
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(offset);
            return SaveRax();
        }

        public void MachineNetAsyncEndpointInput(int op, int endpoint, int backlog, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            int address = MakeIpv6Sockaddr(endpoint);
            MachineNetAsyncCall(op, NetAsyncStackPointer(address), backlog, -1, owner);
        }

        public void MachineNetAsyncEndpointOutput(int op, int token, int output, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            CheckIpv6EndpointBuffer(output);
            MachineNetAsyncCall(op, token, output, -1, owner);
        }

        public void MachineNetAsyncSendTo(int op, int socket, int data, int count, int endpoint,
            int port, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            CheckNetAsyncCapacity(count);
            var empty = new Label();
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, empty);
            LoadSlot(count); MachineMemoryCheck(data, false);
            Mark(empty);
            int destination = op == 32 ? TcpMakeAddress(endpoint, port) : MakeIpv6Sockaddr(endpoint);
            // SendArgs holds count and sockaddr pointer only during dispatch.
            // Both the destination and the payload are copied before WSASendTo.
            int descriptor = TcpSockaddr(16);
            LoadSlot(count); StoreSlot(descriptor);
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(destination);
            Emit(0x48, 0x89, 0x84, 0x24); Int32(descriptor + 8);
            MachineNetAsyncCall(op, socket, data, NetAsyncStackPointer(descriptor), owner);
        }

        public void MachineNetAsyncWaitMany(int output, int capacity, int timeout, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            TcpCheckRecords(output, capacity, 3, "netAsyncWaitMany");
            MachineNetAsyncCall(47, output, capacity, timeout, owner);
        }

        public void EmitNetAsyncRuntime()
        {
            while (code.Count % AsyncRuntimeBlob.Alignment != 0) Emit(0x90);
            Mark(netAsyncDispatch);
            Emit(AsyncRuntimeBlob.Code);
        }

        // A small freestanding position-independent Schannel client runtime.
        // It uses the Win64 ABI and a private import table, not a shipped DLL.
        private int tlsWorld = -1;
        private readonly Label tlsDispatch = new Label();

        private int TlsWorld()
        {
            if (tlsWorld < 0)
                tlsWorld = ReserveData(new byte[TlsRuntimeBlob.WorldSize], 16);
            return tlsWorld;
        }

        public void InitializeTls(ForeignSignature[] imports)
        {
            if (imports.Length != 24) throw new InvalidOperationException("TLS import table mismatch.");
            int world = TlsWorld();
            for (int i = 0; i < imports.Length; i++)
            {
                Emit(0x48, 0x8B, 0x05); DataReference(imports[i].IatOffset);
                Emit(0x48, 0x89, 0x05); DataReference(world + i * 8);
            }
        }

        public void MachineTlsCall(int operation, int first, int second, int third, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            Emit(0x48, 0x8D, 0x0D); DataReference(TlsWorld());
            Emit(0xBA); Int32(operation);
            if (first < 0) Emit(0x45, 0x31, 0xC0); else LoadR8(first);
            if (second < 0) Emit(0x45, 0x31, 0xC9); else LoadR9(second);
            if (third < 0)
            {
                Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0);
            }
            else
            {
                Emit(0x48, 0x8B, 0x84, 0x24); Int32(third);
                Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            }
            CallRaw(tlsDispatch);
            CompareRaxConstant(ulong.MaxValue - 1);
            RuntimeCheck(0x85, "tls: invalid or closed token or arguments");
            CompareRaxConstant(ulong.MaxValue - 2);
            RuntimeCheck(0x85, "tls: resource cleanup failed");
            CompareRaxConstant(ulong.MaxValue - 3);
            RuntimeCheck(0x85, "tls: invalid or faulted connection state");
            RaxToValue();
        }

        public void MachineTlsUpgrade(int operation, int token, int host, ForeignSignature owner)
        {
            // Transfer the raw socket to the private TLS runtime. The old
            // TCP token is consumed even if authentication/handshake fails.
            // The runtime owns closing it on every exit path.
            LoadTcpSocket(token, owner, 1);
            int socket = NewSlot();
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(socket);
            for (int offset = 0; offset < TcpSlotSize; offset += 8)
            {
                Emit(0x48, 0xC7, 0x40, (byte)offset); Int32(0);
            }
            Emit(0x48, 0xFF, 0x0D); DataReference(TcpRegistry() + 8);
            TcpClearError();
            MachineTlsCall(operation, socket, host, -1, owner);
        }

        public void MachineTlsBuffer(int operation, int token, int buffer, int count, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            LoadSlot(count); ValueToRax();
            CompareRaxConstant(2147483647UL);
            RuntimeCheck(0x86, "tls: length exceeds INT_MAX");
            var empty = new Label();
            if (operation == 1) CheckRaxNonzero("tls: read length must be positive");
            else
            {
                Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, empty);
            }
            LoadSlot(count); MachineMemoryCheck(buffer, false);
            Mark(empty);
            MachineTlsCall(operation, token, buffer, count, owner);
        }

        public void EmitTlsRuntime()
        {
            // The compiler-linked blob has its dispatch at offset zero,
            // no relocations or globals, and aligned RIP-relative constants.
            while (code.Count % TlsRuntimeBlob.Alignment != 0) Emit(0x90);
            Mark(tlsDispatch);
            Emit(TlsRuntimeBlob.Code);
        }

        // Synchronous, owner-only HTTPS requests. Each request owns one
        // WinHTTP session, connection and request. No raw HINTERNET escapes.
        // Header: sequence, live count, cached GetLastError DWORD, padding.
        // Slot: token(0), session(8), connection(16), request(24),
        // state DWORD(32): 1 open, 2 faulted/sending, 3 response, 4 EOF,
        // 5 closing; HTTP status DWORD(36). Tokens have top four bits 1110.
        private const int HttpsCapacity = 32, HttpsSlotSize = 64, HttpsHeaderSize = 32;
        private int httpsRegistry = -1;
        private readonly Label httpsFind = new Label(), httpsRelease = new Label(),
            httpsCloseSlot = new Label(), httpsCloseAll = new Label();

        private int HttpsRegistry()
        {
            if (httpsRegistry < 0)
                httpsRegistry = ReserveData(new byte[HttpsHeaderSize + HttpsCapacity * HttpsSlotSize], 16);
            return httpsRegistry;
        }

        private void HttpsClearError()
        {
            Emit(0x31, 0xD2, 0x89, 0x15); DataReference(HttpsRegistry() + 16);
        }

        private void HttpsSaveError()
        {
            CallImport(PeWriter.GetLastErrorIat);
            Emit(0x89, 0x05); DataReference(HttpsRegistry() + 16);
        }

        private void HttpsBoolResult()
        {
            var failed = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            HttpsClearError(); LoadInteger(1); Jump(done);
            Mark(failed); HttpsSaveError(); LoadInteger(0);
            Mark(done);
        }

        private int HttpsFreeSlot()
        {
            Emit(0x48, 0x8D, 0x05); DataReference(HttpsRegistry() + HttpsHeaderSize);
            Emit(0xBA); Int32(HttpsCapacity);
            var scan = new Label(); var found = new Label();
            Mark(scan);
            Emit(0x48, 0x83, 0x38, 0); JumpCondition(0x84, found);
            Emit(0x48, 0x83, 0xC0, HttpsSlotSize);
            Emit(0xFF, 0xCA); JumpCondition(0x85, scan);
            RuntimeFailure("https: limit of 32 live requests exceeded");
            Mark(found); return SaveRax();
        }

        private void LoadHttpsRecord(int token, ForeignSignature owner)
        {
            CheckThreadOwner(owner);
            LoadPointerRcx(token); CallRaw(httpsFind);
            CheckRaxNonzero("https: invalid or closed token");
        }

        private void LoadHttpsRequest(int token, ForeignSignature owner, bool response)
        {
            LoadHttpsRecord(token, owner);
            if (response)
            {
                Emit(0x83, 0x78, 0x20, 3);
                var ready = new Label(); JumpCondition(0x84, ready);
                Emit(0x83, 0x78, 0x20, 4);
                RuntimeCheck(0x84, "https: response is not available");
                Mark(ready);
            }
            else
            {
                Emit(0x83, 0x78, 0x20, 1);
                RuntimeCheck(0x84, "https: request already sent or closing");
            }
            Emit(0x48, 0x8B, 0x48, 0x18); // request handle
        }

        private void CheckHttpsBuffer(int buffer, int count, bool allowEmpty, bool wide = false)
        {
            LoadSlot(count); ValueToRax();
            CompareRaxConstant(2147483647UL);
            RuntimeCheck(0x86, "https: length exceeds INT_MAX");
            if (wide)
            {
                Emit(0x83, 0xF8, 2); RuntimeCheck(0x83, "https: header buffer must contain at least two bytes");
                Emit(0xA8, 1); RuntimeCheck(0x84, "https: header buffer size must be even");
            }
            else if (!allowEmpty) CheckRaxNonzero("https: read length must be positive");
            var empty = new Label();
            if (allowEmpty)
            {
                Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, empty);
            }
            LoadSlot(count); MachineMemoryCheck(buffer, false);
            Mark(empty);
        }

        // Host, method and path are UTF-16 strings borrowed from rooted
        // native string conversion. Disallow control characters and require
        // an origin-form path and plain host rather than an arbitrary URL.
        private void CheckHttpsText(int slot, int kind)
        {
            LoadPointerRcx(slot);
            Emit(0x66, 0x83, 0x39, 0); RuntimeCheck(0x85, "https: empty host, method or path");
            if (kind == 2)
            {
                Emit(0x66, 0x83, 0x39, 0x2F); RuntimeCheck(0x84, "https: path must start with /");
            }
            var scan = new Label(); var done = new Label();
            Mark(scan);
            Emit(0x0F, 0xB7, 0x01, 0x85, 0xC0); JumpCondition(0x84, done);
            if (kind == 1)
            {
                var letter = new Label();
                Emit(0x83, 0xF8, 0x2D); JumpCondition(0x84, letter);
                Emit(0x83, 0xF8, 0x41); RuntimeCheck(0x83, "https: method must use uppercase ASCII letters or hyphen");
                Emit(0x83, 0xF8, 0x5A); RuntimeCheck(0x86, "https: method must use uppercase ASCII letters or hyphen");
                Mark(letter);
            }
            else
            {
                Emit(0x83, 0xF8, kind == 0 ? (byte)33 : (byte)32);
                RuntimeCheck(0x83, "https: control character in host or path");
                Emit(0x83, 0xF8, 127); RuntimeCheck(0x85, "https: control character in host or path");
                foreach (char c in kind == 0 ? "/\\@?#" : "#")
                {
                    Emit(0x83, 0xF8, (byte)c);
                    RuntimeCheck(0x85, "https: host must be a plain name and path must not contain a fragment");
                }
            }
            Emit(0x48, 0x83, 0xC1, 2); Jump(scan);
            Mark(done);
        }

        // Single trusted header line. Reject framing and routing headers,
        // CR/LF/control characters and ambiguous names before WinHTTP sees it.
        private void CheckHttpsHeaderLine(int slot)
        {
            LoadPointerRcx(slot); Emit(0x31, 0xD2);
            var scan = new Label(); var nameDone = new Label(); var allowed = new Label(); var alpha = new Label();
            Mark(scan);
            Emit(0x0F, 0xB7, 0x04, 0x51); // ax = UTF-16 name[rdx]
            Emit(0x83, 0xF8, 0x3A); JumpCondition(0x84, nameDone);
            Emit(0x83, 0xF8, 0x2D); JumpCondition(0x84, allowed);
            Emit(0x83, 0xF8, 0x5F); JumpCondition(0x84, allowed);
            Emit(0x83, 0xF8, 0x30); JumpCondition(0x82, alpha);
            Emit(0x83, 0xF8, 0x39); JumpCondition(0x86, allowed);
            Mark(alpha);
            Emit(0x83, 0xC8, 0x20);
            Emit(0x83, 0xF8, 0x61); RuntimeCheck(0x83, "https: invalid header name");
            Emit(0x83, 0xF8, 0x7A); RuntimeCheck(0x86, "https: invalid header name");
            Mark(allowed); Emit(0x48, 0xFF, 0xC2); Jump(scan);
            Mark(nameDone);
            Emit(0x48, 0x85, 0xD2); RuntimeCheck(0x85, "https: empty header name");
            foreach (string forbidden in new[] { "host", "content-length", "transfer-encoding", "connection",
                "proxy-connection", "proxy-authorization", "expect", "upgrade", "te", "trailer" })
            {
                var next = new Label();
                Emit(0x81, 0xFA); Int32(forbidden.Length); JumpCondition(0x85, next);
                for (int i = 0; i < forbidden.Length; i++)
                {
                    Emit(0x0F, 0xB7, 0x41, (byte)(2 * i), 0x83, 0xC8, 0x20);
                    Emit(0x83, 0xF8, (byte)forbidden[i]); JumpCondition(0x85, next);
                }
                RuntimeFailure("https: header controlled by HTTP transport");
                Mark(next);
            }
            var value = new Label(); var done = new Label();
            Emit(0x48, 0xFF, 0xC2);
            Mark(value);
            Emit(0x0F, 0xB7, 0x04, 0x51, 0x85, 0xC0); JumpCondition(0x84, done);
            Emit(0x83, 0xF8, 0x20); RuntimeCheck(0x83, "https: control character in header value");
            Emit(0x83, 0xF8, 0x7E); RuntimeCheck(0x86, "https: header value must be printable ASCII");
            Emit(0x48, 0xFF, 0xC2); Jump(value);
            Mark(done);
        }

        private void HttpsSetOption(int record, int handleOffset, int option, int value,
            int scratch, ForeignSignature setOption)
        {
            Emit(0xC7, 0x84, 0x24); Int32(scratch); Int32(value);
            LoadPointerRcx(record);
            Emit(0x48, 0x8B, 0x49, (byte)handleOffset);
            Emit(0xBA); Int32(option);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(scratch);
            Emit(0x41, 0xB9); Int32(4);
            CallImport(setOption.IatOffset);
        }

        public void MachineHttpsOpen(int host, int port, int method, int path,
            ForeignSignature owner, IDictionary<string, ForeignSignature> imports)
        {
            CheckThreadOwner(owner);
            LoadSlot(port); ValueToRax(); CheckRaxNonzero("https: port must be positive");
            CheckHttpsText(host, 0); CheckHttpsText(method, 1); CheckHttpsText(path, 2);
            int record = HttpsFreeSlot();
            int setting = NewSlot(), savedError = NewSlot();
            var failed = new Label(); var tlsReady = new Label(); var done = new Label();
            // A direct synchronous session: no automatic proxy or callbacks.
            int agent = ReserveData(Encoding.Unicode.GetBytes("STL Native HTTPS\0"), 2);
            Emit(0x48, 0x8D, 0x0D); DataReference(agent);
            Emit(0xBA); Int32(1); // WINHTTP_ACCESS_TYPE_NO_PROXY
            Emit(0x45, 0x31, 0xC0, 0x45, 0x31, 0xC9);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0);
            CallImport(imports["WinHttpOpen"].IatOffset);
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, failed);
            LoadPointerRcx(record); Emit(0x48, 0x89, 0x41, 0x08);
            // Explicit TLS 1.2 + 1.3; older WinHTTP may reject the TLS 1.3
            // flag. Retry with TLS 1.2 only, never with older protocols.
            HttpsSetOption(record, 8, 84, 0x2800, setting, imports["WinHttpSetOption"]);
            Emit(0x85, 0xC0); JumpCondition(0x85, tlsReady);
            HttpsSetOption(record, 8, 84, 0x0800, setting, imports["WinHttpSetOption"]);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            Mark(tlsReady);
            LoadPointerRcx(record); Emit(0x48, 0x8B, 0x49, 0x08);
            Emit(0xBA); Int32(10000);
            Emit(0x41, 0xB8); Int32(10000);
            Emit(0x41, 0xB9); Int32(10000);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(10000);
            CallImport(imports["WinHttpSetTimeouts"].IatOffset);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            LoadPointerRcx(record); Emit(0x48, 0x8B, 0x49, 0x08);
            LoadPointerRdx(host); LoadR8(port); Emit(0x45, 0x31, 0xC9);
            CallImport(imports["WinHttpConnect"].IatOffset);
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, failed);
            LoadPointerRcx(record); Emit(0x48, 0x89, 0x41, 0x10);
            LoadPointerRcx(record); Emit(0x48, 0x8B, 0x49, 0x10);
            LoadPointerRdx(method); LoadR8(path); Emit(0x45, 0x31, 0xC9);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0); // referrer
            Emit(0x48, 0xC7, 0x44, 0x24, 0x28); Int32(0); // accept types
            Emit(0x48, 0xC7, 0x44, 0x24, 0x30); Int32(0x00800000); // WINHTTP_FLAG_SECURE
            CallImport(imports["WinHttpOpenRequest"].IatOffset);
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, failed);
            LoadPointerRcx(record); Emit(0x48, 0x89, 0x41, 0x18);
            // Disable cookies, redirects and automatic OS authentication.
            HttpsSetOption(record, 24, 63, 7, setting, imports["WinHttpSetOption"]);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            // Require certificate revocation checking; no ignore/security flags.
            HttpsSetOption(record, 24, 79, 1, setting, imports["WinHttpSetOption"]);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            LoadPointerRcx(record);
            Emit(0x48, 0xC7, 0x41, 0x20); Int32(1); // state + zero status
            int registry = HttpsRegistry();
            Emit(0x48, 0x8B, 0x05); DataReference(registry);
            Emit(0x48, 0xFF, 0xC0);
            CompareRaxConstant(0x0FFFFFFFFFFFFFFFUL);
            RuntimeCheck(0x86, "https: token space exhausted");
            Emit(0x48, 0x89, 0x05); DataReference(registry);
            Emit(0x48, 0x0F, 0xBA, 0xE8, 0x3D, 0x48, 0x0F, 0xBA, 0xE8, 0x3E,
                0x48, 0x0F, 0xBA, 0xE8, 0x3F);
            Emit(0x48, 0x89, 0x01);
            Emit(0x48, 0xFF, 0x05); DataReference(registry + 8);
            HttpsClearError(); RaxToValue(); Jump(done);
            Mark(failed);
            HttpsSaveError();
            Emit(0x89, 0x84, 0x24); Int32(savedError);
            LoadPointerRcx(record); CallRaw(httpsRelease);
            ValueToRax(); CheckRaxNonzero("https: failed to clean up incomplete open");
            LoadPointerRcx(record); Emit(0x48, 0xC7, 0x41, 0x20); Int32(0);
            Emit(0x8B, 0x84, 0x24); Int32(savedError);
            Emit(0x89, 0x05); DataReference(registry + 16);
            LoadInteger(0);
            Mark(done);
        }

        public void MachineHttpsTimeouts(int token, int[] timeouts, ForeignSignature owner, ForeignSignature setTimeouts)
        {
            foreach (int time in timeouts)
            {
                LoadSlot(time); ValueToRax(); CheckRaxNonzero("https: timeout must be positive");
                CompareRaxConstant(2147483647UL);
                RuntimeCheck(0x86, "https: timeout exceeds INT_MAX");
            }
            LoadHttpsRequest(token, owner, false);
            LoadPointerRdx(timeouts[0]); LoadR8(timeouts[1]); LoadR9(timeouts[2]);
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(timeouts[3]);
            Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            CallImport(setTimeouts.IatOffset); HttpsBoolResult();
        }

        public void MachineHttpsAddHeader(int token, int header, ForeignSignature owner, ForeignSignature add)
        {
            CheckThreadOwner(owner); CheckHttpsHeaderLine(header);
            LoadHttpsRequest(token, owner, false);
            LoadPointerRdx(header);
            Emit(0x41, 0xB8); Int32(-1); // NUL-terminated string
            Emit(0x41, 0xB9); Int32(unchecked((int)0xA0000000)); // ADD | REPLACE
            CallImport(add.IatOffset); HttpsBoolResult();
        }

        public void MachineHttpsSend(int token, int buffer, int count, ForeignSignature owner,
            IDictionary<string, ForeignSignature> imports)
        {
            CheckThreadOwner(owner); CheckHttpsBuffer(buffer, count, true);
            LoadHttpsRequest(token, owner, false);
            Emit(0xC7, 0x40, 0x20); Int32(2); // cannot retry this request
            int record = SaveRax(), cursor = NewSlot(), remaining = NewSlot(), written = NewSlot(), length = NewSlot();
            LoadSlot(buffer); StoreSlot(cursor); LoadSlot(count); StoreSlot(remaining);
            var failed = new Label(); var receive = new Label(); var loop = new Label();
            var noProgress = new Label(); var done = new Label();
            // Send no optional pointer, so WinHTTP never retains a caller
            // buffer after the synchronous WinHttpWriteData call.
            LoadPointerRcx(record); Emit(0x48, 0x8B, 0x49, 0x18);
            Emit(0x31, 0xD2, 0x45, 0x31, 0xC0, 0x45, 0x31, 0xC9);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0);
            LoadSlot(count); ValueToRax(); Emit(0x48, 0x89, 0x44, 0x24, 0x28);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x30); Int32(0);
            CallImport(imports["WinHttpSendRequest"].IatOffset);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            LoadSlot(remaining); ValueToRax(); Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, receive);
            Mark(loop);
            ClearNamedRoot(written);
            LoadPointerRcx(record); Emit(0x48, 0x8B, 0x49, 0x18);
            LoadPointerRdx(cursor); LoadR8(remaining);
            Emit(0x4C, 0x8D, 0x8C, 0x24); Int32(written);
            CallImport(imports["WinHttpWriteData"].IatOffset);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            Emit(0x8B, 0x84, 0x24); Int32(written);
            Emit(0x85, 0xC0); JumpCondition(0x84, noProgress);
            Emit(0x48, 0x3B, 0x84, 0x24); Int32(remaining);
            RuntimeCheck(0x86, "https: invalid write count");
            Emit(0x48, 0x01, 0x84, 0x24); Int32(cursor);
            Emit(0x48, 0x29, 0x84, 0x24); Int32(remaining);
            JumpCondition(0x85, loop);
            Mark(receive);
            LoadPointerRcx(record); Emit(0x48, 0x8B, 0x49, 0x18);
            Emit(0x31, 0xD2); CallImport(imports["WinHttpReceiveResponse"].IatOffset);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            // Query numeric status (DWORD, not text) before publishing response.
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(length); Int32(4);
            LoadPointerRcx(record); Emit(0x4C, 0x8D, 0x49, 0x24, 0x48, 0x8B, 0x49, 0x18);
            Emit(0xBA); Int32(0x20000013); // STATUS_CODE | FLAG_NUMBER
            Emit(0x45, 0x31, 0xC0);
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(length);
            Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x28); Int32(0);
            CallImport(imports["WinHttpQueryHeaders"].IatOffset);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            Emit(0x83, 0xBC, 0x24); Int32(length); Emit(4);
            RuntimeCheck(0x84, "https: invalid status size");
            LoadPointerRcx(record); Emit(0xC7, 0x41, 0x20); Int32(3);
            HttpsClearError(); LoadInteger(1); Jump(done);
            Mark(noProgress);
            Emit(0xB8); Int32(29); // ERROR_WRITE_FAULT
            Emit(0x89, 0x05); DataReference(HttpsRegistry() + 16);
            LoadInteger(0); Jump(done);
            Mark(failed); HttpsSaveError(); LoadInteger(0);
            Mark(done);
        }

        public void MachineHttpsStatus(int token, ForeignSignature owner)
        {
            LoadHttpsRecord(token, owner);
            var ready = new Label(); var absent = new Label(); var done = new Label();
            Emit(0x83, 0x78, 0x20, 3); JumpCondition(0x84, ready);
            Emit(0x83, 0x78, 0x20, 4); JumpCondition(0x85, absent);
            Mark(ready); Emit(0x8B, 0x40, 0x24); RaxToValue(); Jump(done);
            Mark(absent); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineHttpsRead(int token, int buffer, int count, ForeignSignature owner, ForeignSignature read)
        {
            CheckThreadOwner(owner); CheckHttpsBuffer(buffer, count, false);
            LoadHttpsRequest(token, owner, true);
            var eof = new Label(); var failed = new Label(); var done = new Label();
            Emit(0x83, 0x78, 0x20, 4); JumpCondition(0x84, eof);
            int record = SaveRax(), bytes = NewSlot(); ClearNamedRoot(bytes);
            LoadPointerRdx(buffer); LoadR8(count);
            Emit(0x4C, 0x8D, 0x8C, 0x24); Int32(bytes);
            CallImport(read.IatOffset);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            Emit(0x8B, 0x84, 0x24); Int32(bytes);
            Emit(0x48, 0x3B, 0x84, 0x24); Int32(count); RuntimeCheck(0x86, "https: invalid read count");
            Emit(0x85, 0xC0); var data = new Label(); JumpCondition(0x85, data);
            LoadPointerRcx(record); Emit(0xC7, 0x41, 0x20); Int32(4);
            Mark(data); HttpsClearError(); RaxToValue(); Jump(done);
            Mark(eof); HttpsClearError(); LoadInteger(0); Jump(done);
            Mark(failed);
            HttpsSaveError(); LoadPointerRcx(record); Emit(0xC7, 0x41, 0x20); Int32(2);
            LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineHttpsAvailable(int token, ForeignSignature owner, ForeignSignature available)
        {
            LoadHttpsRequest(token, owner, true);
            var eof = new Label(); var failed = new Label(); var done = new Label();
            Emit(0x83, 0x78, 0x20, 4); JumpCondition(0x84, eof);
            int bytes = NewSlot(); ClearNamedRoot(bytes);
            Emit(0x48, 0x8D, 0x94, 0x24); Int32(bytes);
            CallImport(available.IatOffset);
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            Emit(0x8B, 0x84, 0x24); Int32(bytes);
            HttpsClearError(); RaxToValue(); Jump(done);
            Mark(eof); HttpsClearError(); LoadInteger(0); Jump(done);
            Mark(failed); HttpsSaveError(); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineHttpsHeaders(int token, int name, int buffer, int capacity,
            ForeignSignature owner, ForeignSignature query)
        {
            CheckThreadOwner(owner);
            bool sizeOnly = buffer < 0;
            if (!sizeOnly) CheckHttpsBuffer(buffer, capacity, false, true);
            int bytes = NewSlot();
            if (sizeOnly) ClearNamedRoot(bytes);
            else { LoadSlot(capacity); StoreSlot(bytes); }
            LoadHttpsRequest(token, owner, true);
            Emit(0xBA); Int32(name < 0 ? 22 : 65535); // RAW_HEADERS_CRLF or CUSTOM
            if (name < 0) Emit(0x45, 0x31, 0xC0); else LoadR8(name);
            if (sizeOnly) Emit(0x45, 0x31, 0xC9); else LoadR9(buffer);
            Emit(0x48, 0x8D, 0x84, 0x24); Int32(bytes);
            Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x28); Int32(0);
            CallImport(query.IatOffset);
            var failed = new Label(); var realError = new Label(); var done = new Label();
            Emit(0x85, 0xC0); JumpCondition(0x84, failed);
            Emit(0x8B, 0x84, 0x24); Int32(bytes);
            if (!sizeOnly)
            {
                Emit(0x48, 0x83, 0xC0, 2);
                Emit(0x48, 0x3B, 0x84, 0x24); Int32(capacity);
                RuntimeCheck(0x86, "https: invalid response header size");
                Emit(0x48, 0x83, 0xE8, 2);
            }
            HttpsClearError(); RaxToValue(); Jump(done);
            Mark(failed); HttpsSaveError();
            if (sizeOnly)
            {
                // Null output is the documented sizing query: ERROR_INSUFFICIENT_BUFFER.
                Emit(0x83, 0xF8, 122); JumpCondition(0x85, realError);
                Emit(0x8B, 0x84, 0x24); Int32(bytes);
                HttpsClearError(); RaxToValue(); Jump(done);
            }
            Mark(realError); LoadInteger(ulong.MaxValue);
            Mark(done);
        }

        public void MachineHttpsStats(ForeignSignature owner, bool error)
        {
            CheckThreadOwner(owner);
            if (error) { Emit(0x8B, 0x05); DataReference(HttpsRegistry() + 16); }
            else { Emit(0x48, 0x8B, 0x05); DataReference(HttpsRegistry() + 8); }
            RaxToValue();
        }

        public void MachineHttpsClose(int token, ForeignSignature owner)
        {
            LoadHttpsRecord(token, owner);
            Emit(0x48, 0x89, 0xC1); CallRaw(httpsCloseSlot);
        }

        public void MachineHttpsCloseAll(ForeignSignature owner)
        {
            CheckThreadOwner(owner); CallRaw(httpsCloseAll);
        }

        public void EmitHttpsRuntime(ForeignSignature close)
        {
            int registry = HttpsRegistry();
            Mark(httpsFind); BeginFrame(false);
            var scan = new Label(); var miss = new Label(); var found = new Label();
            Emit(0x48, 0x89, 0xC8, 0x48, 0xC1, 0xE8, 0x3C, 0x83, 0xF8, 14);
            JumpCondition(0x85, miss);
            Emit(0x48, 0x8D, 0x05); DataReference(registry + HttpsHeaderSize);
            Emit(0xBA); Int32(HttpsCapacity);
            Mark(scan); Emit(0x48, 0x39, 0x08); JumpCondition(0x84, found);
            Emit(0x48, 0x83, 0xC0, HttpsSlotSize);
            Emit(0xFF, 0xCA); JumpCondition(0x85, scan);
            Mark(miss); Emit(0x31, 0xC0);
            Mark(found); EndFrame(false);

            // Release handles in child-to-parent order. Unpublished failed
            // opens use this helper too. The first failed close is retained.
            Mark(httpsRelease); BeginFrame(false);
            int record = NewSlot(); Emit(0x48, 0x89, 0x8C, 0x24); Int32(record);
            var failed = new Label(); var released = new Label();
            for (int offset = 24; offset >= 8; offset -= 8)
            {
                var skip = new Label();
                LoadPointerRcx(record); Emit(0x48, 0x8B, 0x49, (byte)offset);
                Emit(0x48, 0x85, 0xC9); JumpCondition(0x84, skip);
                CallImport(close.IatOffset);
                Emit(0x85, 0xC0); JumpCondition(0x84, failed);
                LoadPointerRcx(record); Emit(0x48, 0xC7, 0x41, (byte)offset); Int32(0);
                Mark(skip);
            }
            LoadInteger(1); Jump(released);
            Mark(failed); HttpsSaveError(); LoadInteger(0);
            Mark(released); EndFrame(false);

            Mark(httpsCloseSlot); BeginFrame(false);
            int slot = NewSlot(); Emit(0x48, 0x89, 0x8C, 0x24); Int32(slot);
            Emit(0xC7, 0x41, 0x20); Int32(5);
            CallRaw(httpsRelease);
            ValueToRax(); var closeDone = new Label();
            Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, closeDone);
            LoadPointerRcx(slot);
            Emit(0x48, 0xC7, 0x01); Int32(0);
            Emit(0x48, 0xC7, 0x41, 0x20); Int32(0);
            Emit(0x48, 0xFF, 0x0D); DataReference(registry + 8);
            HttpsClearError(); LoadInteger(1);
            Mark(closeDone); EndFrame(false);

            Mark(httpsCloseAll); BeginFrame(false);
            Emit(0x48, 0x8D, 0x05); DataReference(registry + HttpsHeaderSize);
            int cursor = SaveRax(), remaining = NewSlot(), closed = NewSlot();
            LoadInteger(HttpsCapacity); StoreSlot(remaining);
            LoadInteger(0); StoreSlot(closed);
            var next = new Label(); var skipClose = new Label();
            Mark(next); LoadPointerRcx(cursor);
            Emit(0x48, 0x83, 0x39, 0); JumpCondition(0x84, skipClose);
            CallRaw(httpsCloseSlot);
            ValueToRax(); CheckRaxNonzero("https: close-all failed");
            Emit(0x48, 0xFF, 0x84, 0x24); Int32(closed);
            Mark(skipClose);
            Emit(0x48, 0x83, 0x84, 0x24); Int32(cursor); Emit(HttpsSlotSize);
            Emit(0x48, 0xFF, 0x8C, 0x24); Int32(remaining); JumpCondition(0x85, next);
            LoadSlot(closed); EndFrame(false);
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

        public void ForeignCall(ForeignSignature signature, int[] slots, bool discardResult = false, int aggregateResult = -1)
        {
            // A large returned record adds a hidden first ABI argument.
            // All subsequent positions (including XMM choices and stack slots)
            // shift by one. The existing 12-slot outgoing area remains bounded.
            int shift = signature.HasHiddenAggregateResult ? 1 : 0;
            int total = slots.Length + shift;
            if (total > 12 || (signature.Result == ForeignKind.Aggregate && aggregateResult < 0))
                throw new InvalidOperationException("Invalid aggregate ABI call.");
            for (int i = 4; i < total; i++)
            {
                Emit(0x48, 0x8B, 0x84, 0x24); Int32(slots[i - shift]);
                Emit(0x48, 0x89, 0x84, 0x24); Int32(i * 8);
            }
            for (int i = 0; i < Math.Min(4, total); i++)
            {
                if (i < shift) { LoadPointerRcx(aggregateResult); continue; }
                int slot = slots[i - shift];
                ForeignKind kind = signature.Parameters[i - shift];
                if (kind == ForeignKind.F64 || kind == ForeignKind.F32 ||
                    kind == ForeignKind.TypedFloat64 || kind == ForeignKind.TypedFloat32)
                {
                    Emit(kind == ForeignKind.F32 || kind == ForeignKind.TypedFloat32 ? (byte)0xF3 : (byte)0xF2,
                        0x0F, 0x10, (byte)(0x84 + i * 8), 0x24); Int32(slot);
                }
                else
                {
                    switch (i)
                    {
                        case 0: LoadPointerRcx(slot); break;
                        case 1: LoadPointerRdx(slot); break;
                        case 2: LoadR8(slot); break;
                        case 3: LoadR9(slot); break;
                    }
                }
            }
            CallImport(signature.IatOffset);
            if (signature.Result == ForeignKind.Aggregate)
            {
                if (shift == 0)
                {
                    RaxToValue();
                    MachineStore(aggregateResult, signature.ResultAggregateSize * 8, false);
                }
                else CheckRaxEqualsSlot(aggregateResult, "extern: aggregate return pointer mismatch");
                LoadSlot(aggregateResult);
                return;
            }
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

        private bool Referenced(Label label)
        {
            return branches.Exists(b => b.Target == label);
        }

        private void EmitFatalMessage()
        {
            if (Referenced(fatalMessage))
            {
                Mark(fatalMessage); BeginFrame(false);
                Emit(0x48, 0x8D, 0x0D); DataReference(PeWriter.StringNewLineFormat);
                CallImport(PeWriter.PrintfIat);
                Emit(0xB9); Int32(2);
                CallImport(PeWriter.ExitIat);
                Emit(0x0F, 0x0B);
                EndFrame(false);
            }
        }

        private readonly Label fatalMessage = new Label();

        public void RuntimeFailure(string message)
        {
            if (Target != NativeTarget.Windows)
            {
                Emit(Freestanding.Abort);
                return;
            }
            if (nativeThreadFrame)
            {
                // CreateThread workers deliberately never enter the CRT or
                // managed collector. Report a fatal guard via Win32 stdout
                // (best effort if the process has no console/output handle).
                byte[] bytes = Encoding.UTF8.GetBytes("STL runtime error: " + message + "\r\n");
                int threadOffset;
                if (!threadRuntimeMessages.TryGetValue(message, out threadOffset))
                {
                    threadOffset = ReserveData(bytes, 1);
                    threadRuntimeMessages.Add(message, threadOffset);
                }
                Emit(0xB9); Int32(-11); // STD_OUTPUT_HANDLE
                CallImport(threadStdHandle.IatOffset);
                Emit(0x48, 0x89, 0xC1); // handle
                Emit(0x48, 0x8D, 0x15); DataReference(threadOffset); // buffer
                Emit(0x41, 0xB8); Int32(bytes.Length);
                // Rootless frames have an unused 16-byte root header.
                Emit(0x4C, 0x8D, 0x4C, 0x24, 0x60); // &bytesWritten (DWORD)
                Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0); // lpOverlapped
                CallImport(threadWriteFile.IatOffset);
                Emit(0xB9); Int32(2);
                CallImport(threadExitProcess.IatOffset);
                Emit(0x0F, 0x0B);
                return;
            }
            int offset;
            if (!runtimeMessages.TryGetValue(message, out offset))
            {
                offset = ReserveData(Encoding.UTF8.GetBytes("STL runtime error: " + message + "\0"), 1);
                runtimeMessages.Add(message, offset);
            }
            // The shared, non-returning helper receives the message in RDX.
            Emit(0x48, 0x8D, 0x15); DataReference(offset);
            CallRaw(fatalMessage);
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

        // Packed transfers expose only the payload, never GC headers or
        // managed interior pointers. Importing is restricted to integer tags.
        private void PackedIntegerBytes(int tag)
        {
            if (tag < 4 || tag > 12) throw new ArgumentOutOfRangeException(nameof(tag));
            CompareRaxConstant(10000000);
            RuntimeCheck(0x86, "binary array: element count exceeds 10000000");
            int width = PackedWidth(tag);
            if (width == 0)
            {
                Emit(0x48, 0x83, 0xC0, 0x07);
                Emit(0x48, 0xC1, 0xE8, 0x03); // ceil(count/8)
            }
            else if (width != 1)
                Emit(0x48, 0xC1, 0xE0, (byte)(width == 2 ? 1 : width == 4 ? 2 : 3));
            CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, "binary array: payload exceeds 64 MiB");
        }

        public void PackedArrayByteSize(int array, int tag)
        {
            LoadPointerRcx(array);
            CheckRcxNonzero("binary array: null array");
            Emit(0x83, 0x79, 0xFC, 0x04); RuntimeCheck(0x84, "binary array: packed storage required");
            Emit(0x80, 0x79, 0x08, (byte)tag);
            RuntimeCheck(0x84, "binary array: element type mismatch");
            Emit(0x48, 0x8B, 0x01); // mov rax,[rcx] (element count)
            PackedIntegerBytes(tag);
            RaxToValue();
        }

        // Query the existing array's payload without the transfer API's
        // integer-only restriction or 64 MiB serialization limit.
        public void ArrayPayloadSize(int tag)
        {
            ValueToRax();
            Emit(0x48, 0x89, 0xC1); // mov rcx,rax
            CheckRcxNonzero("sizeof: null array");
            Emit(0x83, 0x79, 0xFC, (byte)(tag == 0 ? 2 : 4));
            RuntimeCheck(0x84, "sizeof: array storage kind mismatch");
            if (tag != 0)
            {
                Emit(0x80, 0x79, 0x08, (byte)tag);
                RuntimeCheck(0x84, "sizeof: array element type mismatch");
            }
            Emit(0x48, 0x8B, 0x01); // element count
            int width = tag == 0 ? 16 : PackedWidth(tag);
            if (width == 0)
            {
                Emit(0x48, 0x83, 0xC0, 0x07); // ceil(count/8)
                Emit(0x48, 0xC1, 0xE8, 0x03);
            }
            else if (width > 1)
                Emit(0x48, 0xC1, 0xE0, (byte)(width == 16 ? 4 : width == 8 ? 3 : width == 4 ? 2 : 1));
            RaxToValue();
        }

        public void StringByteSize()
        {
            ValueToRax();
            Emit(0x48, 0x89, 0xC1); // strlen argument
            CallImport(PeWriter.StrlenIat);
            RaxToValue();
        }

        // All language-level text uses the ordinary packed uint8 payload:
        // [uint64 length][tag=6, encoding ID, six reserved bytes][bytes...].
        // Raw UTF-8 NUL-terminated buffers remain internal ABI temporaries only.
        private readonly Label textCodec = new Label();
        private bool textCodecUsed;

        private void SetTextEncoding(int array, int id)
        {
            LoadSlot(id); ValueToRax();
            CompareRaxConstant(7); RuntimeCheck(0x86, "unknown text encoding ID");
            LoadPointerRcx(array);
            Emit(0x88, 0x41, 0x09); // mov byte [rcx+9],al
            LoadSlot(array);
        }

        public void LoadTextEncoding()
        {
            int array = NewSlot(); StoreSlot(array);
            ArrayPayloadSize(6); // validate the packed representation
            LoadPointerRcx(array);
            Emit(0x0F, 0xB6, 0x41, 0x09); RaxToValue();
        }

        public void LoadTextLiteral(byte[] bytes, byte encoding)
        {
            if (bytes.Length > 10000000)
                throw new CompilerException("Native: text literal exceeds 10000000 bytes.", 0);
            int source = ReserveData(bytes, 1);
            LoadNumber(bytes.Length); NewArray(6);
            int array = NewSlot(); StoreSlot(array);
            if (bytes.Length != 0)
            {
                LoadPointerRcx(array); Emit(0x48, 0x83, 0xC1, 0x10);
                Emit(0x48, 0x8D, 0x15); DataReference(source);
                Emit(0x41, 0xB8); Int32(bytes.Length);
                CallImport(PeWriter.MemcpyIat);
            }
            int id = NewSlot(); LoadInteger(encoding); StoreSlot(id);
            SetTextEncoding(array, id);
        }

        // XMM0 is a raw uint8 (ABI word); make a one-byte packed array.
        public void ByteToTextArray()
        {
            int value = NewSlot(); StoreSlot(value);
            LoadNumber(1); NewArray(6); int array = NewSlot(); StoreSlot(array);
            int index = NewSlot(); LoadNumber(0); StoreSlot(index);
            ArraySet(array, index, value, 6);
            LoadSlot(array);
        }

        // Copy bytes, not characters; never change the source object's encoding.
        public void CopyTextBytes(int id)
        {
            int source = NewSlot(); StoreSlot(source);
            ArrayPayloadSize(6); int length = NewSlot(); StoreSlot(length);
            ValueToRax(); RaxToNumber(); NewArray(6);
            int array = NewSlot(); StoreSlot(array);
            LoadPointerRcx(array); Emit(0x48, 0x83, 0xC1, 0x10);
            LoadPointerRdx(source); Emit(0x48, 0x83, 0xC2, 0x10);
            LoadR8(length); CallImport(PeWriter.MemcpyIat);
            SetTextEncoding(array, id);
        }

        // Copy from a legacy internal C string to the public packed representation.
        public void RawUtf8ToText()
        {
            int raw = NewSlot(); StoreSlot(raw);
            LoadPointerRcx(raw); CallImport(PeWriter.StrlenIat);
            CompareRaxConstant(10000000); RuntimeCheck(0x86, "text exceeds 10000000 bytes");
            int length = SaveRax();
            RaxToNumber(); NewArray(6);
            int array = NewSlot(); StoreSlot(array);
            LoadPointerRcx(array); Emit(0x48, 0x83, 0xC1, 0x10);
            LoadPointerRdx(raw); LoadR8(length); CallImport(PeWriter.MemcpyIat);
            int id = NewSlot(); LoadInteger(2); StoreSlot(id);
            SetTextEncoding(array, id);
        }

        // Freestanding codec uses the Win64 ABI: source object, destination
        // bytes (or NULL for measuring), capacity, and output encoding ID.
        private void TextCodecCall(int source, int destination, bool packedDestination, int capacity, int id)
        {
            textCodecUsed = true;
            LoadPointerRcx(source);
            if (destination < 0) Emit(0x31, 0xD2);
            else
            {
                LoadPointerRdx(destination);
                if (packedDestination) Emit(0x48, 0x83, 0xC2, 0x10);
            }
            LoadR8(capacity); LoadR9(id);
            CallRaw(textCodec);
            CompareRaxConstant(ulong.MaxValue);
            RuntimeCheck(0x85, "invalid text or unrepresentable character in encoding");
        }

        private int MeasureText(int source, int id)
        {
            LoadSlot(source); ArrayPayloadSize(6); // checked input object
            int limit = NewSlot(); LoadInteger(40000000); StoreSlot(limit);
            TextCodecCall(source, -1, false, limit, id);
            return SaveRax();
        }

        // Convert between encodings, returning a new packed text array.
        public void TranscodeText(int id)
        {
            int source = NewSlot(); StoreSlot(source);
            int length = MeasureText(source, id);
            LoadSlot(length); ValueToRax(); RaxToNumber(); NewArray(6);
            int array = NewSlot(); StoreSlot(array);
            TextCodecCall(source, array, true, length, id);
            CheckRaxEqualsSlot(length, "text conversion length changed");
            SetTextEncoding(array, id);
        }

        // Adapt a public text array to existing UTF-8 CRT/WinAPI internals.
        public void TextToRawUtf8()
        {
            int source = NewSlot(); StoreSlot(source);
            int id = NewSlot(); LoadInteger(2); StoreSlot(id);
            int length = MeasureText(source, id);
            LoadSlot(length); ValueToRax();
            Emit(0x48, 0x8D, 0x48, 0x01); // allocation adds trailing NUL
            AllocateString(); int raw = SaveRax();
            TextCodecCall(source, raw, false, length, id);
            CheckRaxEqualsSlot(length, "text conversion length changed");
            LoadPointerRcx(raw); CallImport(PeWriter.StrlenIat);
            CheckRaxEqualsSlot(length, "embedded NUL cannot be passed to a C text API");
            LoadSlot(raw);
        }

        private void EmitTextCodecRuntime()
        {
            if (!textCodecUsed) return;
            while (code.Count % 16 != 0) Emit(0x90);
            Mark(textCodec);
            Emit(TextCodecBlob.Code);
        }

        private void CheckPackedCapacity(int bytes, int capacity)
        {
            LoadSlot(bytes); ValueToRax();
            Emit(0x48, 0x3B, 0x84, 0x24); Int32(capacity);
            RuntimeCheck(0x86, "binary array: buffer capacity too small");
        }

        private void CopyPackedToMemory(int array, int address, int bytes)
        {
            CheckBinaryBuffer(address, bytes, "binary array");
            LoadPointerRcx(address); LoadPointerRdx(array);
            Emit(0x48, 0x83, 0xC2, 0x10); // payload begins at array+16
            LoadR8(bytes); CallImport(PeWriter.MemmoveIat);
        }

        public void ArrayToMemory(int array, int tag)
        {
            PackedArrayByteSize(array, tag);
            int bytes = NewSlot(); StoreSlot(bytes);
            MachineAlloc(); // no managed GC; zero length rejected
            int address = NewSlot(); StoreSlot(address);
            CopyPackedToMemory(array, address, bytes);
            LoadSlot(address);
        }

        public void ArrayWriteMemory(int array, int address, int capacity, int tag)
        {
            PackedArrayByteSize(array, tag);
            int bytes = NewSlot(); StoreSlot(bytes);
            CheckPackedCapacity(bytes, capacity);
            CopyPackedToMemory(array, address, bytes);
            LoadSlot(bytes);
        }

        public void MemoryToArray(int address, int capacity, int tag)
        {
            ValueToRax();
            CheckRaxNonzero("binary array: zero element count");
            int count = SaveRax();
            PackedIntegerBytes(tag);
            int bytes = SaveRax();
            CheckPackedCapacity(bytes, capacity);
            CheckBinaryBuffer(address, bytes, "binary array");

            LoadSlot(count); ValueToRax(); RaxToNumber(); // bounded count is exact
            NewArray(tag);
            int array = NewSlot(); StoreSlot(array); // managed root
            LoadPointerRcx(array); Emit(0x48, 0x83, 0xC1, 0x10);
            LoadPointerRdx(address); LoadR8(bytes); CallImport(PeWriter.MemmoveIat);
            if (tag == 4)
            {
                // Canonical uint1 serialization: clear unused high bits.
                LoadPointerRcx(count);
                Emit(0x83, 0xE1, 0x07); // remainder = count & 7
                var aligned = new Label(); JumpCondition(0x84, aligned);
                Emit(0xB8); Int32(1);
                Emit(0xD3, 0xE0, 0xFF, 0xC8); // (1 << cl) - 1
                LoadPointerRdx(array); LoadR8(bytes);
                Emit(0x42, 0x20, 0x44, 0x02, 0x0F); // and byte [rdx+r8+15],al
                Mark(aligned);
            }
            LoadSlot(array);
        }

        // The builder owns both private arrays. The destination was
        // allocated at a larger capacity; count is the initialized prefix.
        // Copy element payloads/tags, not the allocation or length headers.
        public void CopyArrayPrefix(int source, int destination, int count, int packedTag)
        {
            LoadSlot(count);
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax,xmm0
            if (packedTag == 0)
                Emit(0x48, 0xC1, 0xE0, 0x04); // 16 bytes per legacy element
            else
            {
                int width = PackedWidth(packedTag);
                if (width == 0)
                    Emit(0x48, 0x83, 0xC0, 0x07, 0x48, 0xC1, 0xE8, 0x03); // ceil(count/8)
                else if (width != 1)
                    Emit(0x48, 0xC1, 0xE0, (byte)(width == 2 ? 1 : width == 4 ? 2 : 3));
            }
            Emit(0x49, 0x89, 0xC0); // mov r8,rax (byte count)
            LoadPointerRcx(destination);
            Emit(0x48, 0x83, 0xC1, (byte)(packedTag == 0 ? 8 : 16));
            LoadPointerRdx(source);
            Emit(0x48, 0x83, 0xC2, (byte)(packedTag == 0 ? 8 : 16));
            CallImport(PeWriter.MemmoveIat);
        }

        // Shrink the visible length of the private builder without moving it.
        // Its tracked allocation size remains unchanged for the collector.
        public void SetArrayLogicalLength(int array, int count)
        {
            LoadSlot(count);
            Emit(0xF2, 0x0F, 0x2C, 0xC0); // cvttsd2si eax,xmm0
            LoadPointerRdx(array);
            Emit(0x48, 0x89, 0x02); // mov [rdx],rax
        }

        // Closure records/cells are private legacy arrays, not STL arrays.
        // Trace payload words conservatively, including exact integer payloads.
        public void LoadClosureField(int record, int index)
        {
            LoadPointerRdx(record);
            int offset = checked(8 + index * 16);
            Emit(0x48, 0x83, 0xBA); Int32(offset + 8); Emit(0x00);
            RuntimeCheck(0x85, "uninitialized closure cell");
            Emit(0xF2, 0x0F, 0x10, 0x82); Int32(offset);
        }

        public void StoreClosureField(int record, int index)
        {
            LoadPointerRdx(record);
            int offset = checked(8 + index * 16);
            Emit(0xF2, 0x0F, 0x11, 0x82); Int32(offset);
            Emit(0x48, 0xC7, 0x82); Int32(offset + 8); Int32(3);
        }

        public int NewClosureGlobal() { return ReserveData(new byte[8], 8); }
        public void StoreClosureGlobal(int data)
        {
            ValueToRax();
            Emit(0x48, 0x89, 0x05); DataReference(data);
        }
        public void LoadClosureGlobal(int data)
        {
            Emit(0x48, 0x8B, 0x05); DataReference(data);
            RaxToValue();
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
            Emit(0x80, 0x7A, 0x08, (byte)tag); // shared element tag (next byte = encoding)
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

        // Aligned Win64 words. Only Requested has multiple writers. The owner
        // publishes Completed after the sweep, never from a fresh request load.
        private const int Requested = 0, Completed = 8, Collections = 16, LastFreed = 24,
            Freed = 32, Peak = 40, Objects = 48, Threshold = 56, Disabled = 64;
        private int gcState = -1;

        public void EnableGcControl()
        {
            var data = new byte[Disabled + 8];
            BitConverter.GetBytes(8388608L).CopyTo(data, Threshold);
            gcState = ReserveData(data, 16);
        }

        private void GcAutoFlags()
        {
            Emit(0x48, 0x8B, 0x05); DataReference(gcState + Disabled);
            Emit(0x48, 0x85, 0xC0);
        }

        private void GcExchangeDisabled()
        {
            Emit(0x48, 0x87, 0x05); DataReference(gcState + Disabled);
        }

        private void GcEnabledResult()
        {
            Emit(0x48, 0x83, 0xF0, 0x01); // invert disabled bit
            RaxToValue();
        }

        private void GcPendingFlags()
        {
            Emit(0x48, 0x8B, 0x05); DataReference(gcState + Requested);
            Emit(0x48, 0x3B, 0x05); DataReference(gcState + Completed);
        }

        private void GcRequest()
        {
            Emit(0xB8); Int32(1);
            Emit(0xF0, 0x48, 0x0F, 0xC1, 0x05); DataReference(gcState + Requested);
            Emit(0x48, 0xFF, 0xC0);
            RuntimeCheck(0x85, "gc: request counter exhausted");
            RaxToValue();
        }

        private void GcPoll()
        {
            var idle = new Label(); var done = new Label();
            GcPendingFlags(); JumpCondition(0x84, idle);
            CallRaw(heapCollect);
            LoadInteger(1); Jump(done);
            Mark(idle); LoadInteger(0);
            Mark(done);
        }

        private void PollAfterJoin()
        {
            if (gcState < 0) return;
            var done = new Label();
            GcAutoFlags(); JumpCondition(0x85, done);
            GcPendingFlags(); JumpCondition(0x84, done);
            int result = NewSlot(); StoreSlot(result);
            CallRaw(heapCollect);
            LoadSlot(result);
            Mark(done);
        }

        public void GcControl(string name, ForeignSignature owner)
        {
            if (gcState < 0) throw new InvalidOperationException("Missing GC control state.");
            int offset;
            switch (name)
            {
                case "gcEnabled": GcAutoFlags(); GcEnabledResult(); return;
                case "gcDisable":
                case "gcEnable":
                    CheckThreadOwner(owner);
                    Emit(0xB8); Int32(name == "gcDisable" ? 1 : 0);
                    GcExchangeDisabled();
                    GcEnabledResult(); return;
                case "gcRequest": GcRequest(); return;
                case "gcPending":
                    GcPendingFlags();
                    Emit(0x0F, 0x97, 0xC0, 0x0F, 0xB6, 0xC0); // requested > completed
                    RaxToValue(); return;
                case "gcRequested": offset = Requested; break;
                case "gcCompleted": offset = Completed; break;
                case "gcPoll": CheckThreadOwner(owner); GcPoll(); return;
                case "gcCollections": offset = Collections; break;
                case "gcLastFreedBytes": offset = LastFreed; break;
                case "gcFreedBytes": offset = Freed; break;
                case "gcPeakBytes": offset = Peak; break;
                case "gcLiveObjects": offset = Objects; break;
                case "gcThreshold": offset = Threshold; break;
                case "gcBudgetBytes":
                    Emit(0x48, 0x8B, 0x05); DataReference(PeWriter.GcBudget);
                    RaxToValue(); return;
                case "gcSetThreshold":
                    int size = NewSlot(); StoreSlot(size);
                    CheckThreadOwner(owner);
                    LoadSlot(size); ValueToRax();
                    CompareRaxConstant(131072); RuntimeCheck(0x83, "gc: threshold below 128 KiB");
                    CompareRaxConstant(67108864); RuntimeCheck(0x86, "gc: threshold above 64 MiB");
                    Emit(0x48, 0x87, 0x05); DataReference(gcState + Threshold);
                    RaxToValue(); return;
                default: throw new InvalidOperationException("Unknown GC operation.");
            }
            Emit(0x48, 0x8B, 0x05); DataReference(gcState + offset);
            RaxToValue();
        }

        private void GcBeginSweep(int ticket, int before)
        {
            Emit(0x48, 0x8B, 0x05); DataReference(gcState + Requested);
            Emit(0x48, 0x89, 0x84, 0x24); Int32(ticket);
            Emit(0x48, 0x8B, 0x05); DataReference(PeWriter.GcLive);
            Emit(0x48, 0x89, 0x84, 0x24); Int32(before);
        }

        private void GcFinishSweep(int ticket, int before)
        {
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(before);
            Emit(0x48, 0x2B, 0x05); DataReference(PeWriter.GcLive);
            Emit(0x48, 0x89, 0x05); DataReference(gcState + LastFreed);
            Emit(0x48, 0x01, 0x05); DataReference(gcState + Freed);
            Emit(0x48, 0xFF, 0x05); DataReference(gcState + Collections);
            Emit(0x48, 0x8B, 0x84, 0x24); Int32(ticket);
            Emit(0x48, 0x89, 0x05); DataReference(gcState + Completed);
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
            EmitTextCodecRuntime();
            if (rawTracker >= 0) EmitRawTracker();
        }

        // Manual-heap metadata is not in the GC list and never precedes the
        // user payload. Pass the original CRT pointer to DLLs. The helpers
        // run on the STL thread, just like the existing heap runtime.
        private void EmitRawTracker()
        {
            int head = RawTracker(), bytes = head + 8, count = head + 16;
            bool resize = Referenced(rawReallocate);
            bool release = Referenced(rawFree);
            if (resize || release || Referenced(rawFind))
            {
                // RCX=input pointer; RAX=node or zero; RDX=offset; R8=link to node.
                Mark(rawFind); BeginFrame(false);
                var loop = new Label(); var advance = new Label();
                var miss = new Label(); var found = new Label();
                Emit(0x4C, 0x8D, 0x05); DataReference(head);
                Mark(loop);
                Emit(0x49, 0x8B, 0x00); // rax=[r8]
                Emit(0x48, 0x85, 0xC0); JumpCondition(0x84, miss);
                Emit(0x48, 0x89, 0xCA); // rdx=rcx
                Emit(0x48, 0x2B, 0x50, 0x08); JumpCondition(0x82, advance);
                Emit(0x48, 0x3B, 0x50, 0x10); JumpCondition(0x82, found);
                Mark(advance);
                Emit(0x49, 0x89, 0xC0); Jump(loop); // next link is at node offset 0
                Mark(miss); Emit(0x31, 0xD2);
                Mark(found); EndFrame(false);
            }
            if (resize || Referenced(rawAllocate))
            {
                // RCX=requested size, returns the original zeroed CRT pointer.
                Mark(rawAllocate); BeginFrame(false);
                int size = NewSlot();
                Emit(0x48, 0x89, 0x8C, 0x24); Int32(size);
                LoadPointerRdx(size); Emit(0xB9); Int32(1);
                CallImport(PeWriter.CallocIat);
                CheckRaxNonzero("memAlloc: allocation failed");
                int payload = SaveRax();
                Emit(0xB9); Int32(1); Emit(0xBA); Int32(24);
                CallImport(PeWriter.CallocIat);
                CheckRaxNonzero("memAlloc: allocation metadata failed");
                // Node fields: next, payload, size. Publish only initialized nodes.
                Emit(0x48, 0x8B, 0x15); DataReference(head);
                Emit(0x48, 0x89, 0x10);
                LoadPointerRdx(payload); Emit(0x48, 0x89, 0x50, 0x08);
                LoadPointerRdx(size); Emit(0x48, 0x89, 0x50, 0x10);
                Emit(0x48, 0x89, 0x05); DataReference(head);
                Emit(0x48, 0x01, 0x15); DataReference(bytes);
                Emit(0x48, 0xFF, 0x05); DataReference(count);
                LoadSlot(payload); ValueToRax(); EndFrame(false);
            }
            if (release)
            {
                // RCX=base or zero. Only exact live bases can be freed.
                Mark(rawFree); BeginFrame(false);
                var freeDone = new Label();
                Emit(0x48, 0x85, 0xC9); JumpCondition(0x84, freeDone);
                CallRaw(rawFind);
                CheckRaxNonzero("memFree: address is not a live STL allocation");
                Emit(0x48, 0x85, 0xD2);
                RuntimeCheck(0x84, "memFree: allocation base required");
                int node = SaveRax();
                Emit(0x48, 0x8B, 0x10); Emit(0x49, 0x89, 0x10); // *link=node->next
                Emit(0x48, 0x8B, 0x50, 0x10);
                Emit(0x48, 0x29, 0x15); DataReference(bytes);
                Emit(0x48, 0xFF, 0x0D); DataReference(count);
                Emit(0x48, 0x8B, 0x48, 0x08); CallImport(PeWriter.FreeIat);
                LoadPointerRcx(node); CallImport(PeWriter.FreeIat);
                Mark(freeDone); EndFrame(false);
            }
            if (resize)
            {
                // RCX=base or zero, RDX=new size. Retain the same list node, so
                // moved allocations never leave stale entries in the registry.
                Mark(rawReallocate); BeginFrame(false);
                var newAllocation = new Label(); var reallocDone = new Label();
                int requested = NewSlot();
                Emit(0x48, 0x89, 0x94, 0x24); Int32(requested);
                Emit(0x48, 0x85, 0xC9); JumpCondition(0x84, newAllocation);
                CallRaw(rawFind);
                CheckRaxNonzero("memRealloc: address is not a live STL allocation");
                Emit(0x48, 0x85, 0xD2);
                RuntimeCheck(0x84, "memRealloc: allocation base required");
                int originalNode = SaveRax();
                Emit(0x48, 0x8B, 0x48, 0x08);
                LoadPointerRdx(requested); CallImport(PeWriter.ReallocIat);
                CheckRaxNonzero("memRealloc: allocation failed");
                // No calls until registry is consistent again.
                LoadPointerRcx(originalNode);
                Emit(0x48, 0x8B, 0x51, 0x10);
                Emit(0x48, 0x29, 0x15); DataReference(bytes);
                Emit(0x48, 0x89, 0x41, 0x08);
                LoadPointerRdx(requested);
                Emit(0x48, 0x89, 0x51, 0x10);
                Emit(0x48, 0x01, 0x15); DataReference(bytes);
                Jump(reallocDone);
                Mark(newAllocation);
                LoadPointerRcx(requested); CallRaw(rawAllocate);
                Mark(reallocDone); EndFrame(false);
            }
        }

        private void EmitAllocator()
        {
            if (!Referenced(heapAllocate)) return;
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
            var collect = new Label();
            if (gcState >= 0)
            {
                GcAutoFlags(); JumpCondition(0x85, allocate);
                GcPendingFlags(); JumpCondition(0x85, collect);
                Emit(0x48, 0x8B, 0x84, 0x24); Int32(charge);
            }
            Emit(0x48, 0x03, 0x05); DataReference(PeWriter.GcBudget);
            if (gcState >= 0) { Emit(0x48, 0x3B, 0x05); DataReference(gcState + Threshold); }
            else { Emit(0x48, 0x3D); Int32(8388608); }
            JumpCondition(0x82, allocate);
            Mark(collect);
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
            if (gcState >= 0)
            {
                var skipPeak = new Label();
                Emit(0x48, 0xFF, 0x05); DataReference(gcState + Objects);
                Emit(0x48, 0x8B, 0x0D); DataReference(PeWriter.GcLive);
                Emit(0x48, 0x3B, 0x0D); DataReference(gcState + Peak);
                JumpCondition(0x86, skipPeak);
                Emit(0x48, 0x89, 0x0D); DataReference(gcState + Peak);
                Mark(skipPeak);
            }
            LoadPointerRcx(charge);
            Emit(0x48, 0x01, 0x0D); DataReference(PeWriter.GcBudget);
            Emit(0x48, 0x83, 0xC0, 0x10); // return payload, not allocation header
            Mark(done);
            EndFrame(false);
        }

        private void EmitCollector()
        {
            if (!Referenced(heapCollect)) return;
            Mark(heapCollect);
            BeginFrame(false);
            int link = NewSlot(); int changed = NewSlot();
            int ticket = -1, before = -1;
            if (gcState >= 0)
            {
                ticket = NewSlot(); before = NewSlot();
                GcBeginSweep(ticket, before);
            }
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
            if (gcState >= 0) { Emit(0x48, 0xFF, 0x0D); DataReference(gcState + Objects); }
            CallImport(PeWriter.FreeIat); Jump(sweep);
            Mark(keep);
            Emit(0x83, 0x61, 0x0C, 0xFE); // clear mark, preserve array flag
            Emit(0x48, 0x89, 0x8C, 0x24); Int32(link); Jump(sweep);
            Mark(done);
            Emit(0x31, 0xC0);
            Emit(0x48, 0x89, 0x05); DataReference(PeWriter.GcBudget);
            if (gcState >= 0) GcFinishSweep(ticket, before);
            Emit(0x48, 0x8B, 0x05); DataReference(PeWriter.GcLive);
            EndFrame(false);
        }

        // Private helper: RCX=UTF-8 source, RDX=UTF-16 destination or 0,
        // R8D=destination capacity. Use a non-root frame for the fifth and
        // sixth Win64 arguments: [rsp+32] and [rsp+40] are outgoing slots.
        // No allocation or GC occurs in this helper.
        private void EmitUtf8Converter()
        {
            if (!Referenced(utf8Convert)) return;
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

        private int OpenFile(int widePath, string mode)
        {
            bool append = mode.StartsWith("a", StringComparison.Ordinal);
            bool update = mode.Contains("+");
            uint access = mode.StartsWith("r", StringComparison.Ordinal) ? 0x80000000u : 0x40000000u;
            if (update) access = 0xC0000000u;
            // Append-only access makes every write append, even after binSeek.
            if (append) access = update ? 0x80000004u : 4u;
            int disposition = append ? 4 : mode.StartsWith("w", StringComparison.Ordinal) ? 2 : 3;
            LoadPointerRcx(widePath); Emit(0xBA); Int32(unchecked((int)access));
            Emit(0x41, 0xB8); Int32(1); // FILE_SHARE_READ
            Emit(0x45, 0x31, 0xC9); // security attributes = NULL
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(disposition);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x28); Int32(128);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x30); Int32(0);
            CallImport(PeWriter.CreateFileWIat);
            Emit(0x48, 0x83, 0xF8, 0xFF); RuntimeCheck(0x85, "cannot open file");
            int file = SaveRax();
            if (append)
            {
                LoadPointerRcx(file); Emit(0x31, 0xD2, 0x45, 0x31, 0xC0, 0x41, 0xB9); Int32(2);
                CallImport(PeWriter.SetFilePointerExIat); CheckEaxNonzero("file seek failed");
            }
            return file;
        }

        private void CloseFile(int file)
        {
            LoadPointerRcx(file); CallImport(PeWriter.CloseHandleIat);
            CheckEaxNonzero("file close failed");
        }

        private int FileSize(int file)
        {
            int size = NewSlot();
            LoadPointerRcx(file); Emit(0x48, 0x8D, 0x94, 0x24); Int32(size);
            CallImport(PeWriter.GetFileSizeExIat); CheckEaxNonzero("file size unavailable");
            return size;
        }

        private int TransferFile(int file, int buffer, int count, bool write)
        {
            int actual = NewSlot();
            Emit(0x48, 0xC7, 0x84, 0x24); Int32(actual); Int32(0);
            LoadPointerRcx(file); LoadPointerRdx(buffer); LoadR8(count);
            Emit(0x4C, 0x8D, 0x8C, 0x24); Int32(actual);
            Emit(0x48, 0xC7, 0x44, 0x24, 0x20); Int32(0);
            CallImport(write ? PeWriter.WriteFileIat : PeWriter.ReadFileIat);
            CheckEaxNonzero(write ? "file write failed" : "file read failed");
            LoadSlot(actual); ValueToRax();
            if (write) CheckRaxEqualsSlot(count, "file short write");
            return actual;
        }

        private void CheckBinaryBuffer(int buffer, int count, string operation)
        {
            LoadPointerRcx(buffer);
            CheckRcxNonzero(operation + ": null buffer");
            LoadPointerRdx(count);
            var empty = new Label();
            Emit(0x48, 0x85, 0xD2); JumpCondition(0x84, empty);
            Emit(0x48, 0x8D, 0x44, 0x11, 0xFF); // lea rax,[rcx+rdx-1]
            Emit(0x48, 0x39, 0xC8); RuntimeCheck(0x83, operation + ": address range overflow");
            Mark(empty);
        }

        private void CheckRcxNonzero(string message)
        {
            Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, message);
        }

        private void LoadBinaryHandle(int file, string operation)
        {
            LoadPointerRcx(file);
            CheckRcxNonzero(operation + ": null file handle");
        }

        public void BinaryOpen(int path, string mode)
        {
            int file = OpenFile(WidePath(path), mode);
            LoadSlot(file);
        }

        public void BinaryFinish(int file, bool close)
        {
            LoadBinaryHandle(file, close ? "binClose" : "binFlush");
            CallImport(close ? PeWriter.CloseHandleIat : PeWriter.FlushFileBuffersIat);
            CheckEaxNonzero(close ? "binClose: file close failed" : "binFlush: file flush failed");
            LoadInteger(1);
        }

        public void BinaryTell(int file)
        {
            int position = NewSlot();
            LoadBinaryHandle(file, "binTell");
            Emit(0x31, 0xD2, 0x4C, 0x8D, 0x84, 0x24); Int32(position);
            Emit(0x41, 0xB9); Int32(1); // FILE_CURRENT
            CallImport(PeWriter.SetFilePointerExIat); CheckEaxNonzero("binTell: file position unavailable");
            LoadSlot(position);
        }

        public void BinarySeek(int file, int offset)
        {
            ValueToRax(); CompareRaxConstant(2);
            RuntimeCheck(0x86, "binSeek: origin must be 0, 1 or 2");
            Emit(0x49, 0x89, 0xC1); // r9 = origin
            int position = NewSlot();
            LoadBinaryHandle(file, "binSeek"); LoadPointerRdx(offset);
            Emit(0x4C, 0x8D, 0x84, 0x24); Int32(position);
            CallImport(PeWriter.SetFilePointerExIat); CheckEaxNonzero("binSeek: file seek failed");
            LoadSlot(position);
        }

        public void BinarySize(int path)
        {
            int file = OpenFile(WidePath(path), "rb");
            int size = FileSize(file); CloseFile(file); LoadSlot(size);
        }

        public void BinaryTransfer(int file, int buffer, bool write)
        {
            string operation = write ? "binWrite" : "binRead";
            ValueToRax(); CompareRaxConstant(64UL * 1024 * 1024);
            RuntimeCheck(0x86, operation + ": size exceeds 64 MiB");
            int count = SaveRax(); CheckBinaryBuffer(buffer, count, operation);
            LoadSlot(TransferFile(file, buffer, count, write));
        }

        public void FileRead(int path)
        {
            int file = OpenFile(WidePath(path), "rb");
            int size = FileSize(file);
            LoadSlot(size); ValueToRax(); CompareRaxConstant(67108864);
            RuntimeCheck(0x86, "file exceeds 64 MiB");
            LoadPointerRcx(size); Emit(0x48, 0xFF, 0xC1);
            AllocateString(); int buffer = SaveRax();
            int actual = TransferFile(file, buffer, size, false);
            LoadSlot(actual); ValueToRax();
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
                LoadSlot(count); ValueToRax(); CompareRaxConstant(uint.MaxValue);
                RuntimeCheck(0x86, "file write exceeds DWORD limit");
                TransferFile(file, text, count, true);
            }
            CloseFile(file); LoadNumber(0);
        }

        private int pathError = -1;

        public void PathOperation(string name, int source, int target, ForeignSignature create, ForeignSignature remove)
        {
            if (pathError < 0) pathError = ReserveData(new byte[4], 4);
            if (name == "fsError")
            {
                Emit(0x8B, 0x05); DataReference(pathError);
                PathNumber();
                return;
            }
            int from = WidePath(source);
            int to = target < 0 ? -1 : WidePath(target);
            LoadPointerRcx(from);
            bool query = false;
            switch (name)
            {
                case "createDir":
                    Emit(0x31, 0xD2); CallImport(create.IatOffset); break;
                case "removeDir": CallImport(remove.IatOffset); break;
                case "tryDeleteFile": CallImport(PeWriter.DeleteFileWIat); break;
                case "tryCopyFile":
                    LoadPointerRdx(to);
                    Emit(0x41, 0xB8); Int32(1); // fail if destination exists
                    CallImport(PeWriter.CopyFileWIat); break;
                case "tryMovePath":
                    LoadPointerRdx(to); CallImport(PeWriter.MoveFileWIat); break;
                default:
                    query = true; CallImport(PeWriter.GetFileAttributesWIat); break;
            }
            if (query) Emit(0x83, 0xF8, 0xFF); // INVALID_FILE_ATTRIBUTES
            else Emit(0x85, 0xC0);
            var success = new Label(); var done = new Label();
            JumpCondition(0x85, success);
            CallImport(PeWriter.GetLastErrorIat);
            Emit(0x89, 0x05); DataReference(pathError);
            Emit(0x31, 0xC0); Jump(done);
            Mark(success);
            Emit(0x31, 0xD2, 0x89, 0x15); DataReference(pathError);
            if (!query || name == "existsPath") { Emit(0xB8); Int32(1); }
            else if (name != "pathAttributes")
            {
                Emit(0xA9); Int32(STL.LIb.PathFunction.Mask(name));
                Emit(0x0F, 0x95, 0xC0, 0x0F, 0xB6, 0xC0);
                if (name == "pathKind") Emit(0xFF, 0xC0);
            }
            Mark(done); PathNumber();
        }

        private void PathNumber()
        {
            Emit(0x89, 0xC0, 0xF2, 0x48, 0x0F, 0x2A, 0xC0); // unsigned DWORD to Number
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
            LoadSlot(index); StringIndex(text); RawUtf8ToText(); StoreSlot(character);
            ArraySet(array, index, character, 2);
            LoadSlot(index); BinaryConstant("+", 1); StoreSlot(index);
            Jump(loop);
            Mark(done); LoadSlot(array);
        }

        public void Write(bool newLine, bool isString)
        {
            // printf(format, double): Win64 varargs duplicates the second
            // argument in XMM1 and RDX. RCX holds the format pointer.
            if (!isString) Emit(0x66, 0x0F, 0x28, 0xC8); // movapd xmm1, xmm0
            Emit(0x66, 0x48, 0x0F, 0x7E, 0xC2); // movq rdx, xmm0
            Emit(0x48, 0x8D, 0x0D); // lea rcx, [rip+disp32]
            DataReference(isString
                ? (newLine ? PeWriter.StringNewLineFormat : PeWriter.StringFormat)
                : (newLine ? PeWriter.NewLineFormat : PeWriter.Format));
            Emit(0xFF, 0x15); // call qword ptr [rip+disp32]
            DataReference(PeWriter.PrintfIat);
        }

        private readonly List<KeyValuePair<int,int>> rootOnly = new List<KeyValuePair<int,int>>();
        private int clearStart, clearEnd;

        private void RootOnly(int start)
        {
            if (start < code.Count) rootOnly.Add(new KeyValuePair<int,int>(start, code.Count));
        }

        // Only drop ranges explicitly tagged during emission. Retain initialization
        // of live stack slots, including the direct-register bank. Embedded runtime
        // blobs have fixed alignment and internal displacements, so keep their layout.
        private void StripUnusedRoots()
        {
            if (heapCollect.Position >= 0 || rootOnly.Count == 0) return;
            if (frames.Exists(f => f.BlobBytes != 0)) return;
            int[] map = new int[code.Count + 1];
            foreach (var range in rootOnly)
                for (int i = range.Key; i < range.Value; i++) map[i] = -1;
            int next = 0;
            for (int i = 0; i < code.Count; i++)
            {
                bool keep = map[i] == 0;
                map[i] = next;
                if (keep) code[next++] = code[i];
            }
            map[code.Count] = next;
            code.RemoveRange(next, code.Count - next);
            branches.RemoveAll(b => map[b.Position + 4] == map[b.Position]);
            fixups.RemoveAll(f => map[f.Position + 4] == map[f.Position]);
            var moved = new HashSet<Label>();
            foreach (var branch in branches)
            {
                branch.Position = map[branch.Position];
                if (moved.Add(branch.Target) && branch.Target.Position >= 0)
                    branch.Target.Position = map[branch.Target.Position];
            }
            foreach (var fixup in fixups) fixup.Position = map[fixup.Position];
            foreach (var frame in frames)
            {
                frame.Start = map[frame.Start];
                frame.End = map[frame.End];
            }
        }

        public byte[] Finish()
        {
            // Include error paths emitted by all helpers and preserve trailing blobs.
            EmitFatalMessage();
            RecordEmbeddedCode();
            StripUnusedRoots();
            if (Target != NativeTarget.Windows) FinishFreestanding();
            if (frameStart >= 0) throw new InvalidOperationException("Unclosed frame.");
            foreach (BranchFixup branch in branches)
            {
                if (branch.Target.Position < 0) throw new InvalidOperationException("Unbound branch label.");
                Patch32(branch.Position, checked(branch.Target.Position - (branch.Position + 4)));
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

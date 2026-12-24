using System;
using System.Collections.Generic;
using STL.Expressions;
using STL.LIb;
using STL.Statements;
using STL.Compiler.Native;

namespace STL.Parser
{
    internal partial class Parser
    {
        private StlException CpuError(string message)
        { return new StlException(StlErrorKind.Syntax, message, sourceFile, pos); }

        private static FunctionalExpression CpuCall(string name, params Expression[] args)
        { return new FunctionalExpression(":!" + name, new List<Expression>(args)); }

        private static bool CpuOperator(string op)
        { return Array.IndexOf("cmp adc sbb bswap sar rol ror popcnt lzcnt tzcnt".Split(' '), op) >= 0; }

        internal static bool CpuBinary(string op)
        { return op.Length == 1 || Array.IndexOf("cmp adc sbb div mod shl shr sar rol ror".Split(' '), op) >= 0; }

        private Expression MemoryAddress()
        {
            Consume(TokenType.LBracket);
            Expression address = Expression();
            Consume(TokenType.RBracket);
            return address;
        }

        private Expression ReadAddress(string type)
        { return CpuCall("read/" + type, MemoryAddress()); }

        private static bool VectorName(string name)
        { return name.StartsWith(":xmm") || name.StartsWith(":ymm") || name.StartsWith(":zmm"); }

        private Statement VectorStatement(string dest)
        {
            if (Match(TokenType.EQ))
            {
                if (Check(TokenType.LBracket)) return new FunctionalStatement(CpuCall("load/" + dest, MemoryAddress()));
                return new FunctionalStatement(CpuCall("copy/" + dest + "/" + DirectRegisterName()));
            }
            string op = Match(TokenType.Plus) ? "+" : Match(TokenType.Minus) ? "-" :
                Match(TokenType.Star) ? "*" : Match(TokenType.Slash) ? "div" : "";
            if (op == "") throw CpuError("Expected a vector operation.");
            string type = Consume(TokenType.Word).GetText();
            return new FunctionalStatement(CpuCall("simd/" + dest + "/" + DirectRegisterName() + "/" + op + "/" + type));
        }

        private Statement CpuStatement()
        {
            if (Match(TokenType.Dollar))
                return new FunctionalStatement(CpuCall("label/" + Consume(TokenType.Word).GetText()));
            if ((Check(TokenType.Minus) || Check(TokenType.TILDE)) && LookMatch(1, TokenType.Colon))
            {
                bool neg = Match(TokenType.Minus);
                if (!neg) Consume(TokenType.TILDE);
                return new FunctionalStatement(new FunctionalExpression(DirectRegisterName() + (neg ? "/neg" : "/not")));
            }
            if (Check(TokenType.LBracket))
            {
                Expression address = MemoryAddress();
                string op = Match(TokenType.EQ) ? "=" : Match(TokenType.Plus) ? "+" : Match(TokenType.Minus) ? "-" :
                    Match(TokenType.AMP) ? "&" : Match(TokenType.BAR) ? "|" : Match(TokenType.CARET) ? "^" : "";
                if (op == "") throw CpuError("Expected a memory write or update.");
                if (op == "=" && Check(TokenType.Colon) && VectorName(":" + Get(1).GetText()))
                    return new FunctionalStatement(CpuCall("store/" + DirectRegisterName(), address));
                return new FunctionalStatement(CpuCall("write/" + op, address, Expression()));
            }
            if (!Check(TokenType.Word)) return null;
            string name = Get(0).GetText();
            if (LookMatch(1, TokenType.Dollar) && (name == "call" || X64Emitter.MachineBranchCode(name) >= 0))
            {
                Consume(TokenType.Word); Consume(TokenType.Dollar);
                return new FunctionalStatement(CpuCall(name + "/" + Consume(TokenType.Word).GetText()));
            }
            if (LookMatch(1, TokenType.EQ) || LookMatch(1, TokenType.LParen)) return null;
            switch (name)
            {
                case "ret": case "nop": case "pause": case "cpuid": case "rdtsc":
                case "mfence": case "lfence": case "sfence":
                    Consume(TokenType.Word);
                    return new FunctionalStatement(CpuCall(name));
                case "push":
                    Consume(TokenType.Word);
                    return new FunctionalStatement(CpuCall(name, Expression()));
                case "pop":
                    Consume(TokenType.Word);
                    return new FunctionalStatement(CpuCall(name + "/" + DirectRegisterName()));
                default: return null;
            }
        }
    }
}

namespace STL.Compiler.Native
{
    internal sealed partial class NativeCompiler
    {
        private readonly FunctionInfo cpuMain = new FunctionInfo();
        private FunctionInfo activeCpuInfo;
        private readonly Dictionary<FunctionInfo, Dictionary<string, ValueKind>> pointerScopes =
            new Dictionary<FunctionInfo, Dictionary<string, ValueKind>>();
        private readonly Dictionary<string, ValueKind> pointerResults = new Dictionary<string, ValueKind>();

        private static bool CpuIntrinsic(string name)
        {
            return name.StartsWith(":", StringComparison.Ordinal) || name == "cpuHas" ||
                name == "memoryCheck" || name == "manualStack";
        }

        private ValueKind? PointerElement(Expression e, Dictionary<string, ValueKind?> locals, FunctionInfo scope)
        {
            var variable = e as VariableExpression;
            ValueKind found;
            Dictionary<string, ValueKind> map;
            if (variable != null && pointerScopes.TryGetValue(scope ?? cpuMain, out map) &&
                map.TryGetValue(variable.NativeName, out found)) return found;
            var binary = e as BinaryExpression;
            if (binary != null && (binary.NativeOperator == "+" || binary.NativeOperator == "-"))
                return PointerElement(binary.NativeLeft, locals, scope);
            var call = e as FunctionalExpression;
            if (call == null) return null;
            if (call.NativeName.StartsWith(":!cast/", StringComparison.Ordinal)) return IntegerKind(call.NativeName.Substring(7));
            if (call.NativeName == ":!address")
            {
                var v = call.NativeArguments[0] as VariableExpression;
                var item = call.NativeArguments[0] as ArrayAccesExpression;
                if (v == null && item == null) throw new CompilerException("Address requires a local or packed array element.", 0);
                string key = v == null ? item.NativeVariable : v.NativeName;
                ValueKind? type;
                if (locals != null)
                {
                    if (!locals.TryGetValue(key, out type) || !type.HasValue) return null;
                }
                else
                {
                    if (!kinds.TryGetValue(key, out found)) throw new CompilerException("Unknown address target " + key, 0);
                    type = found;
                }
                if (item != null && IsTypedArray(type.Value) && TypedRank(type.Value) == 1) type = ElementKind(type.Value);
                else if (item != null) throw new CompilerException("Address requires a packed rank-one array.", 0);
                if (!IsSizedInteger(type.Value) || type == ValueKind.uint1)
                    throw new CompilerException("Address requires a byte-addressable sized integer.", 0);
                return type;
            }
            if (call.NativeName == "memAlloc") return ValueKind.uint8;
            if (pointerResults.TryGetValue(call.NativeName, out found)) return found;
            return null;
        }

        private void TrackPointer(string name, Expression e, Dictionary<string, ValueKind?> locals, bool result)
        {
            ValueKind? type = PointerElement(e, locals, inferringFunction);
            if (!type.HasValue) return;
            Dictionary<string, ValueKind> map = pointerResults;
            var scope = inferringFunction ?? cpuMain;
            if (!result && !pointerScopes.TryGetValue(scope, out map))
                pointerScopes.Add(scope, map = new Dictionary<string, ValueKind>());
            ValueKind old;
            if (map.TryGetValue(name, out old) && old != type.Value)
                throw new CompilerException("Conflicting pointer widths for " + name, 0);
            if (!map.ContainsKey(name)) { map.Add(name, type.Value); inferenceChanged = true; }
        }

        private bool CpuPointerMath(BinaryExpression b, Dictionary<string, ValueKind?> locals, FunctionInfo scope)
        {
            if (b.NativeOperator != "+" && b.NativeOperator != "-") return false;
            if (PointerElement(b.NativeLeft, locals, scope).HasValue) return true;
            // Registers carry bits only. Allow natural byte offsets on 64-bit bases.
            var reg = b.NativeLeft as FunctionalExpression;
            int id;
            return reg != null && X64Emitter.CpuWidth(reg.NativeName, out id) == 64;
        }

        private void EmitPointerMath(BinaryExpression b)
        {
            int scale = IntegerBits(PointerElement(b.NativeLeft, null, activeCpuInfo) ?? ValueKind.uint8) / 8;
            MachineArgument(b.NativeLeft, ValueKind.uint64, "address");
            int slot = emitter.NewSlot(); emitter.StoreSlot(slot);
            MachineArgument(b.NativeRight, ValueKind.uint64, "offset");
            emitter.OffsetAddress(slot, scale, b.NativeOperator == "-");
        }

        private ValueKind CpuKind(FunctionalExpression call, Dictionary<string, ValueKind?> locals, FunctionInfo scope)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            if (!name.StartsWith(":", StringComparison.Ordinal))
            {
                if (args.Count != 1) throw BuiltinArity(name, 1);
                return ValueKind.uint1;
            }
            if (name.StartsWith(":!", StringComparison.Ordinal))
            {
                string[] cmd = name.Substring(2).Split('/');
                if (cmd[0] == "read") return cmd[1] == "" ?
                    PointerElement(args[0], locals, scope) ?? ValueKind.uint8 : IntegerKind(cmd[1]);
                if (cmd[0] == "address") PointerElement(call, locals, scope);
                return ValueKind.uint64;
            }
            string[] parts = name.Split('/');
            int id;
            if (X64Emitter.CpuFlag(parts[0]) != 0)
            {
                if (parts.Length > 1 && parts[1] != "=") throw new CompilerException("Only assignment can change a flag.", 0);
                return ValueKind.uint1;
            }
            int bits = X64Emitter.CpuWidth(parts[0], out id);
            if (bits == 0) throw new CompilerException("Native: unsupported direct register " + parts[0], 0);
            return IntegerKind("uint" + bits);
        }

        private ValueKind? InferCpu(FunctionalExpression call, Dictionary<string, ValueKind?> locals)
        {
            if (call.NativeName == ":!address" && !PointerElement(call, locals, inferringFunction).HasValue) return null;
            return CpuKind(call, locals, inferringFunction);
        }

        private ValueKind EmitCpu(FunctionalExpression call)
        {
            var args = call.NativeArguments;
            string name = call.NativeName;
            ValueKind kind = CpuKind(call, null, activeCpuInfo);
            emitter.RequireCpuFrame();
            if (name == "cpuHas")
            {
                var literal = args[0] as ValueExpression;
                if (literal == null || !(literal.NativeValue is StringValue)) throw new CompilerException("cpuHas requires a literal feature name.", 0);
                emitter.CpuFeature(literal.NativeValue.ToString(), false);
                return kind;
            }
            if (name == "memoryCheck" || name == "manualStack")
            {
                MachineArgument(args[0], ValueKind.uint1, name);
                emitter.CpuMode(name);
                return kind;
            }
            if (!name.StartsWith(":!", StringComparison.Ordinal))
            {
                string[] parts = name.Split('/');
                if (args.Count != 0) MachineArgument(args[0], kind, parts[0]);
                emitter.CpuRegister(parts[0], parts.Length > 1 ? parts[1] : "");
                return kind;
            }
            string[] c = name.Substring(2).Split('/');
            switch (c[0])
            {
                case "cast": MachineArgument(args[0], ValueKind.uint64, "pointer"); break;
                case "address":
                    var variable = args[0] as VariableExpression;
                    var item = args[0] as ArrayAccesExpression;
                    string key = item == null ? variable.NativeName : item.NativeVariable;
                    if (!assigned.Contains(key) || boxes.ContainsKey(key) || !variables.ContainsKey(key))
                        throw new CompilerException("Address requires an initialized, uncaptured local.", 0);
                    ValueKind element = PointerElement(call, null, activeCpuInfo).Value;
                    if (item == null) emitter.LocalAddress(variables[key], IntegerBits(element) / 8);
                    else
                    {
                        LoadNamedValue(key, variables[key]);
                        int root = emitter.NewVariableSlot(); emitter.StoreSlot(root);
                        RequireArrayIndex(item.NativeIndex);
                        emitter.ElementAddress(root, TypedArrayTag(element));
                    }
                    break;
                case "read": case "write": case "load": case "store":
                    MachineArgument(args[0], ValueKind.uint64, "address");
                    int address = emitter.NewSlot(); emitter.StoreSlot(address);
                    if (c[0] == "read")
                    {
                        emitter.CheckedAddress(address, IntegerBits(kind) / 8);
                        emitter.MachineLoad(IntegerBits(kind), !UnsignedInteger(kind), false);
                    }
                    else if (c[0] == "write")
                    {
                        ValueKind src = EmitExpression(args[1]);
                        ValueKind dst = PointerElement(args[0], null, activeCpuInfo) ??
                            (IsSizedInteger(src) && src != ValueKind.uint1 ? src : ValueKind.uint8);
                        if (!IsSizedInteger(src) && src != ValueKind.Number) throw new CompilerException("Integer store required.", 0);
                        ConvertInteger(src, dst, false, "memory write");
                        int data = emitter.NewSlot(); emitter.StoreSlot(data);
                        emitter.CheckedAddress(address, IntegerBits(dst) / 8);
                        emitter.CpuStore(address, data, IntegerBits(dst), c[1]);
                    }
                    else emitter.CpuVector(c, address);
                    break;
                case "copy": case "simd": emitter.CpuVector(c, -1); break;
                case "push": MachineArgument(args[0], ValueKind.uint64, "push"); emitter.CpuPush(); break;
                default: emitter.CpuCommand(c); break;
            }
            return kind;
        }
    }

    internal sealed partial class X64Emitter
    {
        private const int FlagCell = 16, Manual = 17, Stack = 18, Depth = 19, Returns = 20;
        private readonly Dictionary<string, Label> cpuLabels = new Dictionary<string, Label>();
        private readonly List<Label> resumes = new List<Label>();
        private readonly Dictionary<int,int> exposedLocals = new Dictionary<int,int>();
        private readonly Dictionary<int,int> exposedArrays = new Dictionary<int,int>();
        private Label dispatch;
        private int uncheckedMemory = -1;

        private void BeginCpuFrame()
        {
            cpuLabels.Clear(); resumes.Clear(); dispatch = null;
            exposedLocals.Clear(); exposedArrays.Clear();
        }

        internal void RequireCpuFrame()
        {
            if (!registerFrame) throw MachineSyntax("Direct instructions require a normal frame.");
        }

        internal static int CpuWidth(string name, out int index)
        {
            if (name == ":rsp" || name == ":rbp") { index = name == ":rsp" ? 4 : 5; return 64; }
            return RegisterWidth(name, out index);
        }

        internal static int CpuFlag(string name)
        {
            switch (name)
            {
                case ":cf": return 1;
                case ":zf": return 64;
                case ":sf": return 128;
                case ":of": return 2048;
                default: return 0;
            }
        }

        // Frame-resident machine state is outside the GC root interval.
        private int Cell(int id, int size = 8)
        {
            int offset;
            if (!directWords.TryGetValue(id, out offset))
            {
                offset = packedBytes; packedBytes = checked(offset + size);
                directWords.Add(id, offset);
            }
            return offset;
        }

        private void Displacement(int offset)
        {
            packedReferences.Add(new KeyValuePair<int,int>(code.Count, offset)); Int32(0);
        }

        private void Bank(int id, int reg, bool write = false)
        {
            MachineRex(true, reg, 4);
            Emit(write ? (byte)0x89 : (byte)0x8B, (byte)(0x84 | ((reg & 7) << 3)), 0x24);
            Displacement(Cell(id));
        }

        private void CaptureFlags()
        {
            Emit(0x9C, 0x41, 0x5B); // pushfq / pop r11
            Emit(0x49, 0x81, 0xE3); Int32(0x8C1);
            Bank(FlagCell, 11, true);
        }

        private void RestoreFlags()
        {
            Bank(FlagCell, 11);
            Emit(0x49, 0x81, 0xE3); Int32(0x8C1);
            if (Target != NativeTarget.Windows)
            {
                // POPFQ at CPL0 can change IF. Merge only the four STL flags.
                Emit(0x9C, 0x41, 0x5A, 0x49, 0x81, 0xE2); Int32(~0x8C1);
                Emit(0x4D, 0x09, 0xD3);
            }
            Emit(0x41, 0x53, 0x9D);
        }

        private void Low(int bits)
        {
            if (bits == 8) Emit(0x0F, 0xB6, 0xC0);
            if (bits == 16) Emit(0x0F, 0xB7, 0xC0);
            if (bits == 32) Emit(0x89, 0xC0);
        }

        private void SaveLow(int id, int bits)
        {
            if (bits >= 32) { Low(bits); Bank(id, 0, true); return; }
            if (bits == 16) Emit(0x66);
            Emit(bits == 8 ? (byte)0x88 : (byte)0x89, 0x84, 0x24);
            Displacement(Cell(id));
        }

        internal void CpuRegister(string name, string op)
        {
            int mask = CpuFlag(name);
            if (mask != 0)
            {
                Bank(FlagCell, 2);
                if (op == "=")
                {
                    ValueToRax();
                    Emit(0x69, 0xC0); Int32(mask);
                    Emit(0x81, 0xE2); Int32(~mask);
                    Emit(0x09, 0xC2); Bank(FlagCell, 2, true);
                }
                Emit(0xF7, 0xC2); Int32(mask);
                Emit(0x0F, 0x95, 0xC0); Low(8); RaxToValue();
                return;
            }
            int id;
            int bits = CpuWidth(name, out id);
            if (bits == 0) throw MachineSyntax("Invalid register " + name);
            if (id == 4 || id == 5)
            {
                Bank(Manual, 0); Emit(0x85, 0xC0);
                RuntimeCheck(0x85, "enable manualStack(1) first");
                EnsureStack();
            }
            if (op == "") { Bank(id, 0); Low(bits); RaxToValue(); return; }
            if (op == "=") ValueToRax();
            else if (op == "div" || op == "mod")
            {
                DirectMove(0, 1, false);
                Emit(0x48, 0x85, 0xC9); RuntimeCheck(0x85, "register division by zero");
                Bank(id, 0); Low(bits); Emit(0x31, 0xD2, 0x48, 0xF7, 0xF1);
                if (op == "mod") Emit(0x48, 0x89, 0xD0);
            }
            else if (op == "popcnt" || op == "lzcnt" || op == "tzcnt")
            {
                if (bits == 8) throw MachineSyntax("Bit counts require 16, 32 or 64 bits.");
                CpuFeature(op, true);
                Bank(id, 0);
                if (bits == 16) Emit(0x66);
                Emit(0xF3);
                if (bits == 64) Emit(0x48);
                Emit(0x0F, (byte)(op == "popcnt" ? 0xB8 : op == "lzcnt" ? 0xBD : 0xBC), 0xC0);
                CaptureFlags();
            }
            else if (op == "bswap")
            {
                if (bits < 32) throw MachineSyntax("bswap requires 32 or 64 bits.");
                Bank(id, 0); MachineByteSwap(bits);
            }
            else
            {
                if (STL.Parser.Parser.CpuBinary(op)) DirectMove(0, 1, false);
                Bank(id, 0);
                RestoreFlags();
                int shift = op == "shl" ? 4 : op == "shr" ? 5 : op == "sar" ? 7 :
                    op == "rol" ? 0 : op == "ror" ? 1 : -1;
                if (shift >= 0)
                {
                    OperandPrefix(bits, 0, 0);
                    Emit((byte)(bits == 8 ? 0xD2 : 0xD3), (byte)(0xC0 | shift << 3));
                }
                else if (bits == 8 && op == "*") Emit(0xF6, 0xE9);
                else RegisterOp(bits, 0, op, 1);
                if (op != "not") CaptureFlags();
            }
            if (op != "cmp")
            {
                if (id == 4) ValidateStackPointer();
                SaveLow(id, bits);
            }
            Low(bits); RaxToValue();
        }

        private void Identify(int leaf, bool input)
        {
            DirectMove(5, 3, true);
            if (input) { Bank(0, 0); Bank(1, 1); }
            else { Emit(0xB8); Int32(leaf); Emit(0x31, 0xC9); }
            Emit(0x0F, 0xA2);
            if (input) for (int i = 0; i < 4; i++) Bank(i, i, true);
            else Emit(0x41, 0x89, 0xD8); // ebx -> r8d
            DirectMove(5, 3, false);
        }

        internal void CpuFeature(string feature, bool required)
        {
            feature = feature.ToLowerInvariant();
            var no = new Label(); var done = new Label();
            if (feature == "lzcnt")
            {
                Identify(unchecked((int)0x80000000), false);
                Emit(0x3D); Int32(unchecked((int)0x80000001)); JumpCondition(0x82, no);
                Identify(unchecked((int)0x80000001), false);
                Emit(0xF7, 0xC1); Int32(32); JumpCondition(0x84, no);
            }
            else if (feature == "popcnt" || feature == "sse41")
            {
                Identify(1, false);
                Emit(0xF7, 0xC1); Int32(1 << (feature == "popcnt" ? 23 : 19)); JumpCondition(0x84, no);
            }
            else if (feature != "sse2")
            {
                bool bmi = feature == "tzcnt" || feature == "bmi1";
                bool zmm = feature == "avx512f" || feature == "avx512bw" || feature == "avx512dq";
                if (!bmi && !zmm && feature != "avx2" && feature != "avx") throw MachineSyntax("Unknown CPU feature " + feature);
                if (!bmi)
                {
                    Identify(1, false);
                    Emit(0x81, 0xE1); Int32(0x18000000);
                    Emit(0x81, 0xF9); Int32(0x18000000); JumpCondition(0x85, no);
                    Emit(0x31, 0xC9, 0x0F, 0x01, 0xD0); // xgetbv
                    int state = zmm ? 0xE6 : 6;
                    Emit(0x25); Int32(state); Emit(0x3D); Int32(state); JumpCondition(0x85, no);
                }
                if (feature != "avx")
                {
                    Identify(0, false); Emit(0x83, 0xF8, 7); JumpCondition(0x82, no);
                    Identify(7, false);
                    int bits = bmi ? 8 : !zmm ? 32 : 65536 |
                        (feature == "avx512bw" ? 1 << 30 : feature == "avx512dq" ? 1 << 17 : 0);
                    Emit(0x41, 0x81, 0xE0); Int32(bits);
                    Emit(0x41, 0x81, 0xF8); Int32(bits); JumpCondition(0x85, no);
                }
            }
            LoadInteger(1); Jump(done); Mark(no);
            if (required) RuntimeFailure("CPU feature unavailable: " + feature);
            else LoadInteger(0);
            Mark(done);
        }

        private void FinishCpuFrame()
        {
            foreach (var pair in cpuLabels)
                if (pair.Value.Position < 0) throw MachineSyntax("Unknown label $" + pair.Key);
            if (dispatch == null) return;
            var done = new Label();
            Jump(done); Mark(dispatch);
            for (int i = 0; i < resumes.Count; i++)
            {
                Emit(0x3D); Int32(i);
                JumpCondition(0x84, resumes[i]);
            }
            RuntimeFailure("Invalid return index");
            Mark(done);
        }

        internal void CpuCommand(string[] c)
        {
            switch (c[0])
            {
                case "nop": Emit(0x90); return;
                case "pause": Emit(0xF3, 0x90); return;
                case "lfence": Emit(0x0F, 0xAE, 0xE8); return;
                case "sfence": Emit(0x0F, 0xAE, 0xF8); return;
                case "mfence": Emit(0x0F, 0xAE, 0xF0); return;
                case "cpuid": Identify(0, true); return;
                case "rdtsc":
                    Emit(0x0F, 0xAE, 0xE8, 0x0F, 0x31, 0x0F, 0xAE, 0xE8);
                    Bank(0, 0, true); Bank(2, 2, true); return;
                case "pop":
                    int id;
                    if (CpuWidth(c[1], out id) != 64 || id == 4 || id == 5)
                        throw MachineSyntax("pop requires a general 64-bit register");
                    EnsureStack(); Emit(0x48, 0x83, 0xC0, 8);
                    ValidateStackPointer(); Bank(4, 0, true);
                    Emit(0x48, 0x8B, 0x40, 0xF8); Bank(id, 0, true); return;
                case "ret":
                    Bank(Depth, 0); Emit(0x48, 0x85, 0xC0);
                    RuntimeCheck(0x85, "ret without call");
                    Emit(0x48, 0xFF, 0xC8); Bank(Depth, 0, true);
                    Emit(0x8B, 0x84, 0x84); Displacement(Cell(Returns, 128));
                    if (dispatch == null) dispatch = new Label();
                    Jump(dispatch); return;
            }
            Label target;
            if (!cpuLabels.TryGetValue(c[1], out target)) cpuLabels.Add(c[1], target = new Label());
            if (c[0] == "label")
            {
                if (target.Position >= 0) throw MachineSyntax("Duplicate label $" + c[1]);
                Mark(target);
            }
            else if (c[0] == "call")
            {
                Bank(Depth, 0); Emit(0x48, 0x83, 0xF8, 32);
                RuntimeCheck(0x82, "CPU call depth exceeds 32");
                Emit(0xC7, 0x84, 0x84); Displacement(Cell(Returns, 128)); Int32(resumes.Count);
                Emit(0x48, 0xFF, 0xC0); Bank(Depth, 0, true);
                Jump(target);
                var resume = new Label(); resumes.Add(resume); Mark(resume);
            }
            else if (c[0] == "jmp") Jump(target);
            else { RestoreFlags(); JumpCondition((byte)MachineBranchCode(c[0]), target); }
        }

        private int CheckSwitch()
        {
            if (uncheckedMemory < 0) uncheckedMemory = ReserveData(new byte[8], 8);
            return uncheckedMemory;
        }

        internal void CpuMode(string name)
        {
            ValueToRax();
            if (name == "manualStack") Bank(Manual, 0, true);
            else { Emit(0x83, 0xF0, 1, 0x89, 0x05); DataReference(CheckSwitch()); }
        }

        private void StackBase(int extra)
        {
            Emit(0x48, 0x8D, 0x84, 0x24); Displacement(Cell(Stack, 512) + extra);
        }

        private void EnsureStack()
        {
            var ready = new Label();
            Bank(4, 0); Emit(0x48, 0x85, 0xC0); JumpCondition(0x85, ready);
            StackBase(512); Bank(4, 0, true); Mark(ready);
        }

        private void ValidateStackPointer()
        {
            Emit(0x48, 0x8D, 0x8C, 0x24); Displacement(Cell(Stack, 512));
            Emit(0x48, 0x89, 0xC2, 0x48, 0x29, 0xCA, 0x48, 0x81, 0xFA); Int32(512);
            RuntimeCheck(0x86, "CPU stack out of bounds");
        }

        internal void CpuPush()
        {
            EnsureStack(); Emit(0x48, 0x83, 0xE8, 8);
            ValidateStackPointer(); Bank(4, 0, true); Emit(0x66, 0x0F, 0xD6, 0x00);
        }

        private void LocalBase(int slot)
        {
            if (slot < 0) PackedLocalAddress(slot);
            else { Emit(0x48, 0x8D, 0x84, 0x24); Int32(slot); }
        }

        internal void LocalAddress(int slot, int bytes)
        {
            exposedLocals[slot] = bytes;
            LocalBase(slot); RaxToValue();
        }

        internal void ElementAddress(int root, int tag)
        {
            exposedArrays[root] = PackedWidth(tag);
            ArrayAddress(root, tag); RaxToValue();
        }

        internal void OffsetAddress(int slot, int scale, bool subtract)
        {
            ValueToRax();
            if (scale > 1)
            {
                Emit(0xB9); Int32(scale); Emit(0x48, 0xF7, 0xE1);
                RuntimeCheck(0x83, "Pointer scale overflow");
            }
            LoadPointerRcx(slot);
            Emit(0x48, (byte)(subtract ? 0x29 : 0x01), 0xC1);
            RuntimeCheck(0x83, "Pointer offset overflow");
            DirectMove(0, 1, true);
        }

        // RAX = range base, RCX = last legal starting offset (inclusive).
        private void Within(int address, Label ok)
        {
            LoadPointerRdx(address);
            Emit(0x48, 0x29, 0xC2, 0x48, 0x39, 0xCA);
            JumpCondition(0x86, ok);
        }

        internal void CheckedAddress(int address, int bytes)
        {
            var ok = new Label();
            Emit(0x8B, 0x05); DataReference(CheckSwitch());
            Emit(0x85, 0xC0); JumpCondition(0x85, ok);
            foreach (var item in exposedLocals)
            {
                if (item.Value < bytes) continue;
                LocalBase(item.Key); Emit(0xB9); Int32(item.Value - bytes);
                Within(address, ok);
            }
            foreach (var item in exposedArrays)
            {
                var skip = new Label();
                LoadPointerRdx(item.Key);
                Emit(0x48, 0x85, 0xD2); JumpCondition(0x84, skip);
                Emit(0x8B, 0x0A, 0x48, 0x6B, 0xC9, (byte)item.Value);
                Emit(0x48, 0x8D, 0x42, 0x10, 0x48, 0x83, 0xE9, (byte)bytes);
                JumpCondition(0x82, skip);
                Within(address, ok); Mark(skip);
            }
            if (directWords.ContainsKey(Stack))
            {
                StackBase(0); Emit(0xB9); Int32(512 - bytes); Within(address, ok);
            }
            LoadInteger((ulong)bytes); MachineMemoryCheck(address, false);
            Mark(ok); LoadSlot(address);
        }

        internal void CpuStore(int address, int data, int bits, string op)
        {
            if (op == "=") LoadSlot(data);
            else
            {
                MachineLoad(bits, false, false); ValueToRax(); LoadPointerRcx(data);
                RegisterOp(bits, 0, op, 1); CaptureFlags(); Low(bits); RaxToValue();
            }
            MachineStore(address, bits, false);
        }

        private int VectorCell(string name, out int bytes)
        {
            int id;
            bytes = name.StartsWith(":xmm") ? 16 : name.StartsWith(":ymm") ? 32 :
                name.StartsWith(":zmm") ? 64 : 0;
            if (bytes == 0 || !int.TryParse(name.Substring(4), out id) || id < 0 ||
                id >= (bytes == 64 ? 32 : 16)) throw MachineSyntax("Invalid vector " + name);
            return Cell(100 + id, 64);
        }

        private void VectorMove(int bytes, int modrm, bool store)
        {
            if (bytes == 16) Emit(0xF3, 0x0F);
            else if (bytes == 32) Emit(0xC5, 0xFE);
            else Emit(0x62, 0xF1, 0xFE, 0x48);
            Emit((byte)(store ? 0x7F : 0x6F), (byte)modrm);
        }

        internal void CpuVector(string[] c, int address)
        {
            int bytes, other;
            int dest = VectorCell(c[1], out bytes);
            int src = dest;
            if (address < 0)
            {
                src = VectorCell(c[2], out other);
                if (other != bytes) throw MachineSyntax("Vector widths differ");
            }
            bool math = c[0] == "simd";
            bool single = math && c[4] == "float32", dbl = math && c[4] == "float64";
            bool floating = single || dbl;
            int lane = -1, opcode = 0;
            bool extended = false;
            if (math)
            {
                if (floating)
                    opcode = c[3] == "+" ? 0x58 : c[3] == "-" ? 0x5C : c[3] == "*" ? 0x59 : 0x5E;
                else
                {
                    lane = Array.IndexOf(new[] {"int8", "int16", "int32", "int64"}, c[4].StartsWith("uint") ? c[4].Substring(1) : c[4]);
                    if (lane < 0) throw MachineSyntax("Invalid SIMD element type");
                    if (c[3] == "+") opcode = new[] { 0xFC, 0xFD, 0xFE, 0xD4 }[lane];
                    else if (c[3] == "-") opcode = new[] { 0xF8, 0xF9, 0xFA, 0xFB }[lane];
                    else if (c[3] == "*" && lane == 1) opcode = 0xD5;
                    else if (c[3] == "*" && (lane == 2 || (lane == 3 && bytes == 64)))
                    { extended = true; opcode = 0x40; }
                    else throw MachineSyntax("Unsupported packed integer operation");
                }
            }
            if (bytes == 64) CpuFeature(lane == 0 || lane == 1 ? "avx512bw" :
                extended && lane == 3 ? "avx512dq" : "avx512f", true);
            else if (bytes == 32) CpuFeature(math && !floating ? "avx2" : "avx", true);
            else if (extended) CpuFeature("sse41", true);

            if (address >= 0)
            {
                CheckedAddress(address, bytes);
                ValueToRax(); Emit(0x48, 0x85, 0xC0);
                RuntimeCheck(0x85, "null vector address");
            }
            if (c[0] == "store") ValueToRax();
            else { Emit(0x48, 0x8D, 0x84, 0x24); Displacement(dest); }
            if (c[0] == "load") DirectMove(0, 1, false);
            else { Emit(0x48, 0x8D, 0x8C, 0x24); Displacement(src); }
            if (!math) VectorMove(bytes, 1, false);
            else
            {
                VectorMove(bytes, 0, false); VectorMove(bytes, 9, false);
                if (bytes == 16)
                {
                    if (!single) Emit(0x66);
                    Emit(0x0F);
                    if (extended) Emit(0x38);
                }
                else if (bytes == 32)
                {
                    if (extended) Emit(0xC4, 0xE2, 0x7D);
                    else Emit(0xC5, (byte)(single ? 0xFC : 0xFD));
                }
                else Emit(0x62, (byte)(extended ? 0xF2 : 0xF1),
                    (byte)(single ? 0x7C : dbl || lane == 3 ? 0xFD : 0x7D), 0x48);
                Emit((byte)opcode, 0xC1);
            }
            VectorMove(bytes, 0, true);
            if (bytes > 16) Emit(0xC5, 0xF8, 0x77);
        }
    }
}

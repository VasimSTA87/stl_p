using System;
using System.Collections.Generic;
using System.IO;
using STL.Expressions;
using STL.LIb;
using STL.Parser;
using STL.Statements;

namespace STL.Compiler.Native
{
    // Uses the existing interpreter parser and its statement/expression tree.
    // Unsupported nodes fail before any executable is written.
    internal sealed partial class NativeCompiler
    {
        private readonly X64Emitter emitter = new X64Emitter();
        private readonly Dictionary<string, int> variables = new Dictionary<string, int>(StringComparer.Ordinal);
        private enum ValueKind { Number, String, Array, Null, StringArray,
            uint1, int8, uint8, int16, uint16, int32, uint32, int64, uint64,
            float8, ufloat8, float16, ufloat16, float32, ufloat32, float64, ufloat64,
            Array_uint1, Array_int8, Array_uint8, Array_int16, Array_uint16, Array_int32, Array_uint32, Array_int64, Array_uint64,
            Array_float8, Array_ufloat8, Array_float16, Array_ufloat16, Array_float32, Array_ufloat32, Array_float64, Array_ufloat64,
            RuntimeNumeric = 1000 }

        private static bool IsSizedInteger(ValueKind kind) { return (int)kind >= (int)ValueKind.uint1 && (int)kind <= (int)ValueKind.uint64; }
        private static bool IsSizedFloat(ValueKind kind) { return (int)kind >= (int)ValueKind.float8 && (int)kind <= (int)ValueKind.ufloat64; }
        private static bool IsSizedNumeric(ValueKind kind) { return IsSizedInteger(kind) || IsSizedFloat(kind); }
        private static int FloatBits(ValueKind kind)
        { return int.Parse(kind.ToString().Substring(kind.ToString().StartsWith("u", StringComparison.Ordinal) ? 6 : 5), System.Globalization.CultureInfo.InvariantCulture); }
        private static ValueKind ExplicitKind(string name)
        {
            ValueKind kind;
            if (!Enum.TryParse<ValueKind>(name, out kind) || !IsSizedNumeric(kind))
                throw new CompilerException("Native: explicit type '" + name + "' is not implemented yet.", 0);
            return kind;
        }
        private static ValueKind PromoteFloat(ValueKind left, ValueKind right)
        {
            return left == ValueKind.Number || right == ValueKind.Number ||
                (IsSizedFloat(left) && FloatBits(left) == 64) || (IsSizedFloat(right) && FloatBits(right) == 64)
                ? ValueKind.float64 : ValueKind.float32;
        }
        private void ConvertToFloatOperand(ValueKind source, bool allowRounding, string context)
        {
            if (IsSizedInteger(source)) emitter.SizedIntegerToDouble(UnsignedInteger(source), allowRounding, context);
            else if (source != ValueKind.Number && !IsSizedFloat(source))
                throw new CompilerException("Native: " + context + " requires a numeric value.", 0);
        }
        private void ConvertTyped(ValueKind source, ValueKind target, bool explicitConversion, string context)
        {
            if (IsSizedInteger(target)) ConvertInteger(source, target, explicitConversion, context);
            else if (IsSizedFloat(target))
            {
                ConvertToFloatOperand(source, explicitConversion, context);
                emitter.CheckSizedFloat(FloatBits(target), target.ToString().StartsWith("u", StringComparison.Ordinal), context);
            }
            else throw new CompilerException("Native: unsupported explicit numeric type.", 0);
        }
        private static bool UnsignedInteger(ValueKind kind) { return kind.ToString().StartsWith("u", StringComparison.Ordinal); }
        private static int IntegerBits(ValueKind kind)
        { return int.Parse(kind.ToString().Substring(UnsignedInteger(kind) ? 4 : 3), System.Globalization.CultureInfo.InvariantCulture); }
        private static ValueKind IntegerKind(string name)
        {
            ValueKind kind;
            if (!Enum.TryParse<ValueKind>(name, out kind) || !IsSizedInteger(kind))
                throw new CompilerException("Native: explicit type '" + name + "' is not implemented yet.", 0);
            return kind;
        }
        private static ValueKind IntegerOperand(ValueKind kind)
        {
            if (kind == ValueKind.Number) return ValueKind.int64;
            if (!IsSizedInteger(kind)) throw new CompilerException("Native: sized integer arithmetic requires integer operands.", 0);
            return kind;
        }
        private static ValueKind PromoteSized(ValueKind left, ValueKind right)
        {
            left = IntegerOperand(left); right = IntegerOperand(right);
            int l = IntegerBits(left), r = IntegerBits(right);
            bool lu = UnsignedInteger(left), ru = UnsignedInteger(right);
            if (lu == ru) return IntegerKind((lu ? "uint" : "int") + Math.Max(l, r));
            int signed = lu ? r : l, unsigned = lu ? l : r;
            if (unsigned == 64)
                throw new CompilerException("Native: mixing uint64 with signed integers requires an explicit conversion.", 0);
            return IntegerKind("int" + (signed > unsigned ? signed : unsigned < 8 ? 8 : unsigned * 2));
        }
        private static bool IsBitwiseOperator(string op)
        { return op == "&" || op == "|" || op == "^" || op == "<<" || op == ">>"; }

        private static bool IsShift(string op) { return op == "<<" || op == ">>"; }

        private static ValueKind BitwiseKind(string operation, ValueKind left, ValueKind right)
        {
            if ((left != ValueKind.Number && !IsSizedInteger(left)) ||
                (right != ValueKind.Number && !IsSizedInteger(right)))
                throw new CompilerException("Native: bitwise operations require integers.", 0);
            if (left == ValueKind.Number && right == ValueKind.Number) return ValueKind.Number;
            return IsShift(operation) ? IntegerOperand(left) : PromoteSized(left, right);
        }

        private static ValueKind BitwiseNotKind(ValueKind operand)
        {
            if (operand != ValueKind.Number && !IsSizedInteger(operand))
                throw new CompilerException("Native: bitwise not requires an integer.", 0);
            return operand;
        }

        // Share the operator implementation and inference with the six original built-ins.
        private Expression BitwiseBuiltinExpression(FunctionalExpression call)
        {
            if (call == null || functions.ContainsKey(call.NativeName) || foreignFunctions.ContainsKey(call.NativeName))
                return null;
            string op;
            switch (call.NativeName)
            {
                case "band": op = "&"; break;
                case "bor": op = "|"; break;
                case "bxor": op = "^"; break;
                case "bshl": op = "<<"; break;
                case "bshr": op = ">>"; break;
                case "bnot":
                    if (call.NativeArguments.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    return new UnaryExpression('~', call.NativeArguments[0]);
                default: return null;
            }
            if (call.NativeArguments.Count != 2) throw BuiltinArity(call.NativeName, 2);
            return new BinaryExpression(op, call.NativeArguments[0], call.NativeArguments[1]);
        }

        private ValueKind EmitBitwise(string operation, ValueKind left, ValueKind right, int leftSlot)
        {
            ValueKind result = BitwiseKind(operation, left, right);
            if (result == ValueKind.Number) { emitter.Bitwise(operation, leftSlot); return result; }

            ConvertInteger(right, IsShift(operation) ? ValueKind.uint64 : result, false, "right bitwise operand");
            int rightSlot = emitter.NewSlot(); emitter.StoreSlot(rightSlot);
            emitter.LoadSlot(leftSlot);
            ConvertInteger(left, result, false, "left bitwise operand");
            emitter.StoreSlot(leftSlot);
            emitter.LoadSlot(rightSlot);
            emitter.SizedBitwise(operation, leftSlot, UnsignedInteger(result), IntegerBits(result));
            return result;
        }

        private ValueKind EmitBitwiseNot(ValueKind operand)
        {
            BitwiseNotKind(operand);
            if (operand == ValueKind.Number) emitter.BitwiseNot();
            else emitter.SizedBitwiseNot(UnsignedInteger(operand), IntegerBits(operand));
            return operand;
        }

        private void ConvertInteger(ValueKind source, ValueKind target, bool truncate, string context)
        {
            if (source == ValueKind.Number || IsSizedFloat(source))
                emitter.DoubleToSizedInteger(UnsignedInteger(target), IntegerBits(target), truncate, context);
            else if (IsSizedInteger(source))
                emitter.CheckSizedInteger(UnsignedInteger(source), UnsignedInteger(target), IntegerBits(target), context);
            else throw new CompilerException("Native: " + context + " requires a numeric value.", 0);
        }
        private ValueKind EmitExplicitNumber(ExplicitTypeExpression expression)
        {
            ValueKind kind = ExplicitKind(expression.TypeName);
            if (expression.NativeHasLiteral)
            {
                var number = (SizedNumber)expression.Eval();
                if (IsSizedFloat(kind)) emitter.LoadNumber(number.Real);
                else
                {
                    ulong bits = UnsignedInteger(kind) ? (ulong)number.Integer : unchecked((ulong)(long)number.Integer);
                    emitter.LoadInteger(bits);
                }
            }
            else
            {
                if (!EmitRuntimeRead(expression.NativeOperand, source => ConvertTyped(source, kind, true, "conversion to " + kind)))
                {
                    ValueKind source = EmitExpression(expression.NativeOperand);
                    ConvertTyped(source, kind, true, "conversion to " + kind);
                }
            }
            return kind;
        }
        private void RequireCondition(Expression expression)
        {
            if (EmitRuntimeRead(expression, EmitTruth)) return;
            EmitTruth(EmitExpression(expression));
        }
        private void EmitTruth(ValueKind kind)
        {
            if (IsSizedInteger(kind)) emitter.SizedTruthToNumber();
            else if (IsSizedFloat(kind)) emitter.CheckFloatTruth();
            else if (!IsNumericKind(kind)) throw new CompilerException("Native: condition must be numeric.", 0);
        }

        // Encode rank and numeric leaf kind in the specialization key. Rank one
        // keeps its previous values; higher ranks contain references to children.
        private const int MaxTypedRank = 8;
        private const int TypedKindCount = (int)ValueKind.ufloat64 - (int)ValueKind.uint1 + 1;
        private static bool IsTypedArray(ValueKind kind)
        { return (int)kind >= (int)ValueKind.Array_uint1 && (int)kind < (int)ValueKind.Array_uint1 + MaxTypedRank * TypedKindCount; }
        private static int TypedRank(ValueKind kind)
        { return ((int)kind - (int)ValueKind.Array_uint1) / TypedKindCount + 1; }
        private static ValueKind TypedArrayKind(ValueKind element, int rank = 1)
        {
            if (!IsSizedNumeric(element) || rank < 1 || rank > MaxTypedRank)
                throw new CompilerException("Native: invalid typed array rank or leaf type.", 0);
            return (ValueKind)((int)ValueKind.Array_uint1 + (rank - 1) * TypedKindCount + (int)element - (int)ValueKind.uint1);
        }
        private static ValueKind LiteralKind(FunctionalExpression call)
        {
            return call.LiteralRank == 0 ? ValueKind.Array :
                TypedArrayKind(ExplicitKind(call.LiteralElementType), call.LiteralRank);
        }
        private static ValueKind ElementKind(ValueKind array)
        {
            return (ValueKind)((int)ValueKind.uint1 + ((int)array - (int)ValueKind.Array_uint1) % TypedKindCount);
        }
        private static ValueKind IndexedKind(ValueKind array, int indices)
        {
            int rank = TypedRank(array);
            if (indices < 1 || indices > rank)
                throw new CompilerException("Native: incorrect number of typed array indices.", 0);
            return indices == rank ? ElementKind(array) : TypedArrayKind(ElementKind(array), rank - indices);
        }
        private static ValueKind TypedAccessKind(ValueKind array, int indices, bool set, string name)
        {
            if (name == "arrGetString") throw new CompilerException("Native: a numeric typed array cannot return a string.", 0);
            ValueKind result = IndexedKind(array, indices);
            if (set && IsTypedArray(result)) throw new CompilerException("Native: use a complete index to write a typed array element; replacing subarrays is not allowed.", 0);
            if (name == "arrGetArray" && !IsTypedArray(result)) throw new CompilerException("Native: arrGetArray requires a subarray index.", 0);
            return result;
        }
        private static int TypedArrayTag(ValueKind element)
        { return 4 + (int)element - (int)ValueKind.uint1; }
        private static bool IsArrayKind(ValueKind kind)
        { return kind == ValueKind.Array || kind == ValueKind.StringArray || IsTypedArray(kind); }
        private static bool IsByteArrayKind(ValueKind kind)
        { return kind == ValueKind.String || kind == TypedArrayKind(ValueKind.uint8); }
        private static ValueKind ArrayStorageKind(ValueKind kind)
        { return kind == ValueKind.String ? TypedArrayKind(ValueKind.uint8) : kind; }
        private static bool IsProtectedKind(ValueKind kind)
        { return IsSizedNumeric(kind) || kind == ValueKind.String || kind == ValueKind.RuntimeNumeric; }
        private static bool IsRuntimeNumericKind(ValueKind kind)
        { return kind == ValueKind.Number || IsSizedNumeric(kind) || kind == ValueKind.RuntimeNumeric; }

        private static bool IsComprehensionCounter(ValueKind kind)
        { return kind == ValueKind.Number || IsSizedNumeric(kind); }

        private static ValueKind ComprehensionArrayKind(ValueKind element)
        {
            if (IsSizedNumeric(element)) return TypedArrayKind(element);
            // Nested comprehensions store row references, just like typed literals.
            if (IsTypedArray(element)) return TypedArrayKind(ElementKind(element), TypedRank(element) + 1);
            if (element == ValueKind.String) return ValueKind.StringArray;
            if (element == ValueKind.Number || element == ValueKind.Array || element == ValueKind.StringArray)
                return ValueKind.Array;
            throw new CompilerException("Native: unsupported array comprehension element type " + element +
                "; select a fixed number, string, or legacy array.", 0);
        }

        private static void ValidateComprehensionUpdate(ValueKind counter, ValueKind update, Expression expression)
        {
            if (!IsComprehensionCounter(counter) || !IsComprehensionCounter(update) ||
                (counter != update && (counter == ValueKind.Number || SizedTypes.AllowsTypeChange(expression))))
                throw new CompilerException("Native: array comprehension update must preserve the loop variable type.", 0);
        }
        private ValueKind PreserveAssignedKind(string name, ValueKind next, Expression expression)
        {
            if (uncertain.Contains(name) && !SizedTypes.AllowsTypeChange(expression))
                throw new CompilerException("Native: '" + name + "' may have different protected types; use an explicit numeric prefix or a quoted literal to reset it.", 0);
            ValueKind previous;
            if (assigned.Contains(name) && kinds.TryGetValue(name, out previous) && IsProtectedKind(previous) &&
                !SizedTypes.AllowsTypeChange(expression))
            {
                if (previous == ValueKind.String)
                {
                    if (next != ValueKind.String)
                        throw new CompilerException("Native: '" + name + "' has string type; use an explicit numeric prefix to change it.", 0);
                }
                else ConvertTyped(next, previous, false, "variable or field '" + name + "' (" + previous + ")");
                return previous;
            }
            return next;
        }

        private static bool IsNumericKind(ValueKind kind)
        { return kind == ValueKind.Number || kind == ValueKind.Null; }

        // Null has its own static kind, with a zero payload for numeric contexts.
        // Text conversion must retain the literal spelling used by NullValue.
        private void ConvertToText(ValueKind kind)
        {
            if (kind == ValueKind.Null) emitter.LoadString("null");
            else if (kind == ValueKind.Number || IsSizedFloat(kind)) emitter.NumberToString();
            else if (IsSizedInteger(kind)) emitter.SizedIntegerToString(UnsignedInteger(kind));
            else if (kind == ValueKind.String) emitter.TextToRawUtf8();
            else throw new CompilerException("Native: array-to-text conversion is not supported.", 0);
        }
        private readonly Dictionary<string, ValueKind> kinds = new Dictionary<string, ValueKind>(StringComparer.Ordinal);

        private HashSet<string> assigned = new HashSet<string>(StringComparer.Ordinal);
        // A name may have different encodings on paths that have joined. No
        // implicit assignment may silently discard a protected runtime type.
        private readonly HashSet<string> uncertain = new HashSet<string>(StringComparer.Ordinal);
        // One persistent location per name and encoding, shared by all paths.
        // Non-packed values share the ordinary eight-byte root slot.
        private readonly Dictionary<string, Dictionary<ValueKind, int>> namedSlots =
            new Dictionary<string, Dictionary<ValueKind, int>>(StringComparer.Ordinal);
        private sealed class FlowState
        {
            internal HashSet<string> Assigned, Uncertain;
            internal Dictionary<string, ValueKind> Kinds;
            internal Dictionary<string, int> Slots;
        }
        private sealed class FlowExit
        {
            internal FlowState State;
            internal X64Emitter.Label Label;
        }
        // Only names at heterogeneous numeric joins need a tagged cell.
        // The raw payload and tag live outside traced roots in ordinary frames.
        private sealed class RuntimeCell
        {
            internal int Payload, Tag;
            // Null means all numeric tags are possible (persistent cells).
            internal HashSet<ValueKind> PossibleKinds;
        }
        private readonly Dictionary<string, RuntimeCell> runtimeCells =
            new Dictionary<string, RuntimeCell>(StringComparer.Ordinal);
        private sealed class LoopFlow
        {
            internal FlowState Entry;
            internal readonly List<FlowExit> BreakExits = new List<FlowExit>();
            internal readonly Dictionary<string, HashSet<ValueKind>> FirstOrdinary =
                new Dictionary<string, HashSet<ValueKind>>(StringComparer.Ordinal);
            internal readonly Dictionary<string, HashSet<ValueKind>> ProtectedWrites =
                new Dictionary<string, HashSet<ValueKind>>(StringComparer.Ordinal);
        }
        private readonly Stack<LoopFlow> loopFlows = new Stack<LoopFlow>();
        private readonly Stack<X64Emitter.Label> breakTargets = new Stack<X64Emitter.Label>();
        private readonly Stack<X64Emitter.Label> continueTargets = new Stack<X64Emitter.Label>();
        private int controlDepth;
        private readonly Dictionary<string, FunctionDefineStatement> functions = new Dictionary<string, FunctionDefineStatement>(StringComparer.Ordinal);
        private readonly HashSet<string> staticLambdaNames = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, FunctionInfo> specializations = new Dictionary<string, FunctionInfo>(StringComparer.Ordinal);
        private bool inferenceChanged;
        private ValueKind activeReturnKind;
        private readonly List<FunctionInfo> functionOrder = new List<FunctionInfo>();
        private X64Emitter.Label returnTarget;
        private bool kernel32Imported;
        private readonly Dictionary<string, ForeignSignature> foreignFunctions =
            new Dictionary<string, ForeignSignature>(StringComparer.Ordinal);
        private readonly List<ForeignSignature> foreignOrder = new List<ForeignSignature>();
        private readonly Dictionary<string, X64Emitter.Label> callbackEntries =
            new Dictionary<string, X64Emitter.Label>(StringComparer.Ordinal);

        private readonly Dictionary<string, X64Emitter.Label> dialogEntries =
            new Dictionary<string, X64Emitter.Label>(StringComparer.Ordinal);

        private readonly Dictionary<string, X64Emitter.Label> windowEntries =
            new Dictionary<string, X64Emitter.Label>(StringComparer.Ordinal);
        private ForeignSignature windowModule, windowDefault;
        private readonly Dictionary<string, X64Emitter.Label> parallelEntries =
            new Dictionary<string, X64Emitter.Label>(StringComparer.Ordinal);
        private ForeignSignature createWork, submitWork, waitWork, closeWork;
        private readonly Dictionary<string, X64Emitter.Label> parallelMapEntries =
            new Dictionary<string, X64Emitter.Label>(StringComparer.Ordinal);

        private readonly Dictionary<string, X64Emitter.Label> threadEntries =
            new Dictionary<string, X64Emitter.Label>(StringComparer.Ordinal);
        private bool threadApiUsed, threadLifecycleUsed, syncApiUsed, clockApiUsed, tcpApiUsed, tcpPollUsed, tcpResolveUsed, udpApiUsed, ipv6TextUsed, ipv6ResolveUsed, httpsUsed;
        private readonly Dictionary<string, ForeignSignature> tcpImports = new Dictionary<string, ForeignSignature>(StringComparer.Ordinal);

        private readonly Dictionary<string, ForeignSignature> httpsImports = new Dictionary<string, ForeignSignature>(StringComparer.Ordinal);

        private bool netAsyncUsed;
        private ForeignSignature[] netAsyncImports;

        private static int NetAsyncOperation(string name)
        {
            switch (name)
            {
                case "netAsyncAttach": return 0;
                case "netAsyncSend": return 1;
                case "netAsyncRecv": return 2;
                case "netAsyncWait": return 3;
                case "netAsyncStatus": return 4;
                case "netAsyncBytes": return 5;
                case "netAsyncOpError": return 6;
                case "netAsyncCopy": return 7;
                case "netAsyncCancel": return 8;
                case "netAsyncRelease": return 9;
                case "netAsyncClose": return 10;
                case "netAsyncCount": return 11;
                case "netAsyncOpCount": return 12;
                case "netAsyncError": return 13;
                case "netAsyncErrorDomain": return 14;
                case "netAsyncCloseAll": return 15;
                case "netAsyncSocket": return 16;
                case "netAsyncKind": return 17;
                case "netAsyncPending": return 18;
                case "netAsyncResolve4": return 19;
                case "netAsyncConnect4": return 20;
                case "netAsyncListen4": return 21;
                case "netAsyncAccept": return 22;
                case "netAsyncPort": return 23;
                case "netAsyncTake": return 24;
                case "netAsyncAddress4": return 25;
                case "netAsyncResolve6": return 26;
                case "netAsyncAddress6": return 27;
                case "netAsyncConnect6": return 28;
                case "netAsyncListen6": return 29;
                case "netAsyncUdp4": return 30;
                case "netAsyncUdp6": return 31;
                case "netAsyncSendTo4": return 32;
                case "netAsyncSendTo6": return 33;
                case "netAsyncRecvFrom": return 34;
                case "netAsyncSender4": return 35;
                case "netAsyncSenderPort": return 36;
                case "netAsyncSender6": return 37;
                case "netAsyncTlsUpgrade": return 38;
                case "netAsyncTlsUpgrade13": return 39;
                case "netAsyncTlsShutdown": return 40;
                case "netAsyncTlsProtocol": return 41;
                case "netAsyncTlsPending": return 42;
                case "netAsyncTlsErrorDomain": return 43;
                case "netAsyncTlsSetTimeouts": return 44;
                case "netAsyncTlsWrite": return 45;
                case "netAsyncTlsRead": return 46;
                case "netAsyncWaitMany": return 47;
                case "netAsyncTlsAccept": return 48;
                case "netAsyncTlsAccept13": return 49;
                default: return -1;
            }
        }

        private static ValueKind NetAsyncResultKind(string name, int count)
        {
            int op = NetAsyncOperation(name);
            int arity = op == 32 ? 5 : op == 33 ? 4 :
                op == 1 || op == 7 || op == 21 || op == 44 || op == 45 || op == 47 ? 3 :
                op == 2 || op == 20 || op == 27 || op == 29 || op == 30 || op == 34 || op == 37 ||
                op == 38 || op == 39 || op == 48 || op == 49 || op == 46 ? 2 :
                (op >= 11 && op <= 15) || op == 18 ? 0 : 1;
            if (arity != count) throw BuiltinArity(name, arity);
            switch (op)
            {
                case 0: case 1: case 2: case 3: case 11: case 12: case 15: case 16: case 18:
                case 19: case 20: case 21: case 22: case 24:
                case 26: case 28: case 29: case 30: case 31: case 32: case 33: case 34:
                case 38: case 39: case 40: case 42: case 45: case 46: case 48: case 49:
                    return ValueKind.uint64;
                case 4: case 14: case 17: case 43: return ValueKind.uint8;
                case 5: case 6: case 13: case 41: case 47: return ValueKind.uint32;
                case 7: case 23: case 25: case 35: case 36: return ValueKind.int64;
                default: return ValueKind.uint1;
            }
        }

        // Exact import pointer order in native/runtime/net_async.c.
        private void PrepareNetAsyncImports()
        {
            if (!netAsyncUsed) return;
            var imports = new List<ForeignSignature>();
            foreach (string export in new[] { "CreateIoCompletionPort", "GetQueuedCompletionStatus",
                "CancelIoEx", "CloseHandle", "GetLastError", "VirtualAlloc", "VirtualFree" })
                imports.Add(ThreadImport("kernel32.dll", export));
            foreach (string export in new[] { "WSASend", "WSARecv" })
                imports.Add(ThreadImport("ws2_32.dll", export));
            foreach (string export in new[] { "getpeername", "closesocket", "WSAGetLastError" })
                imports.Add(tcpImports[export]);
            foreach (string export in new[] { "WSASocketW", "bind", "listen", "getsockname", "setsockopt" })
                imports.Add(tcpImports[export]);
            foreach (string export in new[] { "WSAIoctl", "GetAddrInfoW", "FreeAddrInfoW" })
                imports.Add(ThreadImport("ws2_32.dll", export));
            foreach (string export in new[] { "CreateThread", "WaitForSingleObject", "PostQueuedCompletionStatus" })
                imports.Add(ThreadImport("kernel32.dll", export));
            foreach (string export in new[] { "WSASendTo", "WSARecvFrom" })
                imports.Add(ThreadImport("ws2_32.dll", export));
            netAsyncImports = imports.ToArray();
        }

        private bool tlsUsed;
        private ForeignSignature[] tlsImports;

        private static int TlsOperation(string name)
        {
            switch (name)
            {
                case "tlsUpgrade": return 0;
                case "tlsUpgrade13": return 11;
                case "tlsAccept": return 12;
                case "tlsAccept13": return 13;
                case "tlsServerReady": return 14;
                case "tlsServerReady13": return 15;
                case "tlsIsServer": return 16;
                case "tlsRead": return 1;
                case "tlsWrite": return 2;
                case "tlsSetTimeouts": return 3;
                case "tlsClose": return 4;
                case "tlsCount": return 5;
                case "tlsError": return 6;
                case "tlsErrorDomain": return 7;
                case "tlsCloseAll": return 8;
                case "tlsProtocol": return 9;
                case "tlsPending": return 10;
                default: return -1;
            }
        }

        private static ValueKind TlsResultKind(string name, int count)
        {
            int op = TlsOperation(name);
            int arity = op == 0 || (op >= 11 && op <= 13) ? 2 : op >= 1 && op <= 3 ? 3 : op >= 5 && op <= 8 ? 0 : 1;
            if (arity != count) throw BuiltinArity(name, arity);
            switch (op)
            {
                case 0: case 5: case 8: case 10: case 11: case 12: case 13: return ValueKind.uint64;
                case 1: case 2: return ValueKind.int64;
                case 6: case 9: return ValueKind.uint32;
                case 7: return ValueKind.uint8;
                default: return ValueKind.uint1;
            }
        }

        // Exactly the pointer order defined in native/runtime/tls_client.c.
        private void PrepareTlsImports()
        {
            if (!tlsUsed) return;
            var imports = new List<ForeignSignature>();
            foreach (string export in new[] { "AcquireCredentialsHandleW", "InitializeSecurityContextW",
                "FreeContextBuffer", "DeleteSecurityContext", "FreeCredentialsHandle", "QueryContextAttributesW",
                "EncryptMessage", "DecryptMessage", "ApplyControlToken" })
                imports.Add(ThreadImport("secur32.dll", export));
            foreach (string export in new[] { "send", "recv", "closesocket", "WSAGetLastError", "ioctlsocket", "setsockopt" })
                imports.Add(tcpImports[export]);
            foreach (string export in new[] { "VirtualAlloc", "VirtualFree", "GetLastError" })
                imports.Add(ThreadImport("kernel32.dll", export));
            imports.Add(ThreadImport("secur32.dll", "AcceptSecurityContext"));
            foreach (string export in new[] { "CertOpenSystemStoreW", "CertFindCertificateInStore",
                "CertFreeCertificateContext", "CertCloseStore", "CertVerifyTimeValidity" })
                imports.Add(ThreadImport("crypt32.dll", export));
            tlsImports = imports.ToArray();
        }

        private static bool IsHttpsIntrinsic(string name)
        {
            switch (name)
            {
                case "httpsOpen": case "httpsSetTimeouts": case "httpsAddHeader":
                case "httpsSend": case "httpsStatus": case "httpsRead": case "httpsAvailable":
                case "httpsHeadersSize": case "httpsHeaderSize": case "httpsHeaders": case "httpsHeader":
                case "httpsClose": case "httpsCount": case "httpsCloseAll": case "httpsError": return true;
                default: return false;
            }
        }

        private static ValueKind HttpsResultKind(string name, int count)
        {
            int arity = name == "httpsSetTimeouts" ? 5 :
                name == "httpsOpen" || name == "httpsHeader" ? 4 :
                name == "httpsSend" || name == "httpsRead" || name == "httpsHeaders" ? 3 :
                name == "httpsAddHeader" || name == "httpsHeaderSize" ? 2 :
                name == "httpsCount" || name == "httpsCloseAll" || name == "httpsError" ? 0 : 1;
            if (count != arity) throw BuiltinArity(name, arity);
            switch (name)
            {
                case "httpsOpen": case "httpsCount": case "httpsCloseAll": return ValueKind.uint64;
                case "httpsStatus": return ValueKind.int32;
                case "httpsError": return ValueKind.uint32;
                case "httpsRead": case "httpsAvailable": case "httpsHeadersSize": case "httpsHeaderSize":
                case "httpsHeaders": case "httpsHeader": return ValueKind.int64;
                default: return ValueKind.uint1;
            }
        }

        private void PrepareHttpsImports()
        {
            if (!httpsUsed) return;
            foreach (string export in new[] { "WinHttpOpen", "WinHttpConnect", "WinHttpOpenRequest",
                "WinHttpSetOption", "WinHttpSetTimeouts", "WinHttpAddRequestHeaders",
                "WinHttpSendRequest", "WinHttpWriteData", "WinHttpReceiveResponse", "WinHttpQueryHeaders",
                "WinHttpQueryDataAvailable", "WinHttpReadData", "WinHttpCloseHandle" })
                httpsImports.Add(export, ThreadImport("winhttp.dll", export));
        }

        private static bool IsTcpIntrinsic(string name)
        {
            switch (name)
            {
                case "threadNetBuffer": case "threadNetCapacity":
                case "ipv4": case "tcpOpen": case "tcpBind": case "tcpConnect": case "tcpListen":
                case "tcpAccept": case "tcpSend": case "tcpReceive": case "tcpShutdown":
                case "tcpSetReceiveTimeout": case "tcpSetSendTimeout":
                case "tcpLocalPort": case "tcpPeerPort": case "tcpLocalAddress": case "tcpPeerAddress":
                case "tcpClose": case "tcpCount": case "tcpCloseAll": case "tcpError":
                case "tcpSetBlocking": case "tcpPendingBytes": case "tcpSocketError":
                case "tcpPoll": case "tcpPollMany": case "tcpSetNoDelay": case "tcpSetKeepAlive":
                case "tcpResolve4": case "tcpResolveAll4": return true;
                default: return false;
            }
        }

        private static bool IsUdpIntrinsic(string name)
        {
            switch (name)
            {
                case "udpOpen": case "udpBind": case "udpConnect": case "udpSend": case "udpReceive":
                case "udpSendTo": case "udpReceiveFrom": case "udpSenderAddress": case "udpSenderPort":
                case "udpLocalAddress": case "udpLocalPort": case "udpPeerAddress": case "udpPeerPort":
                case "udpSetBlocking": case "udpSetReceiveTimeout": case "udpSetSendTimeout": case "udpSetBroadcast":
                case "udpPendingBytes": case "udpSocketError": case "udpPoll": case "udpPollMany": case "netPollMany":
                case "udpCount": case "udpClose": case "udpCloseAll": case "udpError": return true;
                default: return false;
            }
        }

        // Membership option numbers are Windows ws2ipdef.h constants.
        private static int MulticastMembershipOption(string name)
        {
            switch (name)
            {
                case "udpJoin4": case "udpJoin6": return 12;
                case "udpLeave4": case "udpLeave6": return 13;
                case "udpJoinSource4": return 15;
                case "udpLeaveSource4": return 16;
                case "udpBlockSource4": return 17;
                case "udpUnblockSource4": return 18;
                case "udpBlockSource6": return 43;
                case "udpUnblockSource6": return 44;
                case "udpJoinSource6": return 45;
                case "udpLeaveSource6": return 46;
                default: return 0;
            }
        }

        private static bool TryMulticastOption(string name, out int family, out int level,
            out int option, out ValueKind argument)
        {
            family = name.EndsWith("6", StringComparison.Ordinal) ? 23 : 2;
            level = family == 23 ? 41 : 0;
            argument = ValueKind.uint1;
            switch (name)
            {
                case "udpSetMulticastInterface4": case "udpMulticastInterface4":
                case "udpSetMulticastInterface6": case "udpMulticastInterface6":
                    option = 9; argument = ValueKind.uint32; return true;
                case "udpSetMulticastTtl4": case "udpMulticastTtl4":
                case "udpSetMulticastHops6": case "udpMulticastHops6":
                    option = 10; argument = ValueKind.uint8; return true;
                case "udpSetMulticastLoop4": case "udpMulticastLoop4":
                case "udpSetMulticastLoop6": case "udpMulticastLoop6":
                    option = 11; return true;
                case "udpSetReuseAddress": case "udpReuseAddress":
                    family = 0; level = 0xFFFF; option = 4; return true;
                case "udpSetExclusiveAddressUse": case "udpExclusiveAddressUse":
                    family = 0; level = 0xFFFF; option = ~4; return true;
                default: option = 0; return false;
            }
        }

        private static bool IsMulticastIntrinsic(string name)
        {
            int family, level, option; ValueKind argument;
            return MulticastMembershipOption(name) != 0 ||
                TryMulticastOption(name, out family, out level, out option, out argument);
        }

        private static ValueKind MulticastResultKind(string name, int count)
        {
            int membership = MulticastMembershipOption(name);
            bool ipv6 = name.EndsWith("6", StringComparison.Ordinal);
            bool setter = name.StartsWith("udpSet", StringComparison.Ordinal);
            int arity = membership == 0 ? (setter ? 2 : 1) :
                ipv6 ? (membership <= 13 ? 2 : 3) : (membership <= 13 ? 3 : 4);
            if (count != arity) throw BuiltinArity(name, arity);
            // Getters preserve all DWORD values and reserve -1 for OS errors.
            return membership != 0 || setter ? ValueKind.uint1 : ValueKind.int64;
        }

        private static bool IsIpv6Intrinsic(string name)
        {
            switch (name)
            {
                case "ipv6Endpoint": case "ipv6Text": case "netResolve6":
                case "tcpOpen6": case "udpOpen6": case "tcpBind6": case "tcpConnect6":
                case "udpBind6": case "udpConnect6": case "udpSendTo6": case "udpReceiveFrom6":
                case "tcpLocalEndpoint6": case "tcpPeerEndpoint6":
                case "udpLocalEndpoint6": case "udpPeerEndpoint6": case "udpSenderEndpoint6":
                case "netFamily": case "netSetV6Only": return true;
                default: return false;
            }
        }

        private static ValueKind Ipv6ResultKind(string name, int count)
        {
            int arity = name == "ipv6Endpoint" || name == "udpSendTo6" ? 4 :
                name == "netResolve6" || name == "udpReceiveFrom6" ? 3 :
                name == "tcpOpen6" || name == "udpOpen6" ? 0 :
                name == "ipv6Text" || name == "netFamily" ? 1 : 2;
            if (count != arity) throw BuiltinArity(name, arity);
            switch (name)
            {
                case "tcpOpen6": case "udpOpen6": return ValueKind.uint64;
                case "ipv6Text": return ValueKind.String;
                case "netResolve6": case "udpSendTo6": case "udpReceiveFrom6": return ValueKind.int32;
                case "netFamily": return ValueKind.uint8;
                default: return ValueKind.uint1;
            }
        }

        private static ValueKind UdpResultKind(string name, int count)
        {
            int arity = name == "udpSendTo" ? 5 :
                name == "udpOpen" || name == "udpCount" || name == "udpCloseAll" || name == "udpError" ? 0 :
                name == "udpBind" || name == "udpConnect" || name == "udpSend" || name == "udpReceive" ||
                name == "udpReceiveFrom" || name == "udpPoll" || name == "udpPollMany" || name == "netPollMany" ? 3 :
                name == "udpSetBlocking" || name == "udpSetReceiveTimeout" || name == "udpSetSendTimeout" ||
                name == "udpSetBroadcast" ? 2 : 1;
            if (count != arity) throw BuiltinArity(name, arity);
            switch (name)
            {
                case "udpOpen": case "udpCount": case "udpCloseAll": return ValueKind.uint64;
                case "udpSend": case "udpReceive": case "udpSendTo": case "udpReceiveFrom":
                case "udpLocalPort": case "udpPeerPort": case "udpSenderPort": case "udpSocketError":
                case "udpPoll": case "udpPollMany": case "netPollMany": case "udpError": return ValueKind.int32;
                case "udpLocalAddress": case "udpPeerAddress": case "udpSenderAddress": case "udpPendingBytes": return ValueKind.int64;
                default: return ValueKind.uint1;
            }
        }

        // Explicit numeric types preserve opaque handles and exact byte counts.
        private static ValueKind TcpResultKind(string name, int count)
        {
            int arity = name == "ipv4" ? 4 :
                name == "threadNetBuffer" || name == "threadNetCapacity" || name == "tcpOpen" || name == "tcpCount" || name == "tcpCloseAll" || name == "tcpError" ? 0 :
                name == "tcpBind" || name == "tcpConnect" || name == "tcpSend" || name == "tcpReceive" ||
                name == "tcpPoll" || name == "tcpPollMany" || name == "tcpResolveAll4" ? 3 :
                name == "tcpListen" || name == "tcpShutdown" || name == "tcpSetReceiveTimeout" || name == "tcpSetSendTimeout" ||
                name == "tcpSetBlocking" || name == "tcpSetNoDelay" || name == "tcpSetKeepAlive" ? 2 : 1;
            if (count != arity) throw BuiltinArity(name, arity);
            switch (name)
            {
                case "ipv4": return ValueKind.uint32;
                case "threadNetBuffer": case "threadNetCapacity":
                case "tcpOpen": case "tcpAccept": case "tcpCount": case "tcpCloseAll": return ValueKind.uint64;
                case "tcpSend": case "tcpReceive": case "tcpLocalPort": case "tcpPeerPort": case "tcpError":
                case "tcpPoll": case "tcpPollMany": case "tcpSocketError": case "tcpResolveAll4": return ValueKind.int32;
                case "tcpLocalAddress": case "tcpPeerAddress": case "tcpPendingBytes": case "tcpResolve4": return ValueKind.int64;
                default: return ValueKind.uint1;
            }
        }

        private bool workerNetworkUsed;
        private ForeignSignature[] workerMemoryImports;

        private bool gcControlUsed;
        internal const string GcBuiltinNames = "gcEnabled gcEnable gcDisable gcRequest gcPending gcRequested gcCompleted gcPoll gcCollections " +
            "gcLastFreedBytes gcFreedBytes gcPeakBytes gcLiveObjects gcThreshold gcBudgetBytes gcSetThreshold";
        private static readonly HashSet<string> gcOps =
            new HashSet<string>(GcBuiltinNames.Split(' '), StringComparer.Ordinal);

        private static bool WorkerGcQuery(string name)
        {
            return name == "gcRequest" || name == "gcRequested" || name == "gcCompleted" || name == "gcPending" || name == "gcEnabled";
        }

        private static ValueKind GcControlKind(string name, int count)
        {
            int arity = name == "gcSetThreshold" ? 1 : 0;
            if (count != arity) throw BuiltinArity(name, arity);
            return name == "gcPending" || name == "gcPoll" || name == "gcEnabled" ||
                name == "gcEnable" || name == "gcDisable" ? ValueKind.uint1 : ValueKind.uint64;
        }

        private bool sharedUsed;
        private ForeignSignature[] sharedImports;
        // The dispatch ABI reserves 0 for compiler-generated shutdown.
        private static readonly Dictionary<string, int> sharedOps = BuildSharedOps();

        private static Dictionary<string, int> BuildSharedOps()
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            string[] basic = { "sharedAlloc", "sharedCount", "sharedBytes", "sharedHandles",
                "sharedValid", "sharedSize", "sharedRefs", "sharedRelease", "sharedRetain",
                "sharedSlice", "sharedClone", "sharedContains", "sharedFill", "sharedCopy" };
            for (int i = 0; i < basic.Length; i++) map.Add(basic[i], i + 1);
            string[] words = { "Load", "Store", "Exchange", "CompareExchange", "FetchAdd",
                "FetchSub", "FetchAnd", "FetchOr", "FetchXor" };
            string[] widths = { "8", "16", "32", "64" };
            for (int i = 0; i < words.Length; i++)
                for (int j = 0; j < widths.Length; j++)
                    map.Add("shared" + words[i] + widths[j], 32 + 4 * i + j);
            return map;
        }

        internal static string SharedBuiltinNames { get { return string.Join(" ", sharedOps.Keys); } }

        private static ValueKind SharedResult(string name, int count)
        {
            int op = sharedOps[name];
            int arity = op >= 32 ? (op < 36 ? 2 : op >= 44 && op < 48 ? 4 : 3) :
                op >= 2 && op <= 4 ? 0 : op == 10 || op == 12 ? 3 : op == 13 ? 4 : op == 14 ? 5 : 1;
            if (count != arity) throw BuiltinArity(name, arity);
            if (op >= 32) return IntegerKind("uint" + (8 << (op & 3)));
            return op == 5 || op == 8 || op == 12 ? ValueKind.uint1 : ValueKind.uint64;
        }

        private ValueKind EmitShared(FunctionalExpression call)
        {
            var args = call.NativeArguments;
            int op = sharedOps[call.NativeName];
            ValueKind result = SharedResult(call.NativeName, args.Count);
            // The result stays in XMM0, so sequential calls reuse the five slots.
            emitter.EmitScratchCase(() =>
            {
                int frame = emitter.SharedArguments();
                for (int i = 0; i < args.Count; i++)
                {
                    ValueKind target = op >= 32 && i >= 2 ? result :
                        op == 13 && i == 2 ? ValueKind.uint8 : ValueKind.uint64;
                    MachineArgument(args[i], target, call.NativeName);
                    emitter.StoreSlot(frame + 8 * i);
                }
                emitter.SharedCall(op, frame);
            });
            return result;
        }

        private void PrepareWorkerMemoryImports()
        {
            foreach (FunctionInfo info in functionOrder)
            {
                if (!info.WorkerMemory || !IsThreadSpecialization(info)) continue;
                workerMemoryImports = new[] {
                    ThreadImport("kernel32.dll", "HeapCreate"), ThreadImport("kernel32.dll", "HeapAlloc"),
                    ThreadImport("kernel32.dll", "HeapReAlloc"), ThreadImport("kernel32.dll", "HeapFree"),
                    ThreadImport("kernel32.dll", "HeapDestroy")
                };
                break;
            }
        }
        private ForeignSignature workerAlloc, workerFree;

        private void PrepareTcpImports()
        {
            if (!tcpApiUsed) return;
            foreach (FunctionInfo info in functionOrder)
                if (info.Network && IsThreadSpecialization(info)) workerNetworkUsed = true;
            if (workerNetworkUsed)
            {
                workerAlloc = ThreadImport("kernel32.dll", "VirtualAlloc");
                workerFree = ThreadImport("kernel32.dll", "VirtualFree");
            }
            foreach (string export in new[] { "WSAStartup", "WSACleanup", "WSASocketW", "WSAGetLastError",
                "bind", "connect", "listen", "accept", "send", "recv", "shutdown", "setsockopt",
                "getsockname", "getpeername", "closesocket", "ioctlsocket", "getsockopt" })
                tcpImports.Add(export, ThreadImport("ws2_32.dll", export));
            if (udpApiUsed)
                foreach (string export in new[] { "sendto", "recvfrom" })
                    tcpImports.Add(export, ThreadImport("ws2_32.dll", export));
            if (tcpPollUsed)
                foreach (string export in new[] { "select", "__WSAFDIsSet" })
                    tcpImports.Add(export, ThreadImport("ws2_32.dll", export));
            if (ipv6TextUsed)
                foreach (string export in new[] { "InetPtonW", "InetNtopW" })
                    tcpImports.Add(export, ThreadImport("ws2_32.dll", export));
            if (tcpResolveUsed || ipv6ResolveUsed)
                foreach (string export in new[] { "GetAddrInfoW", "FreeAddrInfoW" })
                    tcpImports.Add(export, ThreadImport("ws2_32.dll", export));
        }
        private bool createDirUsed, removeDirUsed;
        private ForeignSignature createDirectoryImport, removeDirectoryImport;
        private bool groupWaitUsed;
        private ForeignSignature threadWaitMultiple;
        private ForeignSignature threadCreate, threadWait, threadClose, threadGetId, threadSleep;
        private ForeignSignature syncCreateEvent, syncSetEvent, syncResetEvent, syncCreateSemaphore,
            syncReleaseSemaphore, syncCreateMutex, syncReleaseMutex, clockCounter, clockFrequency;

        private static bool IsSyncIntrinsic(string name)
        {
            switch (name)
            {
                case "eventCreate": case "eventSet": case "eventReset":
                case "semaphoreCreate": case "semaphoreRelease":
                case "mutexCreate": case "mutexRelease":
                case "syncWait": case "syncPoll": case "syncClose": case "syncCount": case "syncCloseAll":
                    return true;
                default: return false;
            }
        }

        private static bool IsClockIntrinsic(string name)
        { return name == "clockTicks" || name == "clockFrequency"; }

        private static ValueKind SyncResultKind(string name, int count)
        {
            int arity = name == "eventCreate" || name == "semaphoreCreate" ||
                name == "semaphoreRelease" || name == "syncWait" ? 2 :
                name == "mutexCreate" || name == "syncCount" || name == "syncCloseAll" ? 0 : 1;
            if (count != arity) throw BuiltinArity(name, arity);
            switch (name)
            {
                case "eventCreate": case "semaphoreCreate": case "mutexCreate":
                case "syncCount": case "syncCloseAll": return ValueKind.uint64;
                case "syncWait": case "syncPoll": return ValueKind.uint8;
                case "semaphoreRelease": return ValueKind.uint32;
                default: return ValueKind.uint1;
            }
        }

        internal const string ThreadGroupNames = "threadWaitAny threadWaitAll threadReadyAny threadReadyAll threadResult";

        private static bool IsGroupWait(string name)
        {
            return name == "threadWaitAny" || name == "threadWaitAll" ||
                name == "threadReadyAny" || name == "threadReadyAll";
        }

        private static bool IsThreadIntrinsic(string name)
        {
            switch (name)
            {
                case "threadStart": case "threadWait": case "threadReady": case "threadJoin":
                case "threadJoinAll": case "threadCount": case "threadId": case "threadSleep": case "threadResult": return true;
                default: return IsGroupWait(name);
            }
        }

        private static ValueKind[] ThreadParameterKinds(int count)
        {
            var kinds = new ValueKind[count];
            for (int i = 0; i < count; i++) kinds[i] = ValueKind.uint64;
            return kinds;
        }

        private static ValueKind ThreadResultKind(string name, int count)
        {
            if (name == "threadStart")
            {
                if (count < 1 || count > 5)
                    throw new CompilerException("Native threadStart: expects a literal worker name and 0..4 arguments.", 0);
                return ValueKind.uint64;
            }
            int arity = name == "threadWait" ? 2 :
                (name == "threadReady" || name == "threadJoin" || name == "threadSleep" ||
                 name == "threadWaitAny" || name == "threadWaitAll" || name == "threadResult") ? 1 : 0;
            if (count != arity) throw BuiltinArity(name, arity);
            if (name == "threadWait" || name == "threadReady" || name == "threadWaitAll" || name == "threadReadyAll") return ValueKind.uint1;
            if (name == "threadId") return ValueKind.uint32;
            return ValueKind.uint64;
        }

        private ValueKind InferThreadIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = ThreadResultKind(name, args.Count);
            threadApiUsed = true;
            if (IsGroupWait(name)) groupWaitUsed = true;
            if (name != "threadId" && name != "threadSleep") threadLifecycleUsed = true;
            if (name == "threadStart")
            {
                string workerName = ForeignSignature.CallbackName(args[0]);
                FunctionDefineStatement worker;
                if (!functions.TryGetValue(workerName, out worker) || worker.NativeParameters.Count != args.Count - 1)
                    throw new CompilerException("Native threadStart: worker must name a user function with the same number of arguments.", 0);
                if (!threadEntries.ContainsKey(workerName))
                {
                    ValidateThreadFunction(worker);
                    inferenceChanged = true;
                    threadEntries.Add(workerName, new X64Emitter.Label());
                }
                GetSpecialization(worker, ThreadParameterKinds(args.Count - 1));
            }
            return result;
        }

        private ForeignSignature ThreadImport(string library, string export)
        {
            var signature = new ForeignSignature { Alias = "<thread-" + export + ">",
                Library = library, Export = export, Result = ForeignKind.Void, Parameters = new ForeignKind[0] };
            foreignOrder.Add(signature);
            return signature;
        }

        private void PrepareThreadImports()
        {
            if (gcControlUsed || threadApiUsed || syncApiUsed || tcpApiUsed || httpsUsed)
                threadGetId = ThreadImport("kernel32.dll", "GetCurrentThreadId");
            if (threadApiUsed) threadSleep = ThreadImport("kernel32.dll", "Sleep");
            if (groupWaitUsed) threadWaitMultiple = ThreadImport("kernel32.dll", "WaitForMultipleObjects");
            if (threadLifecycleUsed) threadCreate = ThreadImport("kernel32.dll", "CreateThread");
            if (threadLifecycleUsed || syncApiUsed)
            {
                threadWait = ThreadImport("kernel32.dll", "WaitForSingleObject");
                threadClose = ThreadImport("kernel32.dll", "CloseHandle");
            }
            if (syncApiUsed)
            {
                syncCreateEvent = ThreadImport("kernel32.dll", "CreateEventW");
                syncSetEvent = ThreadImport("kernel32.dll", "SetEvent");
                syncResetEvent = ThreadImport("kernel32.dll", "ResetEvent");
                syncCreateSemaphore = ThreadImport("kernel32.dll", "CreateSemaphoreW");
                syncReleaseSemaphore = ThreadImport("kernel32.dll", "ReleaseSemaphore");
                syncCreateMutex = ThreadImport("kernel32.dll", "CreateMutexW");
                syncReleaseMutex = ThreadImport("kernel32.dll", "ReleaseMutex");
            }
            if (clockApiUsed)
            {
                clockCounter = ThreadImport("kernel32.dll", "QueryPerformanceCounter");
                clockFrequency = ThreadImport("kernel32.dll", "QueryPerformanceFrequency");
            }
            // Dedicated workers make no CRT calls, even on a checked failure.
            // Keep their fatal diagnostic on a Win32-only path.
            if (threadEntries.Count != 0)
                emitter.ConfigureNativeThreadFailure(ThreadImport("kernel32.dll", "GetStdHandle"),
                    ThreadImport("kernel32.dll", "WriteFile"), ThreadImport("kernel32.dll", "ExitProcess"));
        }

        private static int ParallelMapMaximum(Expression expression)
        {
            var literal = expression as ValueExpression;
            if (literal == null) return 8; // Nonliteral counts are checked at runtime.
            var number = literal.NativeValue as DoubleValue;
            double count = number == null ? 0 : number.ToDouble();
            if (!(count >= 1 && count <= 8) || count != Math.Truncate(count))
                throw new CompilerException("Native parallelMap: worker count must be an integer from 1 to 8.", 0);
            return (int)count;
        }

        private void PrepareParallelImports()
        {
            if (parallelEntries.Count == 0) return;
            createWork = new ForeignSignature { Alias = "<parallel-create>", Library = "kernel32.dll", Export = "CreateThreadpoolWork" };
            submitWork = new ForeignSignature { Alias = "<parallel-submit>", Library = "kernel32.dll", Export = "SubmitThreadpoolWork" };
            waitWork = new ForeignSignature { Alias = "<parallel-wait>", Library = "kernel32.dll", Export = "WaitForThreadpoolWorkCallbacks" };
            closeWork = new ForeignSignature { Alias = "<parallel-close>", Library = "kernel32.dll", Export = "CloseThreadpoolWork" };
            foreignOrder.Add(createWork);
            foreignOrder.Add(submitWork);
            foreignOrder.Add(waitWork);
            foreignOrder.Add(closeWork);
        }

        private void PrepareWindowImports()
        {
            if (!foreignOrder.Exists(x => Array.IndexOf(x.Parameters, ForeignKind.WindowClass) >= 0)) return;
            windowModule = new ForeignSignature { Alias = "<window-module>", Library = "kernel32.dll",
                Export = "GetModuleHandleW", Result = ForeignKind.Handle, Parameters = new[] { ForeignKind.NullPointer } };
            windowDefault = new ForeignSignature { Alias = "<window-default>", Library = "user32.dll",
                Export = "DefWindowProcW", Result = ForeignKind.I64,
                Parameters = new[] { ForeignKind.Handle, ForeignKind.U32, ForeignKind.Handle, ForeignKind.I64 } };
            foreignOrder.Add(windowModule);
            foreignOrder.Add(windowDefault);
        }

        private static bool IsKernel32Function(string name)
        {
            return name == "GetTickCount64" || name == "GetCurrentProcessId" ||
                name == "GetCurrentThreadId" || name == "Sleep";
        }

        private sealed class FunctionInfo
        {
            internal FunctionDefineStatement Definition;
            internal ValueKind[] ParameterKinds;
            internal bool Network, WorkerMemory, WorkerHelper;
            internal ValueKind? ReturnKind;
            internal ClosureShape Closure;
            internal readonly Dictionary<string, ValueKind> Boxes = new Dictionary<string, ValueKind>(StringComparer.Ordinal);
            internal X64Emitter.Label Entry = new X64Emitter.Label();
        }

        // Include imported sources. Keep the conservative set for generated worker
        // bodies, which can enter validation without a token stream.
        private readonly HashSet<string> builtinNames = new HashSet<string>(StringComparer.Ordinal);
        private void ObserveBuiltins(IEnumerable<Token> tokens)
        {
            foreach (Token token in tokens)
            {
                if (token.GetTokenType() != TokenType.Word) continue;
                string name = token.GetText();
                if (name == "pi" || name == "e" || name == "zero") builtinNames.Add(name);
            }
        }

        private NativeCompiler() { }

        private void InitializeBuiltins()
        {
            if (builtinNames.Contains("pi")) InitializeNumber("pi", Math.PI);
            if (builtinNames.Contains("e")) InitializeNumber("e", Math.E);
            if (builtinNames.Contains("zero")) InitializeNumber("zero", 0);
        }

        private void InitializeNumber(string name, double value)
        {
            int slot = NamedSlot(name, ValueKind.Number);
            variables.Add(name, slot);
            kinds.Add(name, ValueKind.Number);
            assigned.Add(name);
            emitter.LoadNumber(value);
            emitter.StoreSlot(slot);
        }

        public static void CompileToFile(string source, string outputPath)
        {
            CompileToFileInProject(source, outputPath, AppDomain.CurrentDomain.BaseDirectory, null);
        }

        // Keep the old two-argument entry point for callers of the compiler API.
        public static void CompileToFileInProject(string source, string outputPath, string baseDirectory, string sourceFile)
        {
            if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Output path is required.");
            byte[] executable = CompileProject(source, baseDirectory, sourceFile);
            string fullPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
            File.WriteAllBytes(fullPath, executable);
        }

        public static byte[] Compile(string source)
        {
            return CompileProject(source, AppDomain.CurrentDomain.BaseDirectory, null);
        }

        internal static byte[] CompileProject(string source, string baseDirectory, string sourceFile,
            NativeTarget target = NativeTarget.Windows)
        {
            string root = Path.GetFullPath(string.IsNullOrEmpty(baseDirectory)
                ? AppDomain.CurrentDomain.BaseDirectory : baseDirectory);
            var tokens = new Lexer(source ?? string.Empty, sourceFile).Tokenize();
            Statement program = new STL.Parser.Parser(tokens, sourceFile).Parse();
            var compiler = new NativeCompiler();
            compiler.emitter.Target = target;
            compiler.ObserveBuiltins(tokens);
            var expanded = new BlockStatement();
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(sourceFile) && sourceFile != "<main>")
                active.Add(Path.GetFullPath(Path.Combine(root, sourceFile)));
            compiler.ExpandImports(program, expanded, root, active, loaded, false);
            compiler.InitializeBuiltins();
            compiler.PrepareWindowImports();
            var foreignImports = compiler.EmitProgram(expanded);
            byte[] code = compiler.emitter.Finish();
            if (target != NativeTarget.Windows)
                return Freestanding.Link(target, code, compiler.emitter.StringData, compiler.emitter.References);
            return PeWriter.Build(code, compiler.emitter.Frames, compiler.emitter.StringData, foreignImports,
                compiler.emitter.References, UsesWindowsSubsystem(source));
        }

        // Opt in only in the main file, on its first physical line. A comment
        // remains valid STL in the interpreter; imported modules cannot change PE mode.
        private static bool UsesWindowsSubsystem(string source)
        {
            using (var reader = new StringReader(source ?? string.Empty))
            {
                string first = reader.ReadLine();
                return first != null && first.TrimStart('\uFEFF').Trim() == "// @stl subsystem=windows";
            }
        }

        // The legacy graphics assembly is managed. Its native companion exports
        // a fixed ABI and enters CLR on the caller's thread, preserving OpenTK state.
        private void RegisterGraphicsImports()
        {
            RegisterGraphicsImport("Create", ForeignKind.Void, ForeignKind.Utf16, ForeignKind.I32, ForeignKind.I32);
            RegisterGraphicsImport("Create3D", ForeignKind.Void, ForeignKind.Utf16, ForeignKind.I32, ForeignKind.I32);
            RegisterGraphicsImport("PollEvents", ForeignKind.Void);
            RegisterGraphicsImport("ShouldClose", ForeignKind.I32);
            RegisterGraphicsImport("GetDeltaTime", ForeignKind.F64);
            RegisterGraphicsImport("KeyDown", ForeignKind.I32, ForeignKind.I32);
            RegisterGraphicsImport("BeginFrame", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("BeginFrame3D", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("EndFrame", ForeignKind.Void);
            RegisterGraphicsImport("DrawRectangle", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("SetPerspective", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("SetCamera", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("MoveCamera", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("DrawCube", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("DrawLine3D", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("DrawLine", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64);
            RegisterGraphicsImport("DrawCircle", ForeignKind.Void, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.F64, ForeignKind.I32);
            RegisterGraphicsImport("Close", ForeignKind.Void);
        }

        private void RegisterGraphicsImport(string name, ForeignKind result, params ForeignKind[] parameters)
        {
            var signature = new ForeignSignature { Alias = name, Library = "stlgraphicsbridge.dll",
                Export = "StlGraphics" + name, Result = result, Parameters = parameters };
            ForeignSignature previous;
            if (foreignFunctions.TryGetValue(name, out previous))
            {
                if (!previous.SameAs(signature))
                    throw new CompilerException("Native: conflicting graphics import '" + name + "'.", 0);
                return;
            }
            if (foreignOrder.Count >= 128)
                throw new CompilerException("Native: extern declaration limit (128) exceeded.", 0);
            foreignFunctions.Add(name, signature);
            foreignOrder.Add(signature);
        }

        // Import modules at compile time by parsing their source, never executing it.
        // Restrict modules to public functions and compile-time raw schemas until
        // global storage and per-file access semantics are shared by both backends.
        private void ExpandImports(Statement program, BlockStatement destination, string root,
            HashSet<string> active, HashSet<string> loaded, bool isModule)
        {
            var block = program as BlockStatement;
            if (block == null) throw Unsupported(program);
            bool seenStatement = false;
            foreach (Statement child in block.NativeStatements)
            {
                var standalone = child as FunctionalStatement;
                var external = standalone == null ? null : standalone.NativeFunction as FunctionalExpression;
                if (external != null && external.NativeName == "extern")
                {
                    if (seenStatement)
                        throw new CompilerException("Native: place extern declarations before other statements.", 0);
                    ForeignSignature signature = ForeignSignature.Parse(external);
                    ForeignSignature previous;
                    if (foreignFunctions.TryGetValue(signature.Alias, out previous))
                    {
                        if (!previous.SameAs(signature))
                            throw new CompilerException("Native: conflicting extern alias '" + signature.Alias + "'.", 0);
                        continue;
                    }
                    if (foreignOrder.Count >= 128)
                        throw new CompilerException("Native: extern declaration limit (128) exceeded.", 0);
                    foreignFunctions.Add(signature.Alias, signature);
                    foreignOrder.Add(signature);
                    continue;
                }
                var import = child as ImportStatement;
                if (import == null)
                {
                    seenStatement = true;
                    // Native v1 can lower top-level lambda bindings to ordinary
                    // statically dispatched functions, without a closure allocation.
                    var binding = child as AssigmentStatement;
                    var lambda = binding == null ? null : binding.NativeExpression as LambdaExpression;
                    if (lambda != null && isModule)
                    {
                        if (!staticLambdaNames.Add(binding.NativeVariable))
                            throw new CompilerException("Native: duplicate lambda binding '" + binding.NativeVariable + "'.", 0);
                        var lowered = new FunctionDefineStatement(binding.NativeVariable,
                            new List<string>(lambda.Parameters), lambda.Body, binding.NativeAccess);
                        if (isModule && binding.NativeAccess != AccessModifier.Public)
                            throw new CompilerException("Native: imported lambda bindings must be public.", 0);
                        destination.Add(lowered);
                        continue;
                    }
                    var definition = child as FunctionDefineStatement;
                    if (isModule && RawDeclaration(child) == null && (definition == null || definition.NativeAccess != AccessModifier.Public))
                        throw new CompilerException("Native: imported STL modules may contain only imports, raw layouts and public functions.", 0);
                    destination.Add(child);
                    continue;
                }
                if (seenStatement)
                    throw new CompilerException("Native: place all imports before other statements.", 0);
                if (import.NativeType == "dll" && string.Equals(import.NativeModule, "kernel32", StringComparison.OrdinalIgnoreCase))
                {
                    kernel32Imported = true;
                    continue;
                }
                if (import.NativeType == "dll" && string.Equals(import.NativeModule, "STL_Graphics", StringComparison.OrdinalIgnoreCase))
                {
                    RegisterGraphicsImports();
                    continue;
                }
                if (import.NativeType != "stl")
                    throw new CompilerException("Native: unsupported library '" + import.NativeModule +
                        "' (supported imports: STL modules, kernel32.dll and STL_Graphics.dll; use the stlmanaged module for other .NET Framework methods).", 0);
                string path = Path.GetFullPath(Path.Combine(root, import.NativeModule + ".stl"));
                if (active.Contains(path))
                    throw new CompilerException("Native: circular STL import: " + path, 0);
                if (loaded.Contains(path)) continue;
                if (active.Count >= 64 || loaded.Count >= 256)
                    throw new CompilerException("Native: module import limit exceeded.", 0);
                active.Add(path);
                try
                {
                    if (!File.Exists(path)) throw new FileNotFoundException("STL module not found.", path);
                    string moduleSource = File.ReadAllText(path);
                    var moduleTokens = new Lexer(moduleSource, path).Tokenize();
                    ObserveBuiltins(moduleTokens);
                    Statement module = new STL.Parser.Parser(moduleTokens, path).Parse();
                    ExpandImports(module, destination, root, active, loaded, true);
                    loaded.Add(path);
                }
                catch (CompilerException exception)
                {
                    throw new CompilerException("Native import '" + path + "': " + exception.Message, exception.Line);
                }
                catch (Exception exception)
                {
                    throw new CompilerException("Native import '" + path + "': " + exception.Message, 0);
                }
                finally { active.Remove(path); }
            }
        }

        private IList<PeWriter.ForeignLibrary> EmitProgram(Statement program)
        {
            var root = program as BlockStatement;
            if (root == null) throw Unsupported(program);
            // Native declarations are static and only allowed at top level.
            foreach (Statement child in root.NativeStatements)
            {
                var definition = child as FunctionDefineStatement;
                if (definition == null) continue;
                string name = definition.NativeName;
                if (kernel32Imported && IsKernel32Function(name))
                    throw new CompilerException("Native: function conflicts with kernel32 import: '" + name + "'.", 0);
                if (IsMachineIntrinsic(name) || foreignFunctions.ContainsKey(name) || name == "extern" || name == "utf16Decode" || name == "parallelPair" || name == "parallelMap")
                    throw new CompilerException("Native: function conflicts with extern declaration: '" + name + "'.", 0);
                if (functions.ContainsKey(name))
                    throw new CompilerException("Native: duplicate function '" + name + "'.", 0);
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (string parameter in definition.NativeParameters)
                {
                    if (parameter == "pi" || parameter == "e" || parameter == "zero" ||
                        staticLambdaNames.Contains(parameter) || !names.Add(parameter))
                        throw new CompilerException("Native: invalid or duplicate parameter '" + parameter + "'.", 0);
                }
                functions.Add(name, definition);
            }
            CollectRawStructureLayouts(root);
            ResolveForeignAggregates();
            // Raw schema declarations are compile-time only. Remove only the
            // top-level declaration statements; a call in any expression is invalid.
            var executableRoot = new BlockStatement();
            foreach (Statement child in root.NativeStatements)
                if (RawDeclaration(child) == null) executableRoot.Add(child);
            root = executableRoot;
            InferSignatures(root);
            InitializeClosureBoxes(mainBoxes, null, -1);
            if (createDirUsed) createDirectoryImport = ThreadImport("kernel32.dll", "CreateDirectoryW");
            if (removeDirUsed) removeDirectoryImport = ThreadImport("kernel32.dll", "RemoveDirectoryW");
            PrepareParallelImports();
            PrepareThreadImports();
            if (sharedUsed)
                sharedImports = new[] {
                    ThreadImport("kernel32.dll", "VirtualAlloc"), ThreadImport("kernel32.dll", "VirtualFree"),
                    ThreadImport("kernel32.dll", "AcquireSRWLockExclusive"), ThreadImport("kernel32.dll", "ReleaseSRWLockExclusive")
                };
            PrepareWorkerMemoryImports();
            PrepareTcpImports();
            PrepareHttpsImports();
            PrepareTlsImports();
            PrepareNetAsyncImports();
            var foreignImports = emitter.PrepareForeignImports(foreignOrder);
            if (gcControlUsed) emitter.EnableGcControl();
            if (gcControlUsed || threadLifecycleUsed || syncApiUsed || tcpApiUsed || httpsUsed) emitter.InitializeNativeThreads(threadGetId);
            if (sharedUsed) emitter.InitializeShared(sharedImports);
            if (tcpApiUsed) emitter.InitializeTcp(tcpImports["WSAStartup"]);
            if (tlsUsed) emitter.InitializeTls(tlsImports);
            if (netAsyncUsed) emitter.InitializeNetAsync(netAsyncImports, tlsUsed);
            foreach (Statement child in root.NativeStatements)
                if (!(child is FunctionDefineStatement)) EmitStatement(child);
            // Structured normal shutdown: no background worker can outlive
            // the STL process's normal main path. Errors still terminate.
            if (threadLifecycleUsed) emitter.MachineThreadJoinAll(threadGetId);
            if (sharedUsed) emitter.SharedCall(0, emitter.SharedArguments());
            if (syncApiUsed) emitter.MachineSyncCloseAll(threadGetId);
            if (httpsUsed) emitter.MachineHttpsCloseAll(threadGetId);
            if (tlsUsed) emitter.MachineTlsCall(8, -1, -1, -1, threadGetId);
            if (netAsyncUsed) emitter.MachineNetAsyncCall(15, -1, -1, -1, threadGetId);
            if (tcpApiUsed)
            {
                emitter.MachineTcpCloseAll(threadGetId, 0); // all socket kinds on shutdown
                emitter.FinishTcp(tcpImports["WSACleanup"]);
            }
            emitter.EndFrame(true);
            foreach (FunctionInfo info in functionOrder) EmitFunction(info);
            foreach (var callback in callbackEntries)
            {
                var info = specializations[Signature(callback.Key, new[] { ValueKind.Number, ValueKind.Number })];
                emitter.EmitEnumCallback(callback.Value, info.Entry);
            }
            foreach (var callback in dialogEntries)
            {
                var info = specializations[Signature(callback.Key, DialogParameterKinds())];
                emitter.EmitDialogCallback(callback.Value, info.Entry);
            }
            foreach (var callback in windowEntries)
            {
                var info = specializations[Signature(callback.Key, DialogParameterKinds())];
                emitter.EmitWindowCallback(callback.Value, info.Entry, windowDefault);
            }
            foreach (var worker in parallelEntries)
            {
                var info = specializations[Signature(worker.Key, new[] { ValueKind.Number })];
                emitter.EmitParallelWorker(worker.Value, info.Entry);
            }
            foreach (var worker in parallelMapEntries)
            {
                var info = specializations[Signature(worker.Key, new[] { ValueKind.Number })];
                emitter.EmitParallelMapWorker(worker.Value, info.Entry);
            }
            foreach (var worker in threadEntries)
            {
                int count = functions[worker.Key].NativeParameters.Count;
                var info = specializations[Signature(worker.Key, ThreadParameterKinds(count))];
                emitter.EmitNativeThreadEntry(worker.Value, info.Entry);
            }
            if (threadLifecycleUsed) emitter.EmitNativeThreadRuntime(threadWait, threadClose);
            if (syncApiUsed) emitter.EmitSyncRuntime(threadClose);
            if (httpsUsed) emitter.EmitHttpsRuntime(httpsImports["WinHttpCloseHandle"]);
            if (sharedUsed) emitter.EmitSharedRuntime();
            if (workerMemoryImports != null) emitter.EmitWorkerMemoryRuntime();
            if (tlsUsed) emitter.EmitTlsRuntime();
            if (netAsyncUsed) emitter.EmitNetAsyncRuntime();
            if (tcpApiUsed) emitter.EmitTcpRuntime(tcpImports["closesocket"], tcpImports["WSAGetLastError"]);
            if (tcpPollUsed) emitter.EmitTcpPollRuntime(tcpImports["select"], tcpImports["__WSAFDIsSet"], tcpImports["WSAGetLastError"]);
            if (workerNetworkUsed)
            {
                emitter.EmitTcpRuntime(tcpImports["closesocket"], tcpImports["WSAGetLastError"], true);
                if (tcpPollUsed) emitter.EmitTcpPollRuntime(tcpImports["select"], tcpImports["__WSAFDIsSet"], tcpImports["WSAGetLastError"], true);
            }
            if (tcpResolveUsed) emitter.EmitTcpResolveRuntime(tcpImports["GetAddrInfoW"], tcpImports["FreeAddrInfoW"]);
            if (ipv6ResolveUsed) emitter.EmitTcpResolveRuntime(tcpImports["GetAddrInfoW"], tcpImports["FreeAddrInfoW"], true);
            emitter.EmitHeapRuntime();
            return foreignImports;
        }

        private bool IsThreadSpecialization(FunctionInfo info)
        {
            return info.WorkerHelper || threadEntries.ContainsKey(info.Definition.NativeName) &&
                Array.TrueForAll(info.ParameterKinds, kind => kind == ValueKind.uint64);
        }

        private void EmitFunction(FunctionInfo info)
        {
            activeCpuInfo = info;
            // Each invocation owns its local variables and temporary slots.
            variables.Clear(); kinds.Clear(); assigned.Clear(); uncertain.Clear(); namedSlots.Clear(); runtimeCells.Clear();
            emittingFunction = true; boxes.Clear();
            controlDepth = 0;
            returnTarget = new X64Emitter.Label();
            activeReturnKind = info.ReturnKind.Value;
            emitter.Mark(info.Entry);
            // Only verified numeric worker specializations bypass the root
            // registry. Dedicated workers also use a Win32-only failure path.
            bool nativeThread = IsThreadSpecialization(info);
            emittingThread = nativeThread;
            bool privateNetwork = nativeThread && info.Network;
            bool privateMemory = nativeThread && info.WorkerMemory;
            bool worker = nativeThread || (info.ParameterKinds.Length == 1 &&
                info.ParameterKinds[0] == ValueKind.Number && parallelEntries.ContainsKey(info.Definition.NativeName));
            rootlessClosureFrame = worker;
            if (worker && (info.Closure != null || info.Boxes.Count != 0))
                throw ClosureError("closures are not available in rootless numeric/native-thread workers.");
            emitter.BeginFrame(!worker, nativeThread);
            int environment = -1;
            if (info.Closure != null)
            {
                environment = emitter.NewVariableSlot();
                emitter.StoreIncomingArgument(0, environment);
            }
            var parameters = info.Definition.NativeParameters;
            for (int i = 0; i < parameters.Count; i++)
            {
                ValueKind kind = info.ParameterKinds[i];
                int slot = NamedSlot(parameters[i], kind);
                variables.Add(parameters[i], slot);
                kinds.Add(parameters[i], kind);
                assigned.Add(parameters[i]);
                emitter.StoreIncomingArgument(i + (info.Closure == null ? 0 : 1), slot);
            }
            InitializeBuiltins();
            InitializeClosureBoxes(info.Boxes, info.Closure, environment);
            // Copy all incoming arguments before the allocation can clobber RCX.
            if (privateNetwork) emitter.BeginWorkerNetwork(workerAlloc);
            if (privateMemory) emitter.BeginWorkerMemory(workerMemoryImports);
            EmitStatement(info.Definition.NativeBody);
            emitter.LoadNumber(0); // Falling off the body returns zero.
            emitter.Mark(returnTarget);
            if (privateMemory) emitter.EndWorkerMemory();
            if (privateNetwork) emitter.EndWorkerNetwork(workerFree);
            emitter.EndFrame(false);
            emittingThread = false;
            returnTarget = null;
        }

        // The native ABI already carries all supported values as raw 64-bit
        // words. Specialize each function by its argument types, rather than
        // introducing runtime type tags or a second parser.
        private bool emittingThread;

        private static string Signature(string name, ValueKind[] parameters, bool workerHelper = false)
        {
            var key = new System.Text.StringBuilder(name).Append(':');
            if (workerHelper) key.Insert(0, "@worker:");
            foreach (ValueKind parameter in parameters) key.Append((int)parameter).Append(',');
            return key.ToString();
        }

        private FunctionInfo GetSpecialization(FunctionDefineStatement definition, ValueKind[] parameters, bool workerHelper = false)
        {
            string key = Signature(definition.NativeName, parameters, workerHelper);
            FunctionInfo info;
            if (specializations.TryGetValue(key, out info)) return info;
            if (functionOrder.Count >= 256)
                throw new CompilerException("Native: function specialization limit (256) exceeded.", 0);
            info = new FunctionInfo { Definition = definition, ParameterKinds = parameters, WorkerHelper = workerHelper };
            specializations.Add(key, info);
            functionOrder.Add(info);
            inferenceChanged = true;
            return info;
        }

        private static Dictionary<string, ValueKind?> InitialKinds()
        {
            return new Dictionary<string, ValueKind?>(StringComparer.Ordinal)
            {
                { "pi", ValueKind.Number }, { "e", ValueKind.Number }, { "zero", ValueKind.Number }
            };
        }

        private static Dictionary<string, ValueKind?> CopyKinds(Dictionary<string, ValueKind?> source)
        {
            return new Dictionary<string, ValueKind?>(source, StringComparer.Ordinal);
        }

        // Inference is monotone: unknown return types become concrete once
        // a return expression is known. Recursive cycles with a base return
        // are resolved by repeating the analysis. No speculative machine
        // code is emitted and no guessed pointer is interpreted as a number.
        private void InferSignatures(BlockStatement root)
        {
            int passes = 0;
            do
            {
                inferenceChanged = false;
                if (++passes > 512)
                    throw new CompilerException("Native: function type inference did not converge.", 0);
                var main = InitialKinds();
                inferringFunction = null; inferringBoxes = mainBoxes;
                foreach (Statement child in root.NativeStatements)
                    if (!(child is FunctionDefineStatement)) InferStatement(child, main, null);
                mainKinds = main;
                for (int i = 0; i < functionOrder.Count; i++)
                {
                    FunctionInfo info = functionOrder[i];
                    inferringFunction = info; inferringBoxes = info.Boxes;
                    var locals = InitialKinds();
                    if (info.Closure != null)
                        for (int c = 0; c < info.Closure.Names.Length; c++)
                            locals.Add(info.Closure.Names[c], info.Closure.Captures[c]);
                    for (int j = 0; j < info.ParameterKinds.Length; j++)
                        locals.Add(info.Definition.NativeParameters[j], info.ParameterKinds[j]);
                    inferringFunction = info;
                    InferStatement(info.Definition.NativeBody, locals, info);
                    inferringFunction = null;
                    if (CanFallThrough(info.Definition.NativeBody))
                        MergeReturn(info, ValueKind.Number, true);
                }
            } while (inferenceChanged);
            foreach (FunctionInfo info in functionOrder)
                if (!info.ReturnKind.HasValue)
                    throw new CompilerException("Native: cannot infer return type of '" +
                        info.Definition.NativeName + "'; a recursive function needs a concrete base return.", 0);
            foreach (var worker in parallelEntries)
                if (specializations[Signature(worker.Key, new[] { ValueKind.Number })].ReturnKind != ValueKind.Number)
                    throw new CompilerException("Native parallelPair: worker must return a number.", 0);
            foreach (var worker in threadEntries)
            {
                int count = functions[worker.Key].NativeParameters.Count;
                if (specializations[Signature(worker.Key, ThreadParameterKinds(count))].ReturnKind != ValueKind.uint64)
                    throw new CompilerException("Native threadStart: worker must explicitly return uint64 on every path: '" + worker.Key + "'.", 0);
            }
            foreach (var callback in callbackEntries)
                if (specializations[Signature(callback.Key, new[] { ValueKind.Number, ValueKind.Number })].ReturnKind != ValueKind.Number)
                    throw new CompilerException("Native: callback must return a number: '" + callback.Key + "'.", 0);
            foreach (var callback in dialogEntries)
                if (specializations[Signature(callback.Key, DialogParameterKinds())].ReturnKind != ValueKind.Number)
                    throw new CompilerException("Native: dialog callback must return a number: '" + callback.Key + "'.", 0);
            foreach (var callback in windowEntries)
                if (specializations[Signature(callback.Key, DialogParameterKinds())].ReturnKind != ValueKind.Number)
                    throw new CompilerException("Native: window callback must return a number: '" + callback.Key + "'.", 0);
        }

        // Deliberately fail closed. No calls, references, IO, FFI or structures
        // are permitted in a worker. Ordinary inference/emission still verifies
        // local assignment and supported arithmetic operators.
        // Reuse the native worker validation in editor execution. No native
        // executable is produced: only the AST and its numeric kinds are checked.
        internal static void ValidateInterpreterWorker(string name, UserDefineFunction worker)
        {
            if (worker == null || worker.GetArgsCount() != 1)
                throw new CompilerException("STL parallel worker must name a user function with one parameter.", 0);
            string parameter = worker.GetArgName(0);
            var locals = InitialKinds();
            if (locals.ContainsKey(parameter))
                throw new CompilerException("STL parallel worker has an invalid parameter.", 0);
            locals.Add(parameter, ValueKind.Number);
            RequireWorkerBody(worker.NumericWorkerBody);
            var compiler = new NativeCompiler();
            compiler.builtinNames.UnionWith(new[] { "pi", "e", "zero" });
            var info = new FunctionInfo
            {
                Definition = new FunctionDefineStatement(name, new List<string> { parameter }, worker.NumericWorkerBody),
                ParameterKinds = new[] { ValueKind.Number }
            };
            compiler.InferStatement(worker.NumericWorkerBody, locals, info);
            if (CanFallThrough(worker.NumericWorkerBody)) compiler.MergeReturn(info, ValueKind.Number, true);
            if (info.ReturnKind != ValueKind.Number)
                throw new CompilerException("STL parallel worker must return a number.", 0);
            // Emission also catches unsupported operators, illegal break/continue
            // and loop-local reads which inference alone cannot reject.
            compiler.emitter.EndFrame(true);
            compiler.parallelEntries.Add(name, new X64Emitter.Label());
            compiler.EmitFunction(info);
        }

        // Numeric, synchronous calls only. No managed strings, DNS or IOCP state.
        private static bool IsWorkerNetworkCall(string name)
        {
            if (name == "ipv4" || name == "tcpResolve4" || name == "tcpResolveAll4" ||
                name == "ipv6Endpoint" || name == "ipv6Text" || name == "netResolve6") return false;
            return IsTcpIntrinsic(name) || IsUdpIntrinsic(name) || IsIpv6Intrinsic(name) || IsMulticastIntrinsic(name);
        }

        // Keep operation numbers in sync with native/runtime/worker_memory.c.
        private static int WorkerMemoryOperation(string name)
        {
            switch (name)
            {
                case "memAlloc": return 1;
                case "memFree": return 2;
                case "memRealloc": return 3;
                case "memLiveCount": return 4;
                case "memLiveBytes": return 5;
                case "memBase": return 6;
                case "memSize": return 7;
                case "memRemaining": return 8;
                case "memContains": return 9;
                case "memCheck": return 10;
                case "memSlice": return 11;
                case "ptrCheckedIndex": return 12;
                case "memClone": return 13;
                case "memReverse": return 14;
                case "memCopy": return 15;
                case "memCompare": return 16;
                case "memEqual": return 17;
                case "memFill": return 18;
                case "memFind": return 19;
                case "memFindLast": return 20;
                case "memCount": return 21;
            }
            bool store, bigEndian; ValueKind kind;
            return TryMemoryAccess(name, out store, out kind, out bigEndian) ? 10 : -1;
        }

        private void EmitWorkerMemory(FunctionalExpression call, int op)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            bool store, bigEndian; ValueKind kind;
            bool access = TryMemoryAccess(name, out store, out kind, out bigEndian);
            int[] slots = { -1, -1, -1 };
            // Evaluate exactly once, in order. A nested argument can free or
            // resize the first block, so only validate after all evaluations.
            for (int i = 0; i < args.Count; i++)
            {
                ValueKind target = ValueKind.uint64;
                if (i == 1 && access) target = kind;
                else if (i == 1 && op >= 18) target = ValueKind.uint8;
                MachineArgument(args[i], target, name);
                slots[i] = emitter.NewSlot(); emitter.StoreSlot(slots[i]);
            }
            if (access)
            {
                int width = IntegerBits(kind);
                int length = emitter.NewSlot();
                emitter.LoadInteger((ulong)(width / 8)); emitter.StoreSlot(length);
                emitter.WorkerMemoryCall(10, slots[0], length);
                if (store)
                {
                    emitter.LoadSlot(slots[1]);
                    emitter.MachineStore(slots[0], width, bigEndian);
                }
                else emitter.MachineLoad(width, !UnsignedInteger(kind), bigEndian);
            }
            else emitter.WorkerMemoryCall(op, slots[0], slots[1], slots[2]);
        }

        private static bool IsNativeThreadWorkerIntrinsic(string name)
        {
            if (WorkerGcQuery(name) || sharedOps.ContainsKey(name) || WorkerMemoryOperation(name) >= 0) return true;
            if (name == "ipv4" || IsWorkerNetworkCall(name)) return true;
            if (name == "threadId" || name == "threadSleep" || name == "atomicFence" ||
                name == "cpuPause" || name == "nativeRdtsc" || IsClockIntrinsic(name) ||
                name == "syncWait" || name == "syncPoll" || name == "eventSet" || name == "eventReset" ||
                name == "semaphoreRelease" || name == "mutexRelease") return true;
            string operation; int width, arity;
            return TryFixedWordIntrinsic(name, out operation, out width, out arity);
        }

        // Check the whole call graph before emitting any rootless worker frame.
        private readonly HashSet<string> checkingWorkers = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> verifiedWorkers = new HashSet<string>(StringComparer.Ordinal);

        private void ValidateThreadFunction(FunctionDefineStatement definition)
        {
            string name = definition.NativeName;
            if (verifiedWorkers.Contains(name)) return;
            if (checkingWorkers.Count >= 256 || !checkingWorkers.Add(name))
                throw new CompilerException("Native threadStart: recursive or excessively deep worker call at '" + name + "'.", 0);
            try
            {
                RequireWorkerBody(definition.NativeBody, this);
                verifiedWorkers.Add(name);
            }
            finally { checkingWorkers.Remove(name); }
        }

        private bool ValidateWorkerCall(FunctionalExpression call)
        {
            FunctionDefineStatement definition;
            if (!functions.TryGetValue(call.NativeName, out definition)) return false;
            if (call.NativeArguments.Count != definition.NativeParameters.Count)
                throw new CompilerException("Native threadStart: incorrect argument count for '" + call.NativeName + "'.", 0);
            ValidateThreadFunction(definition);
            return true;
        }

        private static void RequireWorkerExpression(Expression expression, NativeCompiler threadCompiler = null)
        {
            var literal = expression as ValueExpression;
            if (literal != null && literal.NativeValue is DoubleValue) return;
            var variable = expression as VariableExpression;
            if (variable != null) return;
            var binary = expression as BinaryExpression;
            if (binary != null)
            { RequireWorkerExpression(binary.NativeLeft, threadCompiler); RequireWorkerExpression(binary.NativeRight, threadCompiler); return; }
            var comparison = expression as ConditionalExpression;
            if (comparison != null)
            { RequireWorkerExpression(comparison.NativeLeft, threadCompiler); RequireWorkerExpression(comparison.NativeRight, threadCompiler); return; }
            var ternary = expression as TernaryExpression;
            if (ternary != null)
            {
                RequireWorkerExpression(ternary.Condition, threadCompiler);
                RequireWorkerExpression(ternary.WhenTrue, threadCompiler);
                RequireWorkerExpression(ternary.WhenFalse, threadCompiler);
                return;
            }
            var unary = expression as UnaryExpression;
            if (unary != null) { RequireWorkerExpression(unary.NativeOperand, threadCompiler); return; }
            if (threadCompiler != null)
            {
                var conversion = expression as ExplicitTypeExpression;
                if (conversion != null && SizedTypes.IsInteger(conversion.TypeName))
                {
                    if (!conversion.NativeHasLiteral) RequireWorkerExpression(conversion.NativeOperand, threadCompiler);
                    return;
                }
                var call = expression as FunctionalExpression;
                if (call != null && (IsNativeThreadWorkerIntrinsic(call.NativeName) || threadCompiler.ValidateWorkerCall(call)))
                {
                    foreach (Expression arg in call.NativeArguments) RequireWorkerExpression(arg, threadCompiler);
                    return;
                }
            }
            throw new CompilerException(threadCompiler != null ?
                "Native threadStart: worker expressions require local numbers and approved atomic/bit/thread/network/memory intrinsics." :
                "Native parallelPair: worker expressions must be numeric and contain no calls or references.", 0);
        }

        private static void RequireWorkerBody(Statement statement, NativeCompiler threadCompiler = null)
        {
            var block = statement as BlockStatement;
            if (block != null) { foreach (Statement child in block.NativeStatements) RequireWorkerBody(child, threadCompiler); return; }
            var assignment = statement as AssigmentStatement;
            if (assignment != null)
            {
                RequireWorkerExpression(assignment.NativeExpression, threadCompiler);
                return;
            }
            var returned = statement as ReturnStatement;
            if (returned != null) { RequireWorkerExpression(returned.NativeExpression, threadCompiler); return; }
            var called = statement as FunctionalStatement;
            if (threadCompiler != null && called != null)
            {
                RequireWorkerExpression(called.NativeFunction, threadCompiler);
                return;
            }
            var conditional = statement as IfStatement;
            if (conditional != null)
            {
                RequireWorkerExpression(conditional.NativeCondition, threadCompiler);
                RequireWorkerBody(conditional.NativeThen, threadCompiler);
                if (conditional.NativeElse != null) RequireWorkerBody(conditional.NativeElse, threadCompiler);
                return;
            }
            var loop = statement as WhileStatement;
            if (loop != null)
            { RequireWorkerExpression(loop.NativeCondition, threadCompiler); RequireWorkerBody(loop.NativeBody, threadCompiler); return; }
            var post = statement as DoWhileStatement;
            if (post != null)
            { RequireWorkerExpression(post.NativeCondition, threadCompiler); RequireWorkerBody(post.NativeBody, threadCompiler); return; }
            var counted = statement as ForStatement;
            if (counted != null)
            {
                RequireWorkerBody(counted.NativeInitialization, threadCompiler);
                RequireWorkerExpression(counted.NativeCondition, threadCompiler);
                RequireWorkerBody(counted.NativeBody, threadCompiler);
                RequireWorkerBody(counted.NativeIncrement, threadCompiler);
                return;
            }
            if (statement is BreakStatement || statement is ContinueStatement) return;
            throw new CompilerException(threadCompiler != null ?
                "Native threadStart: worker must contain only local numeric computation, control flow and approved native calls." :
                "Native parallelPair: worker must contain only local numeric computation and control flow.", 0);
        }

        private static ValueKind[] DialogParameterKinds()
        { return new[] { ValueKind.Number, ValueKind.Number, ValueKind.Number, ValueKind.Number }; }

        private void MergeReturn(FunctionInfo info, ValueKind? kind, bool implicitZero = false)
        {
            if (!kind.HasValue) return;
            if (IsClosureKind(info.ReturnKind) && IsClosureKind(kind))
            {
                ValueKind merged = UnionClosures(info.ReturnKind.Value, kind.Value);
                if (merged != info.ReturnKind.Value) { info.ReturnKind = merged; inferenceChanged = true; }
                return;
            }
            if (info.ReturnKind.HasValue && info.ReturnKind.Value != kind.Value)
                throw new CompilerException("Native: inconsistent return types in '" +
                    info.Definition.NativeName + "': inferred " + info.ReturnKind.Value +
                    ", encountered " + kind.Value + (implicitZero ?
                    " (implicit zero: execution may reach the end of the function)." :
                    " (explicit return)."), 0);
            if (!info.ReturnKind.HasValue)
            {
                info.ReturnKind = kind;
                inferenceChanged = true;
            }
        }

        // Conservative: a loop may terminate without returning. An if only
        // guarantees a return when both branches do. Unreachable statements
        // are still validated by the existing emitter.
        private static bool CanFallThrough(Statement statement)
        {
            if (statement is ReturnStatement) return false;
            var block = statement as BlockStatement;
            if (block != null)
            {
                foreach (Statement child in block.NativeStatements)
                    if (!CanFallThrough(child)) return false;
                return true;
            }
            var conditional = statement as IfStatement;
            if (conditional != null && conditional.NativeElse != null)
                return CanFallThrough(conditional.NativeThen) || CanFallThrough(conditional.NativeElse);
            return true;
        }

        // True if execution can reach the following statement in the same
        // block. A nested loop may still fall through even if its body exits.
        private static bool FlowFallsThrough(Statement statement)
        {
            if (statement is ReturnStatement || statement is BreakStatement || statement is ContinueStatement)
                return false;
            var block = statement as BlockStatement;
            if (block != null)
            {
                foreach (Statement child in block.NativeStatements)
                    if (!FlowFallsThrough(child)) return false;
            }
            var conditional = statement as IfStatement;
            if (conditional != null && conditional.NativeElse != null)
                return FlowFallsThrough(conditional.NativeThen) || FlowFallsThrough(conditional.NativeElse);
            return true;
        }

        // The parser's struct and enum declarations are named field tables,
        // not first-class values. A dot cannot occur in a variable identifier.
        // The trailing dot denotes an existing (possibly empty) structure.
        private static string StructureKey(string name) { return name + "."; }
        private static string FieldKey(string name, string field) { return StructureKey(name) + field; }

        private static CompilerException StructureError(string message)
        {
            return new CompilerException("Native: " + message, 0);
        }

        private void InferStatement(Statement statement, Dictionary<string, ValueKind?> locals, FunctionInfo function)
        {
            var block = statement as BlockStatement;
            if (block != null)
            {
                foreach (Statement child in block.NativeStatements)
                {
                    InferStatement(child, locals, function);
                    if (!FlowFallsThrough(child)) break;
                }
                return;
            }
            var structure = statement as StructAssigmentStatement;
            if (structure != null)
            {
                if (function != null) throw StructureError("structure declarations inside functions are not supported.");
                string marker = StructureKey(structure.NativeName);
                if (locals.ContainsKey(marker)) throw StructureError("duplicate structure '" + structure.NativeName + "'.");
                // Evaluate all initializers before publishing any fields, like Structures.SetStructure.
                var initializers = new Dictionary<string, ValueKind?>(StringComparer.Ordinal);
                foreach (string field in structure.NativeFields)
                    initializers.Add(FieldKey(structure.NativeName, field), InferExpression(structure.NativeInitializers[field], locals));
                locals.Add(marker, ValueKind.Number);
                foreach (var pair in initializers) locals.Add(pair.Key, pair.Value);
                return;
            }
            var fieldAssignment = statement as StructValueAssigmentStatement;
            if (fieldAssignment != null)
            {
                if (function != null) throw StructureError("global structure access inside functions is not supported.");
                if (!locals.ContainsKey(StructureKey(fieldAssignment.NativeStructureName)))
                    throw StructureError("structure '" + fieldAssignment.NativeStructureName + "' is not definitely declared.");
                string key = FieldKey(fieldAssignment.NativeStructureName, fieldAssignment.NativeFieldName);
                ValueKind? next = InferExpression(fieldAssignment.NativeExpression, locals);
                ValueKind? previous;
                if (!SizedTypes.AllowsTypeChange(fieldAssignment.NativeExpression) &&
                    locals.TryGetValue(key, out previous) && previous.HasValue && IsProtectedKind(previous.Value))
                    next = previous;
                locals[key] = next;
                return;
            }
            var assignment = statement as AssigmentStatement;
            if (assignment != null)
            {
                if (staticLambdaNames.Contains(assignment.NativeVariable))
                    throw new CompilerException("Native: static lambda '" + assignment.NativeVariable + "' cannot be reassigned.", 0);
                ValueKind? next = InferLambdaBinding(assignment, locals);
                if (next == ValueKind.uint64)
                    TrackPointer(assignment.NativeVariable, assignment.NativeExpression, locals, false);
                ValueKind? previous;
                if (!SizedTypes.AllowsTypeChange(assignment.NativeExpression) &&
                    locals.TryGetValue(assignment.NativeVariable, out previous) && previous.HasValue && IsProtectedKind(previous.Value))
                    next = previous;
                locals[assignment.NativeVariable] = next;
                return;
            }
            var arraySet = statement as ArrayAssigmentStatement;
            if (arraySet != null)
            {
                InferExpression(arraySet.NativeIndex, locals);
                InferExpression(arraySet.NativeExpression, locals);
                return;
            }
            var returned = statement as ReturnStatement;
            if (returned != null)
            {
                if (function == null) throw new CompilerException("Native: return outside a function.", 0);
                ValueKind? returnedKind = InferExpression(returned.NativeExpression, locals);
                if (returnedKind == ValueKind.RuntimeNumeric)
                    throw new CompilerException("Native: explicitly convert runtime numeric function results.", 0);
                if (returnedKind == ValueKind.uint64)
                    TrackPointer(function.Definition.NativeName, returned.NativeExpression, locals, true);
                MergeReturn(function, returnedKind);
                return;
            }
            var call = statement as FunctionalStatement;
            if (call != null) { InferExpression(call.NativeFunction, locals); return; }
            var write = statement as WriteStatement;
            if (write != null) { InferExpression(write.NativeExpression, locals); return; }
            var line = statement as WriteLineStatement;
            if (line != null) { InferExpression(line.NativeExpression, locals); return; }
            var conditional = statement as IfStatement;
            if (conditional != null)
            {
                InferExpression(conditional.NativeCondition, locals);
                var left = CopyKinds(locals);
                var right = CopyKinds(locals);
                InferStatement(conditional.NativeThen, left, function);
                if (conditional.NativeElse != null) InferStatement(conditional.NativeElse, right, function);
                bool leftLive = FlowFallsThrough(conditional.NativeThen);
                bool rightLive = conditional.NativeElse == null || FlowFallsThrough(conditional.NativeElse);
                locals.Clear();
                if (leftLive != rightLive)
                {
                    foreach (var pair in leftLive ? left : right) locals.Add(pair.Key, pair.Value);
                }
                else if (leftLive)
                {
                    foreach (var pair in left)
                    {
                        ValueKind? other;
                        if (right.TryGetValue(pair.Key, out other))
                            locals.Add(pair.Key, pair.Value == other ? pair.Value :
                                IsClosureKind(pair.Value) && IsClosureKind(other) ?
                                    (ValueKind?)UnionClosures(pair.Value.Value, other.Value) :
                                pair.Value.HasValue && other.HasValue && IsRuntimeNumericKind(pair.Value.Value) && IsRuntimeNumericKind(other.Value)
                                    ? (ValueKind?)ValueKind.RuntimeNumeric : null);
                    }
                }
                return;
            }
            var whileLoop = statement as WhileStatement;
            if (whileLoop != null)
            {
                InferExpression(whileLoop.NativeCondition, locals);
                InferStatement(whileLoop.NativeBody, CopyKinds(locals), function);
                return;
            }
            var doLoop = statement as DoWhileStatement;
            if (doLoop != null)
            {
                InferStatement(doLoop.NativeBody, CopyKinds(locals), function);
                InferExpression(doLoop.NativeCondition, locals);
                return;
            }
            var forLoop = statement as ForStatement;
            if (forLoop != null)
            {
                InferStatement(forLoop.NativeInitialization, locals, function);
                InferExpression(forLoop.NativeCondition, locals);
                InferStatement(forLoop.NativeBody, CopyKinds(locals), function);
                InferStatement(forLoop.NativeIncrement, CopyKinds(locals), function);
                return;
            }
            if (statement is BreakStatement || statement is ContinueStatement) return;
            if (statement is FunctionDefineStatement)
                throw new CompilerException("Native: functions must be declared at top level.", 0);
            throw Unsupported(statement);
        }

        private ValueKind? InferExpression(Expression expression, Dictionary<string, ValueKind?> locals)
        {
            var lambda = expression as LambdaExpression;
            if (lambda != null) return DescribeLambda(lambda, locals, true);
            var explicitInteger = expression as ExplicitTypeExpression;
            if (explicitInteger != null)
            {
                ValueKind target = ExplicitKind(explicitInteger.TypeName);
                if (!explicitInteger.NativeHasLiteral) InferExpression(explicitInteger.NativeOperand, locals);
                return target;
            }
            var ternary = expression as TernaryExpression;
            if (ternary != null)
            {
                ValueKind? conditionKind = InferExpression(ternary.Condition, locals);
                if (conditionKind.HasValue && !IsNumericKind(conditionKind.Value) &&
                    !IsSizedNumeric(conditionKind.Value) && conditionKind.Value != ValueKind.RuntimeNumeric)
                    throw new CompilerException("Native: ternary condition must be numeric.", 0);
                ValueKind? whenTrue = InferExpression(ternary.WhenTrue, locals);
                ValueKind? whenFalse = InferExpression(ternary.WhenFalse, locals);
                if (whenTrue == ValueKind.RuntimeNumeric || whenFalse == ValueKind.RuntimeNumeric)
                    throw new CompilerException("Native: explicitly convert runtime-typed ternary results.", 0);
                if (IsClosureKind(whenTrue) && IsClosureKind(whenFalse))
                    return UnionClosures(whenTrue.Value, whenFalse.Value);
                if (whenTrue.HasValue && whenFalse.HasValue && whenTrue.Value != whenFalse.Value)
                    throw new CompilerException("Native: ternary results must have the same type (" +
                        whenTrue.Value + " versus " + whenFalse.Value + "). Use explicit conversions.", 0);
                // A known branch can seed recursive return-type inference.
                // Every pass rechecks the other branch once it is known.
                return whenTrue ?? whenFalse;
            }
            var literal = expression as ValueExpression;
            if (literal != null)
            {
                if (literal.NativeValue is DoubleValue) return ValueKind.Number;
                if (literal.NativeValue is StringValue) return ValueKind.String;
                if (literal.NativeValue is NullValue) return ValueKind.Null;
                throw new CompilerException("Native: unsupported literal type " +
                    (literal.NativeValue == null ? "null reference" : literal.NativeValue.GetType().Name) + ".", 0);
            }
            var comprehension = expression as ArrayComprehensionExpression;
            if (comprehension != null)
            {
                ValueKind? initial = InferExpression(comprehension.Initial, locals);
                if (initial.HasValue && !IsComprehensionCounter(initial.Value))
                    throw new CompilerException("Native: array comprehension requires a numeric loop variable.", 0);
                var inner = CopyKinds(locals);
                inner[comprehension.Variable] = initial;
                bool addedCounter = comprehensionCounters.Add(comprehension.Variable);
                try
                {
                    ValueKind? test = InferExpression(comprehension.Condition, inner);
                    if (test.HasValue && !IsNumericKind(test.Value) && !IsSizedNumeric(test.Value) && test.Value != ValueKind.RuntimeNumeric)
                        throw new CompilerException("Native: array comprehension condition must be numeric.", 0);
                    ValueKind? update = InferExpression(comprehension.Increment.NativeExpression, inner);
                    if (initial.HasValue && update.HasValue)
                        ValidateComprehensionUpdate(initial.Value, update.Value, comprehension.Increment.NativeExpression);
                    ValueKind? selected = InferExpression(comprehension.Selector, inner);
                    return selected.HasValue ? (ValueKind?)ComprehensionArrayKind(selected.Value) : null;
                }
                finally { if (addedCounter) comprehensionCounters.Remove(comprehension.Variable); }
            }
            var field = expression as StructureExpression;
            if (field != null)
            {
                string key = FieldKey(field.NativeStructureName, field.NativeFieldName);
                ValueKind? kind;
                if (!locals.TryGetValue(key, out kind))
                    throw StructureError("field '" + key + "' is not definitely assigned (global structures cannot be accessed inside functions yet).");
                return kind;
            }
            var variable = expression as VariableExpression;
            if (variable != null)
            {
                ValueKind? kind;
                if (!locals.TryGetValue(variable.NativeName, out kind))
                {
                    if (InferCallable(variable.NativeName, locals, out kind)) return kind;
                    FunctionDefineStatement reference;
                    if (functions.TryGetValue(variable.NativeName, out reference))
                        return NamedFunctionClosure(reference, true);
                    throw new CompilerException("Native: variable '" + variable.NativeName + "' is not definitely assigned.", 0);
                }
                return kind;
            }
            var index = expression as ArrayAccesExpression;
            if (index != null)
            {
                InferExpression(index.NativeIndex, locals);
                ValueKind? kind;
                if (!locals.TryGetValue(index.NativeVariable, out kind))
                    throw new CompilerException("Native: variable '" + index.NativeVariable + "' is not definitely assigned.", 0);
                if (!kind.HasValue) return null;
                if (IsTypedArray(kind.Value)) return IndexedKind(kind.Value, 1);
                return kind == ValueKind.String ? ValueKind.uint8 :
                    kind == ValueKind.StringArray ? ValueKind.String : ValueKind.Number;
            }
            var binary = expression as BinaryExpression;
            if (binary != null)
            {
                ValueKind? left = InferExpression(binary.NativeLeft, locals);
                ValueKind? right = InferExpression(binary.NativeRight, locals);
                if (CpuPointerMath(binary, locals, inferringFunction)) return ValueKind.uint64;
                if (IsClosureKind(left) || IsClosureKind(right))
                    throw ClosureError("a callable is not a numeric or string operand.");
                if (binary.NativeOperator == "+" && (left == ValueKind.String || right == ValueKind.String)) return ValueKind.String;
                if (left == ValueKind.RuntimeNumeric || right == ValueKind.RuntimeNumeric) return ValueKind.RuntimeNumeric;
                if (left.HasValue && right.HasValue && IsBitwiseOperator(binary.NativeOperator))
                    return BitwiseKind(binary.NativeOperator, left.Value, right.Value);
                if (left.HasValue && right.HasValue)
                    return IsSizedFloat(left.Value) || IsSizedFloat(right.Value) ? PromoteFloat(left.Value, right.Value) :
                        IsSizedInteger(left.Value) || IsSizedInteger(right.Value) ? PromoteSized(left.Value, right.Value) : ValueKind.Number;
                return null;
            }
            var comparison = expression as ConditionalExpression;
            if (comparison != null)
            {
                ValueKind? left = InferExpression(comparison.NativeLeft, locals);
                ValueKind? right = InferExpression(comparison.NativeRight, locals);
                if (IsClosureKind(left) || IsClosureKind(right))
                    throw ClosureError("a callable is not a comparison operand.");
                if (!left.HasValue || !right.HasValue) return null;
                if (left == ValueKind.RuntimeNumeric || right == ValueKind.RuntimeNumeric) return ValueKind.uint1;
                return IsSizedNumeric(left.Value) || IsSizedNumeric(right.Value) ? ValueKind.uint1 : ValueKind.Number;
            }
            var unary = expression as UnaryExpression;
            if (unary != null)
            {
                ValueKind? operand = InferExpression(unary.NativeOperand, locals);
                if (IsClosureKind(operand)) throw ClosureError("a callable is not a numeric operand.");
                if (!operand.HasValue) return null;
                if (operand == ValueKind.RuntimeNumeric) return unary.NativeOperator == '!' ? ValueKind.uint1 : ValueKind.RuntimeNumeric;
                if (unary.NativeOperator == '~') return BitwiseNotKind(operand.Value);
                return IsSizedNumeric(operand.Value) ? (unary.NativeOperator == '!' ? ValueKind.uint1 : operand.Value) : ValueKind.Number;
            }
            var call = expression as FunctionalExpression;
            if (call != null)
            {
                ValueKind? callable;
                if (InferCallable(call.NativeName, locals, out callable))
                    return InferClosureCall(call, callable, locals);
                var bitwiseCall = BitwiseBuiltinExpression(call);
                if (bitwiseCall != null) return InferExpression(bitwiseCall, locals);
                var args = call.NativeArguments;
                if (call.NativeName == "sizeof" && !functions.ContainsKey("sizeof"))
                    return InferSizeOf(call, locals);
                var types = new ValueKind[args.Count];
                bool known = true;
                for (int i = 0; i < args.Count; i++)
                {
                    ValueKind? arg = InferExpression(args[i], locals);
                    if (arg.HasValue) types[i] = arg.Value;
                    else known = false;
                }
                if (CpuIntrinsic(call.NativeName)) return InferCpu(call, locals);
                if (IsRawStructureIntrinsic(call.NativeName))
                    return ResolveRawStructureCall(call).Result;
                if (IsArrayMemoryIntrinsic(call.NativeName))
                    return ArrayMemoryKind(call.NativeName, args, known && types.Length != 0 ? (ValueKind?)types[0] : null);
                if (IsThreadIntrinsic(call.NativeName))
                    return InferThreadIntrinsic(call);
                if (IsSyncIntrinsic(call.NativeName))
                {
                    syncApiUsed = true;
                    return SyncResultKind(call.NativeName, args.Count);
                }
                if (NetAsyncOperation(call.NativeName) >= 0)
                {
                    netAsyncUsed = tcpApiUsed = true;
                    int asyncOp = NetAsyncOperation(call.NativeName);
                    if ((asyncOp >= 38 && asyncOp <= 46) || asyncOp == 48 || asyncOp == 49) tlsUsed = true;
                    return NetAsyncResultKind(call.NativeName, args.Count);
                }
                if (TlsOperation(call.NativeName) >= 0)
                {
                    tlsUsed = tcpApiUsed = true;
                    return TlsResultKind(call.NativeName, args.Count);
                }
                if (IsHttpsIntrinsic(call.NativeName))
                {
                    httpsUsed = true;
                    return HttpsResultKind(call.NativeName, args.Count);
                }
                if (inferringFunction != null && WorkerMemoryOperation(call.NativeName) >= 0)
                    inferringFunction.WorkerMemory = true;
                if (inferringFunction != null && IsWorkerNetworkCall(call.NativeName))
                    inferringFunction.Network = true;
                if (IsMulticastIntrinsic(call.NativeName))
                {
                    tcpApiUsed = true;
                    return MulticastResultKind(call.NativeName, args.Count);
                }
                if (IsIpv6Intrinsic(call.NativeName))
                {
                    tcpApiUsed = true;
                    if (call.NativeName == "ipv6Endpoint" || call.NativeName == "ipv6Text") ipv6TextUsed = true;
                    if (call.NativeName == "netResolve6") ipv6ResolveUsed = true;
                    if (call.NativeName == "udpSendTo6" || call.NativeName == "udpReceiveFrom6") udpApiUsed = true;
                    return Ipv6ResultKind(call.NativeName, args.Count);
                }
                if (IsUdpIntrinsic(call.NativeName))
                {
                    tcpApiUsed = udpApiUsed = true;
                    if (call.NativeName == "udpPoll" || call.NativeName == "udpPollMany" || call.NativeName == "netPollMany") tcpPollUsed = true;
                    return UdpResultKind(call.NativeName, args.Count);
                }
                if (IsTcpIntrinsic(call.NativeName))
                {
                    if (call.NativeName != "ipv4") tcpApiUsed = true;
                    if (call.NativeName == "tcpPoll" || call.NativeName == "tcpPollMany") tcpPollUsed = true;
                    if (call.NativeName == "tcpResolve4" || call.NativeName == "tcpResolveAll4") tcpResolveUsed = true;
                    return TcpResultKind(call.NativeName, args.Count);
                }
                if (IsClockIntrinsic(call.NativeName))
                {
                    if (args.Count != 0) throw BuiltinArity(call.NativeName, 0);
                    clockApiUsed = true;
                    return ValueKind.uint64;
                }
                if (gcOps.Contains(call.NativeName))
                {
                    gcControlUsed = true;
                    return GcControlKind(call.NativeName, args.Count);
                }
                if (sharedOps.ContainsKey(call.NativeName))
                {
                    sharedUsed = true;
                    return SharedResult(call.NativeName, args.Count);
                }
                if (IsMachineIntrinsic(call.NativeName))
                    return MachineResultKind(call.NativeName, args.Count);
                FunctionDefineStatement definition;
                if (functions.TryGetValue(call.NativeName, out definition))
                {
                    if (args.Count != definition.NativeParameters.Count)
                        throw new CompilerException("Native: incorrect argument count for '" + call.NativeName + "'.", 0);
                    if (Array.IndexOf(types, ValueKind.RuntimeNumeric) >= 0)
                        throw new CompilerException("Native: explicitly convert runtime numeric function arguments.", 0);
                    return known ? GetSpecialization(definition, types,
                        inferringFunction != null && IsThreadSpecialization(inferringFunction)).ReturnKind : null;
                }
                int pathArity = PathFunction.Arity(call.NativeName);
                if (pathArity >= 0)
                {
                    if (args.Count != pathArity) throw BuiltinArity(call.NativeName, pathArity);
                    if (call.NativeName == "createDir") createDirUsed = true;
                    if (call.NativeName == "removeDir") removeDirUsed = true;
                    return ValueKind.Number;
                }
                if (call.NativeName == "parallelPair" || call.NativeName == "parallelMap")
                {
                    bool map = call.NativeName == "parallelMap";
                    if (args.Count != 3) throw BuiltinArity(call.NativeName, 3);
                    string name = ForeignSignature.CallbackName(args[0]);
                    FunctionDefineStatement worker;
                    if (!functions.TryGetValue(name, out worker) || worker.NativeParameters.Count != 1)
                        throw new CompilerException("Native parallelPair: expected a user function with one numeric parameter.", 0);
                    if (map)
                    {
                        ParallelMapMaximum(args[2]);
                        if (known && types[2] != ValueKind.Number)
                            throw new CompilerException("Native parallelMap: worker count must be a number.", 0);
                        if (known && types[1] != ValueKind.Array)
                            throw new CompilerException("Native parallelMap: input must be an array.", 0);
                        if (!parallelMapEntries.ContainsKey(name))
                            parallelMapEntries.Add(name, new X64Emitter.Label());
                    }
                    else if (known && (types[1] != ValueKind.Number || types[2] != ValueKind.Number))
                        throw new CompilerException("Native parallelPair: both inputs must be numbers.", 0);
                    if (!parallelEntries.ContainsKey(name))
                    {
                        RequireWorkerBody(worker.NativeBody);
                        parallelEntries.Add(name, new X64Emitter.Label());
                    }
                    GetSpecialization(worker, new[] { ValueKind.Number });
                    return ValueKind.Array;
                }
                ForeignSignature foreign;
                if (foreignFunctions.TryGetValue(call.NativeName, out foreign))
                {
                    if (args.Count != foreign.Parameters.Length) throw BuiltinArity(call.NativeName, foreign.Parameters.Length);
                    for (int i = 0; i < args.Count; i++)
                    {
                        if (foreign.Parameters[i] == ForeignKind.EnumCallback)
                        {
                            string name = ForeignSignature.CallbackName(args[i]);
                            FunctionDefineStatement callback;
                            if (!functions.TryGetValue(name, out callback) || callback.NativeParameters.Count != 2)
                                throw new CompilerException("Native: callback must name a user function with two arguments: '" + name + "'.", 0);
                            GetSpecialization(callback, new[] { ValueKind.Number, ValueKind.Number });
                            if (!callbackEntries.ContainsKey(name)) callbackEntries.Add(name, new X64Emitter.Label());
                        }
                        if (foreign.Parameters[i] == ForeignKind.DialogCallback)
                        {
                            string name = ForeignSignature.CallbackName(args[i]);
                            FunctionDefineStatement callback;
                            if (!functions.TryGetValue(name, out callback) || callback.NativeParameters.Count != 4)
                                throw new CompilerException("Native: dialog callback must name a user function with four arguments: '" + name + "'.", 0);
                            GetSpecialization(callback, DialogParameterKinds());
                            if (!dialogEntries.ContainsKey(name)) dialogEntries.Add(name, new X64Emitter.Label());
                        }
                        if (foreign.Parameters[i] == ForeignKind.WindowClass)
                        {
                            string name = ForeignSignature.CallbackName(args[i]);
                            FunctionDefineStatement callback;
                            if (name.Length > 100 || !functions.TryGetValue(name, out callback) || callback.NativeParameters.Count != 4)
                                throw new CompilerException("Native: windowclass must name a user function with four arguments (name <= 100 characters).", 0);
                            GetSpecialization(callback, DialogParameterKinds());
                            if (!windowEntries.ContainsKey(name)) windowEntries.Add(name, new X64Emitter.Label());
                        }
                        if (known && !AcceptsForeignArgument(foreign.Parameters[i], types[i]))
                            throw new CompilerException(
                                $"Native: extern '{call.NativeName}', " +
                                $"argument {i + 1}: " +
                                $"expected {foreign.Parameters[i]} " +
                                $"({ForeignArgumentKind(foreign.Parameters[i])}), " +
                                $"received {types[i]}.", 0);
                    }
                    return ForeignResultKind(foreign.Result);
                }
                if (IsKernel32Function(call.NativeName))
                {
                    if (!kernel32Imported)
                        throw new CompilerException("Native: import kernel32 dll before calling '" + call.NativeName + "'.", 0);
                    return ValueKind.Number;
                }
                switch (call.NativeName)
                {
                    case FunctionalExpression.ArrayLiteral:
                        if (!known) return null;
                        return LiteralKind(call);
                    case "addToArr":
                        if (args.Count != 2) throw BuiltinArity(call.NativeName, 2);
                        if (!known) return null;
                        return ArrayAppendKind(types[0]);
                    case "$textView": case "$textEncode": case "encode": case "encoding": case "textBytes": case "textLength": case "textChar":
                        return InferTextBuiltin(call.NativeName, args.Count, known && args.Count != 0 ? (ValueKind?)types[0] : null);
                    case "dims": case "shape": return ValueKind.Array;
                    case "stringToArray": return ValueKind.StringArray;
                    case "input": case "readf": case "utf16Decode": return ValueKind.String;
                    case "arrSet":
                        if (args.Count < 3 || !known) return null;
                        return IsTypedArray(ArrayStorageKind(types[0])) ? TypedAccessKind(ArrayStorageKind(types[0]), args.Count - 2, true, call.NativeName) : types[args.Count - 1];
                    case "arrGet": case "arrGetArray": case "arrGetString":
                        if (args.Count < 2 || !known) return null;
                        return IsTypedArray(ArrayStorageKind(types[0])) ? TypedAccessKind(ArrayStorageKind(types[0]), args.Count - 1, false, call.NativeName) :
                            call.NativeName == "arrGetArray" ? ValueKind.Array : call.NativeName == "arrGetString" ? ValueKind.String : ValueKind.Number;
                    case "ptrAlignDown": case "ptrAlignUp":
                        if (args.Count != 2) throw BuiltinArity(call.NativeName, 2);
                        return ValueKind.uint64;
                    case "len":
                    case "gcCollect": case "gcLiveBytes":
                    case "sin": case "cos": case "tan": case "toNum":
                    case "existsFile": case "writef": case "appendText": case "copy": case "move": case "del":
                        return ValueKind.Number;
                    default: throw new CompilerException("Native: unknown or unsupported function '" + call.NativeName + "'.", 0);
                }
            }
            throw Unsupported(expression);
        }

        private static ValueKind ForeignArgumentKind(ForeignKind kind)
        {
            if (kind.IsBuffer()) return ValueKind.Array;
            return kind.IsText() || kind == ForeignKind.EnumCallback || kind == ForeignKind.DialogCallback || kind == ForeignKind.WindowClass
                ? ValueKind.String : ValueKind.Number;
        }

        private static ValueKind ForeignResultKind(ForeignKind kind)
        {
            if (kind == ForeignKind.Aggregate) return ValueKind.uint64;
            string name = kind.SizedName();
            return name == null ? ValueKind.Number : ExplicitKind(name);
        }
        private static bool AcceptsForeignArgument(ForeignKind target, ValueKind source)
        {
            if (target == ForeignKind.Aggregate) return source == ValueKind.uint64;
            ValueKind expected = ForeignArgumentKind(target);
            return source == expected || (expected == ValueKind.Number && IsSizedNumeric(source)) ||
                (source == ValueKind.RuntimeNumeric && target.SizedName() != null) ||
                (target.IsBuffer() && IsByteArrayKind(source));
        }

        private ValueKind EmitCall(FunctionalExpression call, bool discardResult = false)
        {
            FunctionDefineStatement definition;
            ForeignSignature foreign;
            if (foreignFunctions.TryGetValue(call.NativeName, out foreign))
            {
                var arguments = call.NativeArguments;
                if (arguments.Count != foreign.Parameters.Length) throw BuiltinArity(call.NativeName, foreign.Parameters.Length);
                var originals = new int[arguments.Count];
                var slots = new int[arguments.Count];
                var sourceKinds = new ValueKind[arguments.Count];
                var aggregateCopies = new List<int>();
                var taggedArguments = new RuntimeCell[arguments.Count];
                // Evaluate every argument first (as the interpreter does), retaining
                // original references across any allocation in later arguments.
                for (int i = 0; i < arguments.Count; i++)
                {
                    ValueKind kind;
                    if (!IsStableRuntimeBoolean(arguments[i]) && TryEmitRuntimeValue(arguments[i], out taggedArguments[i]))
                    {
                        kind = ValueKind.RuntimeNumeric;
                        if (!AcceptsForeignArgument(foreign.Parameters[i], kind))
                            throw new CompilerException("Native: runtime numeric FFI arguments require a full numeric signature (e.g. uint64) or explicit conversion.", 0);
                        sourceKinds[i] = kind;
                        continue;
                    }
                    kind = EmitExpression(arguments[i]);
                    sourceKinds[i] = kind;
                    if (!AcceptsForeignArgument(foreign.Parameters[i], kind))
                        throw new CompilerException("Native: incorrect extern argument type for '" + call.NativeName + "'.", 0);
                    originals[i] = emitter.NewSlot();
                    emitter.StoreSlot(originals[i]);
                    if (foreign.Parameters[i] == ForeignKind.Aggregate)
                    {
                        // Take the by-value snapshot when this argument is evaluated,
                        // before a later argument can alter or release the input.
                        int size = foreign.ParameterAggregateSizes[i];
                        slots[i] = emitter.PrepareForeignAggregate(originals[i], size);
                        if (!ForeignSignature.IsRegisterAggregate(size)) aggregateCopies.Add(slots[i]);
                    }
                }
                int bufferIndex = -1;
                for (int i = 0; i < arguments.Count; i++)
                {
                    if (foreign.Parameters[i] == ForeignKind.Aggregate) continue;
                    if (foreign.Parameters[i] == ForeignKind.EnumCallback)
                    {
                        slots[i] = emitter.PrepareEnumCallback(callbackEntries[ForeignSignature.CallbackName(arguments[i])]);
                    }
                    else if (foreign.Parameters[i] == ForeignKind.DialogCallback)
                    {
                        slots[i] = emitter.PrepareEnumCallback(dialogEntries[ForeignSignature.CallbackName(arguments[i])]);
                    }
                    else if (foreign.Parameters[i] == ForeignKind.WindowClass)
                    {
                        string name = ForeignSignature.CallbackName(arguments[i]);
                        slots[i] = emitter.PrepareWindowClass(name, windowEntries[name], windowModule);
                    }
                    else if (foreign.Parameters[i].IsBuffer())
                    {
                        bufferIndex = i;
                        slots[i] = emitter.PrepareForeignBuffer(originals[i], foreign.Parameters[i] == ForeignKind.InOutBytes,
                            foreign.MinimumBufferLength, foreign.BufferSizeMessage, IsByteArrayKind(sourceKinds[i]));
                    }
                    else
                    {
                        if (taggedArguments[i] == null) emitter.LoadSlot(originals[i]);
                        ForeignKind parameter = foreign.Parameters[i];
                        string typedName = parameter.SizedName();
                        if (typedName != null)
                        {
                            ValueKind target = ExplicitKind(typedName);
                            string context = "extern " + foreign.Alias + " argument " + (i + 1);
                            if (taggedArguments[i] != null)
                                EmitRuntimeCases(taggedArguments[i], context, kind => ConvertTyped(kind, target, false, context));
                            else ConvertTyped(sourceKinds[i], target, false, context);
                            if (IsSizedInteger(target))
                            {
                                // A checked, sign/zero-extended integer ABI word already lives in XMM0.
                                slots[i] = emitter.NewSlot(); emitter.StoreSlot(slots[i]);
                            }
                            else slots[i] = emitter.PrepareForeignArgument(parameter == ForeignKind.TypedFloat32 ? ForeignKind.F32 : ForeignKind.F64);
                        }
                        else
                        {
                            if (IsSizedInteger(sourceKinds[i]))
                                emitter.SizedIntegerToDouble(UnsignedInteger(sourceKinds[i]), false, "extern " + foreign.Alias);
                            if (parameter.IsText()) emitter.TextToRawUtf8();
                            slots[i] = emitter.PrepareForeignArgument(parameter, foreign.IsGdiHandleArgument(i));
                        }
                    }
                }
                if (foreign.IsWindowText) emitter.CheckWideBufferCapacity(originals[1], slots[2]);
                int dialogBuffer = -1;
                if (foreign.IsFileDialog)
                {
                    dialogBuffer = slots[0];
                    slots[0] = emitter.PrepareFileDialog(originals[0], dialogBuffer, foreign.FileDialogFlags);
                }
                // DispatchMessage returns an opaque LRESULT which need not fit a STL number.
                // When called as a statement, keep the call and buffer copy-back, but discard LRESULT.
                bool discardMessageResult = discardResult &&
                    string.Equals(foreign.Library, "user32.dll", StringComparison.OrdinalIgnoreCase) &&
                    (foreign.Export == "DispatchMessageW" || foreign.Export == "DispatchMessageA");
                int aggregateResult = foreign.Result == ForeignKind.Aggregate ?
                    emitter.PrepareForeignAggregateResult(foreign.ResultAggregateSize) : -1;
                emitter.ForeignCall(foreign, slots, discardMessageResult, aggregateResult);
                if (aggregateCopies.Count != 0)
                {
                    int returnValue = emitter.NewSlot(); emitter.StoreSlot(returnValue);
                    foreach (int copy in aggregateCopies) emitter.ReleaseForeignAggregate(copy);
                    emitter.LoadSlot(returnValue);
                }
                if (aggregateResult >= 0 && discardResult)
                {
                    emitter.LoadSlot(aggregateResult);
                    emitter.MachineFree(); // discarded returned record must not leak
                }
                if (dialogBuffer >= 0) slots[0] = dialogBuffer;
                if (bufferIndex >= 0)
                {
                    int result = emitter.NewSlot(); emitter.StoreSlot(result);
                    emitter.CopyForeignBufferBack(originals[bufferIndex], slots[bufferIndex],
                        IsByteArrayKind(sourceKinds[bufferIndex]));
                    emitter.LoadSlot(result);
                }
                return ForeignResultKind(foreign.Result);
            }
            ValueKind callable;
            if (EmittedCallable(call.NativeName, out callable)) return EmitClosureCall(call, callable);
            if (!functions.TryGetValue(call.NativeName, out definition))
                return EmitBuiltin(call, discardResult);
            var args = call.NativeArguments;
            if (args.Count != definition.NativeParameters.Count)
                throw new CompilerException("Native: incorrect argument count for '" + call.NativeName + "'.", 0);
            // Reserve contiguous argument slots before nested expressions.
            int first = -1;
            for (int i = 0; i < args.Count; i++)
            {
                int slot = emitter.NewSlot();
                if (i == 0) first = slot;
            }
            var types = new ValueKind[args.Count];
            for (int i = 0; i < args.Count; i++)
            {
                types[i] = EmitExpression(args[i]);
                emitter.StoreSlot(first + i * 8);
            }
            FunctionInfo info;
            if (!specializations.TryGetValue(Signature(call.NativeName, types, emittingThread), out info) || !info.ReturnKind.HasValue)
                throw new CompilerException("Native: unresolved function specialization for '" + call.NativeName + "'.", 0);
            emitter.Call(info.Entry, first);
            return info.ReturnKind.Value;
        }

        // These intrinsics have no interpreter fallback. Their integer payloads
        // are exact ABI words and never converted to binary64 addresses.
        // Recognize only documented memory access names, not arbitrary prefixes.
        private static bool TryMemoryAccess(string name, out bool store, out ValueKind kind, out bool bigEndian)
        {
            store = name.StartsWith("memStore", StringComparison.Ordinal);
            kind = ValueKind.Number;
            bigEndian = false;
            if (!store && !name.StartsWith("memLoad", StringComparison.Ordinal)) return false;
            string suffix = name.Substring(store ? 8 : 7);
            if (suffix.EndsWith("BE", StringComparison.Ordinal))
            {
                bigEndian = true;
                suffix = suffix.Substring(0, suffix.Length - 2);
            }
            bool signed = suffix.StartsWith("I", StringComparison.Ordinal);
            if (signed) suffix = suffix.Substring(1);
            if (suffix != "8" && suffix != "16" && suffix != "32" && suffix != "64") return false;
            if (bigEndian && suffix == "8") return false;
            kind = IntegerKind((signed ? "int" : "uint") + suffix);
            return true;
        }

        // A raw layout is immutable metadata derived from the explicitly typed
        // field declarations of an existing top-level STL struct. The ordinary
        // struct's values and later retyping remain separate from raw memory.
        private const int MaxRawBytes = 64 * 1024 * 1024;
        private const int MaxRawDepth = 64;
        private sealed class RawField
        {
            internal ValueKind Kind;
            internal RawLayout Nested;
            internal int Offset, Size, Stride, Count = 1;
        }

        private sealed class RawLayout
        {
            internal int Size, Alignment, Depth = 1;
            internal readonly Dictionary<string, RawField> Fields =
                new Dictionary<string, RawField>(StringComparer.Ordinal);
        }

        private readonly Dictionary<string, RawLayout> rawLayouts =
            new Dictionary<string, RawLayout>(StringComparer.Ordinal);
        private readonly Dictionary<string, FunctionalExpression> rawDeclarations =
            new Dictionary<string, FunctionalExpression>(StringComparer.Ordinal);
        private readonly HashSet<string> rawResolving = new HashSet<string>(StringComparer.Ordinal);

        private static int RawFieldSize(ValueKind kind)
        {
            int bits = IsSizedInteger(kind) ? IntegerBits(kind) : FloatBits(kind);
            return Math.Max(1, bits / 8); // uint1 occupies one independent byte
        }

        private static int AlignRaw(int value, int alignment)
        {
            return checked((value + alignment - 1) & ~(alignment - 1));
        }

        private static bool IsRawDeclaration(string name)
        { return name == "rawStruct" || name == "rawUnion"; }

        private static FunctionalExpression RawDeclaration(Statement child)
        {
            var statement = child as FunctionalStatement;
            var call = statement == null ? null : statement.NativeFunction as FunctionalExpression;
            return call != null && IsRawDeclaration(call.NativeName) ? call : null;
        }

        private static bool RawScalar(string name, out ValueKind kind)
        {
            return Enum.TryParse<ValueKind>(name, out kind) &&
                IsSizedNumeric(kind) && kind.ToString() == name;
        }

        private static bool RawIdentifier(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 128) return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!(c == '_' || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (i > 0 && c >= '0' && c <= '9'))) return false;
            }
            return true;
        }

        private static int RawLiteralInt(Expression expression, int min, int max, string context)
        {
            var literal = expression as ValueExpression;
            var number = literal == null ? null : literal.NativeValue as DoubleValue;
            if (number == null) throw StructureError(context + " must be an untyped integer literal.");
            double value = number.ToDouble();
            if (double.IsNaN(value) || value < min || value > max || value != Math.Truncate(value))
                throw StructureError(context + " is out of range.");
            return (int)value;
        }

        private static void AddRawField(RawLayout layout, string name, RawField field,
            int naturalAlignment, int packing, bool union, ref int cursor)
        {
            int alignment = Math.Min(naturalAlignment, packing);
            long bytes = (long)field.Stride * field.Count;
            if (bytes <= 0 || bytes > MaxRawBytes)
                throw StructureError("raw field exceeds 64 MiB.");
            field.Size = (int)bytes;
            field.Offset = union ? 0 : AlignRaw(cursor, alignment);
            long end = (long)field.Offset + field.Size;
            if (end > MaxRawBytes) throw StructureError("raw layout exceeds 64 MiB.");
            cursor = Math.Max(cursor, (int)end);
            layout.Alignment = Math.Max(layout.Alignment, alignment);
            if (layout.Fields.ContainsKey(name))
                throw StructureError("duplicate raw field '" + name + "'.");
            layout.Fields.Add(name, field);
        }

        private void CollectRawStructureLayouts(BlockStatement root)
        {
            var ordinaryNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (Statement child in root.NativeStatements)
            {
                var structure = child as StructAssigmentStatement;
                if (structure == null) continue;
                ordinaryNames.Add(structure.NativeName);
                if (structure.NativeFields.Count == 0) continue;
                var layout = new RawLayout { Alignment = 1 };
                int cursor = 0;
                bool eligible = true;
                foreach (string field in structure.NativeFields)
                {
                    var typed = structure.NativeInitializers[field] as ExplicitTypeExpression;
                    if (typed == null) { eligible = false; break; }
                    ValueKind kind = ExplicitKind(typed.TypeName);
                    int size = RawFieldSize(kind);
                    AddRawField(layout, field, new RawField { Kind = kind, Stride = size },
                        size, 8, false, ref cursor);
                }
                if (!eligible) continue;
                layout.Size = AlignRaw(cursor, layout.Alignment);
                if (rawLayouts.ContainsKey(structure.NativeName))
                    throw StructureError("duplicate raw structure '" + structure.NativeName + "'.");
                rawLayouts.Add(structure.NativeName, layout);
            }
            foreach (Statement child in root.NativeStatements)
            {
                var call = RawDeclaration(child);
                if (call == null) continue;
                var args = call.NativeArguments;
                if (args.Count < 5 || (args.Count - 2) % 3 != 0)
                    throw StructureError(call.NativeName + " expects name, packing and field/type/count triples.");
                string name = RawName(args[0], "raw layout name");
                ValueKind unused;
                if (!RawIdentifier(name) || RawScalar(name, out unused) ||
                    ordinaryNames.Contains(name) || rawDeclarations.ContainsKey(name))
                    throw StructureError("invalid, reserved or duplicate raw layout name '" + name + "'.");
                rawDeclarations.Add(name, call);
            }
            foreach (string name in rawDeclarations.Keys) ResolveRawLayout(name);
        }

        private RawLayout ResolveRawLayout(string name)
        {
            RawLayout layout;
            if (rawLayouts.TryGetValue(name, out layout)) return layout;
            FunctionalExpression declaration;
            if (!rawDeclarations.TryGetValue(name, out declaration))
                throw StructureError("raw layout '" + name + "' requires a rawStruct/rawUnion declaration or a nonempty top-level struct with explicitly typed numeric fields.");
            if (rawResolving.Count >= MaxRawDepth || !rawResolving.Add(name))
                throw StructureError("cyclic or excessively deep raw layout '" + name + "'.");
            try
            {
                var args = declaration.NativeArguments;
                int packing = RawLiteralInt(args[1], 0, 8, "raw packing");
                if (packing == 0) packing = 8;
                if (packing != 1 && packing != 2 && packing != 4 && packing != 8)
                    throw StructureError("raw packing must be 0, 1, 2, 4 or 8.");
                layout = new RawLayout { Alignment = 1 };
                int cursor = 0;
                for (int i = 2; i < args.Count; i += 3)
                {
                    string fieldName = RawName(args[i], "raw field name");
                    string type = RawName(args[i + 1], "raw field type");
                    if (!RawIdentifier(fieldName)) throw StructureError("invalid raw field name '" + fieldName + "'.");
                    var field = new RawField { Count = RawLiteralInt(args[i + 2], 1, MaxRawBytes, "raw field count") };
                    int alignment;
                    if (RawScalar(type, out field.Kind))
                        alignment = field.Stride = RawFieldSize(field.Kind);
                    else
                    {
                        field.Nested = ResolveRawLayout(type);
                        if (field.Nested.Depth >= MaxRawDepth)
                            throw StructureError("raw layout exceeds maximum nesting depth (64).");
                        layout.Depth = Math.Max(layout.Depth, field.Nested.Depth + 1);
                        field.Stride = field.Nested.Size;
                        alignment = field.Nested.Alignment;
                    }
                    AddRawField(layout, fieldName, field, alignment, packing,
                        declaration.NativeName == "rawUnion", ref cursor);
                }
                layout.Size = AlignRaw(cursor, layout.Alignment);
                rawLayouts.Add(name, layout);
                return layout;
            }
            finally { rawResolving.Remove(name); }
        }

        private void ResolveForeignAggregates()
        {
            foreach (ForeignSignature signature in foreignOrder)
            {
                if (!signature.HasAggregates) continue;
                if (signature.Result == ForeignKind.Aggregate)
                    signature.ResultAggregateSize = ResolveRawLayout(signature.ResultAggregateName).Size;
                signature.ParameterAggregateSizes = new int[signature.Parameters.Length];
                for (int i = 0; i < signature.Parameters.Length; i++)
                    if (signature.Parameters[i] == ForeignKind.Aggregate)
                        signature.ParameterAggregateSizes[i] = ResolveRawLayout(signature.ParameterAggregateNames[i]).Size;
                if (signature.HasHiddenAggregateResult && signature.Parameters.Length >= 12)
                    throw StructureError("extern '" + signature.Alias + "' has more than 12 ABI arguments including the hidden return pointer.");
            }
        }

        // Literal dotted paths can select nested fields and constant indices.
        // Return a copy: the original layout metadata must remain immutable.
        private static RawField ResolveRawField(RawLayout layout, string path)
        {
            int offset = 0;
            string[] segments = path.Split('.');
            if (segments.Length > MaxRawDepth) throw StructureError("raw field path is too deep.");
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                int bracket = segment.IndexOf('[');
                string name = bracket < 0 ? segment : segment.Substring(0, bracket);
                RawField field;
                if (layout == null || !layout.Fields.TryGetValue(name, out field))
                    throw StructureError("unknown raw field '" + path + "'.");
                offset += field.Offset;
                int count = field.Count;
                if (bracket >= 0)
                {
                    int index;
                    if (!segment.EndsWith("]", StringComparison.Ordinal) ||
                        !int.TryParse(segment.Substring(bracket + 1, segment.Length - bracket - 2),
                            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out index) ||
                        index < 0 || index >= field.Count)
                        throw StructureError("invalid raw field index in '" + path + "'.");
                    offset += index * field.Stride;
                    count = 1;
                }
                if (i == segments.Length - 1)
                    return new RawField { Kind = field.Kind, Nested = field.Nested, Offset = offset,
                        Count = count, Stride = field.Stride, Size = count * field.Stride };
                if (count != 1 || field.Nested == null)
                    throw StructureError("raw field path requires a single nested structure in '" + path + "'.");
                layout = field.Nested;
            }
            throw StructureError("invalid raw field path.");
        }

        private sealed class RawStructureCall
        {
            internal RawLayout Layout;
            internal RawField Field;
            internal bool Element, Read, Write, Bits;
            internal int BitOffset, BitWidth;
            internal ValueKind Result = ValueKind.uint64;
        }

        private static bool IsRawStructureIntrinsic(string name)
        {
            switch (name)
            {
                case "rawStruct": case "rawUnion":
                case "structSize": case "structAlign": case "structOffset": case "structFieldSize":
                case "structFieldCount": case "structFieldStride":
                case "structAlloc": case "structAt": case "structCheckedAt": case "structCheck": case "structAddr":
                case "structRead": case "structWrite": case "structBitsRead": case "structBitsWrite":
                case "structElemAddr": case "structElemRead": case "structElemWrite": return true;
                default: return false;
            }
        }

        private static string RawName(Expression expression, string context)
        {
            var literal = expression as ValueExpression;
            var value = literal == null ? null : literal.NativeValue as StringValue;
            if (value == null)
                throw StructureError(context + " must be a quoted literal.");
            return value.ToString();
        }

        private RawStructureCall ResolveRawStructureCall(FunctionalExpression call)
        {
            string name = call.NativeName;
            if (IsRawDeclaration(name))
                throw StructureError(name + " must be a standalone top-level declaration.");
            var args = call.NativeArguments;
            bool query = name == "structSize" || name == "structAlign" ||
                name == "structOffset" || name == "structFieldSize" ||
                name == "structFieldCount" || name == "structFieldStride";
            bool allocation = name == "structAlloc";
            bool element = name.StartsWith("structElem", StringComparison.Ordinal);
            bool bits = name == "structBitsRead" || name == "structBitsWrite";
            bool read = name == "structRead" || name == "structElemRead" || name == "structBitsRead";
            bool write = name == "structWrite" || name == "structElemWrite" || name == "structBitsWrite";
            int expected = name == "structSize" || name == "structAlign" ? 1 :
                query || allocation || name == "structCheck" ? 2 : 3 + (element ? 1 : 0) + (bits ? 2 : 0) + (write ? 1 : 0);
            if (args.Count != expected) throw BuiltinArity(name, expected);

            string schema = RawName(args[query || allocation ? 0 : 1], name + " structure name");
            var result = new RawStructureCall { Layout = ResolveRawLayout(schema),
                Element = element, Read = read, Write = write, Bits = bits };
            if (!allocation && name != "structSize" && name != "structAlign" && name != "structAt" && name != "structCheckedAt" && name != "structCheck")
            {
                string field = RawName(args[query ? 1 : 2], name + " field name");
                result.Field = ResolveRawField(result.Layout, field);
                if (read || write)
                {
                    if (result.Field.Nested != null || (!element && result.Field.Count != 1))
                        throw StructureError(name + " requires a scalar field or scalar array element.");
                    result.Result = result.Field.Kind;
                    if (bits)
                    {
                        ValueKind kind = result.Field.Kind;
                        if (kind != ValueKind.uint8 && kind != ValueKind.uint16 &&
                            kind != ValueKind.uint32 && kind != ValueKind.uint64)
                            throw StructureError(name + " requires uint8, uint16, uint32 or uint64 storage.");
                        int storage = IntegerBits(kind);
                        result.BitOffset = RawLiteralInt(args[3], 0, storage - 1, "bit offset");
                        result.BitWidth = RawLiteralInt(args[4], 1, storage - result.BitOffset, "bit width");
                        result.Result = ValueKind.uint64;
                    }
                }
            }
            return result;
        }

        private ValueKind EmitRawStructureIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            RawStructureCall info = ResolveRawStructureCall(call);
            if (name == "structSize") emitter.LoadInteger((ulong)info.Layout.Size);
            else if (name == "structAlign") emitter.LoadInteger((ulong)info.Layout.Alignment);
            else if (name == "structOffset") emitter.LoadInteger((ulong)info.Field.Offset);
            else if (name == "structFieldSize") emitter.LoadInteger((ulong)info.Field.Size);
            else if (name == "structFieldCount") emitter.LoadInteger((ulong)info.Field.Count);
            else if (name == "structFieldStride") emitter.LoadInteger((ulong)info.Field.Stride);
            else if (name == "structAlloc")
            {
                MachineArgument(args[1], ValueKind.uint64, name);
                emitter.RawStructureAlloc(info.Layout.Size);
            }
            else
            {
                MachineArgument(args[0], ValueKind.uint64, name);
                int address = emitter.NewSlot(); emitter.StoreSlot(address);
                if (info.Bits)
                {
                    int value = -1;
                    if (info.Write)
                    {
                        MachineArgument(args[5], ValueKind.uint64, name);
                        value = emitter.NewSlot(); emitter.StoreSlot(value);
                    }
                    // Validate the entire record against tracked memory before RMW.
                    emitter.LoadInteger((ulong)info.Layout.Size);
                    emitter.MachineMemoryCheck(address, false);
                    emitter.RawStructureAddress(info.Field.Offset, info.Field.Size);
                    int field = emitter.NewSlot(); emitter.StoreSlot(field);
                    emitter.RawStructureBits(field, IntegerBits(info.Field.Kind), info.BitOffset, info.BitWidth, value);
                }
                else if (name == "structCheck")
                {
                    emitter.LoadInteger((ulong)info.Layout.Size);
                    emitter.MachineMemoryCheck(address, false);
                }
                else if (name == "structAt" || name == "structCheckedAt")
                {
                    MachineArgument(args[2], ValueKind.uint64, name);
                    int index = emitter.NewSlot(); emitter.StoreSlot(index);
                    if (name == "structCheckedAt")
                    {
                        emitter.LoadInteger((ulong)info.Layout.Size);
                        emitter.MachineCheckedPointerIndex(address, index);
                    }
                    else
                    {
                        emitter.LoadSlot(address); emitter.RequireRawStructureBase();
                        emitter.LoadInteger((ulong)info.Layout.Size);
                        emitter.MachinePointerIndex(address, index);
                        emitter.RawStructureAddress(0, info.Layout.Size);
                    }
                }
                else
                {
                    int index = -1, value = -1;
                    if (info.Element)
                    {
                        MachineArgument(args[3], ValueKind.uint64, name);
                        index = emitter.NewSlot(); emitter.StoreSlot(index);
                    }
                    if (info.Write)
                    {
                        // Evaluate all arguments in order before touching raw memory.
                        ValueKind kind = info.Field.Kind;
                        Expression source = args[info.Element ? 4 : 3];
                        if (!EmitRuntimeRead(source, k => ConvertTyped(k, kind, false, name)))
                            ConvertTyped(EmitExpression(source), kind, false, name);
                        value = emitter.NewSlot(); emitter.StoreSlot(value);
                    }
                    emitter.LoadSlot(address);
                    emitter.RawStructureAddress(info.Field.Offset, info.Field.Size);
                    if (info.Element)
                    {
                        int array = emitter.NewSlot(); emitter.StoreSlot(array);
                        emitter.LoadSlot(index);
                        emitter.CheckRawElementIndex(info.Field.Count);
                        emitter.LoadInteger((ulong)info.Field.Stride);
                        emitter.MachinePointerIndex(array, index);
                        emitter.RawStructureAddress(0, info.Field.Stride);
                    }
                    if (info.Write)
                    {
                        int field = emitter.NewSlot(); emitter.StoreSlot(field);
                        emitter.LoadSlot(value);
                        emitter.RawStructureWrite(field, TypedArrayTag(info.Field.Kind));
                    }
                    else if (info.Read)
                    {
                        emitter.RawStructureRead(TypedArrayTag(info.Field.Kind));
                        if (IsSizedFloat(info.Field.Kind))
                            ConvertTyped(info.Field.Kind, info.Field.Kind, false, name);
                    }
                }
            }
            return info.Result;
        }

        private static bool IsArrayMemoryIntrinsic(string name)
        {
            return name == "arrayByteSize" || name == "arrayToMem" ||
                name == "arrayWriteMem" || name == "memToArray";
        }

        private static ValueKind IntegerArrayElement(ValueKind array)
        {
            array = ArrayStorageKind(array);
            if (!IsTypedArray(array) || TypedRank(array) != 1 || !IsSizedInteger(ElementKind(array)))
                throw new CompilerException("Native: binary array transfer requires a rank-one typed integer array.", 0);
            return ElementKind(array);
        }

        private static ValueKind ArrayMemoryKind(string name, IList<Expression> args, ValueKind? source)
        {
            int expected = name == "memToArray" ? 4 : name == "arrayWriteMem" ? 3 : 1;
            if (args.Count != expected) throw BuiltinArity(name, expected);
            if (name == "memToArray")
            {
                var marker = args[3] as ExplicitTypeExpression;
                if (marker == null || !marker.NativeHasLiteral || !SizedTypes.IsInteger(marker.TypeName))
                    throw new CompilerException("Native: memToArray requires an explicit integer zero type marker.", 0);
                SizedNumber value;
                try { value = (SizedNumber)marker.Eval(); }
                catch (Exception ex)
                {
                    throw new CompilerException("Native: invalid memToArray type marker: " + ex.Message, 0);
                }
                if (value.Integer != 0)
                    throw new CompilerException("Native: memToArray type marker must be zero.", 0);
                return TypedArrayKind(IntegerKind(marker.TypeName));
            }
            if (source.HasValue) IntegerArrayElement(source.Value);
            return ValueKind.uint64;
        }

        private ValueKind EmitArrayMemoryIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = ArrayMemoryKind(name, args, null);
            if (name == "memToArray")
            {
                MachineArgument(args[0], ValueKind.uint64, name);
                int address = emitter.NewSlot(); emitter.StoreSlot(address);
                MachineArgument(args[1], ValueKind.uint64, name);
                int capacity = emitter.NewSlot(); emitter.StoreSlot(capacity);
                MachineArgument(args[2], ValueKind.uint64, name);
                emitter.MemoryToArray(address, capacity, TypedArrayTag(ElementKind(result)));
            }
            else
            {
                ValueKind source = EmitExpression(args[0]);
                int tag = TypedArrayTag(IntegerArrayElement(source));
                int array = emitter.NewSlot(); emitter.StoreSlot(array);
                if (name == "arrayByteSize") emitter.PackedArrayByteSize(array, tag);
                else if (name == "arrayToMem") emitter.ArrayToMemory(array, tag);
                else
                {
                    MachineArgument(args[1], ValueKind.uint64, name);
                    int address = emitter.NewSlot(); emitter.StoreSlot(address);
                    MachineArgument(args[2], ValueKind.uint64, name);
                    int capacity = emitter.NewSlot(); emitter.StoreSlot(capacity);
                    emitter.ArrayWriteMemory(array, address, capacity, tag);
                }
            }
            return result;
        }

        // Fixed-width native words: explicit suffixes avoid implicit promotion
        // and make the accessed memory width independent of argument kinds.
        private static bool TryFixedWordIntrinsic(string name, out string operation, out int width, out int arity)
        {
            operation = null; width = 0; arity = 0;
            if (!name.StartsWith("atomic", StringComparison.Ordinal) &&
                !name.StartsWith("bit", StringComparison.Ordinal)) return false;
            string suffix = name.EndsWith("16", StringComparison.Ordinal) ? "16" :
                name.EndsWith("32", StringComparison.Ordinal) ? "32" :
                name.EndsWith("64", StringComparison.Ordinal) ? "64" :
                name.EndsWith("8", StringComparison.Ordinal) ? "8" : null;
            if (suffix == null) return false;
            operation = name.Substring(0, name.Length - suffix.Length);
            switch (operation)
            {
                case "atomicLoad":
                case "bitPopCount": case "bitClz": case "bitCtz": case "bitByteSwap":
                    arity = 1; break;
                case "atomicStore": case "atomicExchange":
                case "atomicFetchAdd": case "atomicFetchSub":
                case "atomicFetchAnd": case "atomicFetchOr": case "atomicFetchXor":
                case "bitRotl": case "bitRotr":
                    arity = 2; break;
                case "atomicCompareExchange":
                    arity = 3; break;
                default: return false;
            }
            width = int.Parse(suffix, System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }

        private static ValueKind FixedWordResult(string operation, int width)
        {
            return operation == "bitPopCount" || operation == "bitClz" || operation == "bitCtz" ?
                ValueKind.uint8 : IntegerKind("uint" + width);
        }

        internal static bool IsMachineIntrinsic(string name)
        {
            if (CpuIntrinsic(name) || gcOps.Contains(name) || sharedOps.ContainsKey(name)) return true;
            if (NetAsyncOperation(name) >= 0) return true;
            if (TlsOperation(name) >= 0) return true;
            if (name.StartsWith(":", StringComparison.Ordinal) || IsArrayMemoryIntrinsic(name) ||
                IsRawStructureIntrinsic(name) || IsThreadIntrinsic(name) || IsSyncIntrinsic(name) ||
                IsClockIntrinsic(name) || IsTcpIntrinsic(name) || IsUdpIntrinsic(name) || IsIpv6Intrinsic(name) || IsHttpsIntrinsic(name) || IsMulticastIntrinsic(name)) return true;
            bool store, bigEndian; ValueKind kind;
            if (TryMemoryAccess(name, out store, out kind, out bigEndian)) return true;
            string operation; int width, arity;
            if (TryFixedWordIntrinsic(name, out operation, out width, out arity)) return true;
            switch (name)
            {
                case "memAlloc": case "memFree": case "memCopy": case "memFill": case "memCompare": case "memFind": case "memEqual":
                case "memReverse": case "memCount": case "memFindLast":
                case "memRealloc": case "memClone": case "ptrIndex":
                case "memBase": case "memSize": case "memRemaining":
                case "memContains": case "memCheck": case "memSlice":
                case "ptrCheckedIndex": case "memLiveBytes": case "memLiveCount":
                case "binOpen": case "binClose": case "binRead": case "binWrite":
                case "binSeek": case "binTell": case "binSize": case "binFlush":
                case "asm64": case "nativeRdtsc": case "atomicFence": case "cpuPause": return true;
                default: return false;
            }
        }

        private static ValueKind MachineResultKind(string name, int count)
        {
            if (name.StartsWith(":", StringComparison.Ordinal))
            {
                string[] parts = name.Split('/');
                int register;
                int bits = X64Emitter.RegisterWidth(parts[0], out register);
                if (bits == 0) throw new CompilerException("Native: unsupported direct register " + parts[0], 0);
                int arity = parts.Length == 2 && parts[1].Length == 1 ? 1 : 0;
                if (count != arity) throw BuiltinArity(name, arity);
                return IntegerKind("uint" + bits);
            }
            string operation; int width, wordArity;
            if (TryFixedWordIntrinsic(name, out operation, out width, out wordArity))
            {
                if (count != wordArity) throw BuiltinArity(name, wordArity);
                return FixedWordResult(operation, width);
            }
            bool store, bigEndian; ValueKind accessKind;
            if (TryMemoryAccess(name, out store, out accessKind, out bigEndian))
            {
                int arity = store ? 2 : 1;
                if (count != arity) throw BuiltinArity(name, arity);
                return accessKind;
            }
            int expected = name == "nativeRdtsc" || name == "atomicFence" || name == "cpuPause" ||
                name == "memLiveBytes" || name == "memLiveCount" ? 0 :
                (name == "memReverse" || name == "memRealloc" || name == "memClone" || name == "binOpen" || name == "memCheck" || name == "memContains") ? 2 :
                (name == "binRead" || name == "binWrite" || name == "binSeek" || name == "ptrIndex" || name == "ptrCheckedIndex" || name == "memSlice" ||
                 name == "memCopy" || name == "memFill" || name == "memCompare" || name == "memFind" ||
                 name == "memEqual" || name == "memCount" || name == "memFindLast") ? 3 : 1;
            if (name == "asm64")
            {
                if (count < 2 || count > 257)
                    throw new CompilerException("Native: asm64 expects an input and 1..256 instruction literals.", 0);
                return ValueKind.uint64;
            }
            if (count != expected) throw BuiltinArity(name, expected);
            if (name == "memFree") return ValueKind.Number;
            if (name == "memCompare") return ValueKind.int64;
            if (name == "memContains" || name == "memEqual" || name == "binClose" || name == "binFlush") return ValueKind.uint1;
            return ValueKind.uint64;
        }

        private void MachineArgument(Expression argument, ValueKind target, string context)
        {
            // Dynamic numeric alternatives are emitted as runtime checks;
            // an unused float alternative must not reject a valid integer path.
            if (EmitRuntimeRead(argument, kind =>
            {
                if (kind != ValueKind.Number && !IsSizedInteger(kind))
                    emitter.RuntimeFailure(context + ": integer required");
                else ConvertInteger(kind, target, false, context);
            })) return;
            ValueKind source = EmitExpression(argument);
            if (source != ValueKind.Number && !IsSizedInteger(source))
                throw new CompilerException("Native: " + context + " requires an integer.", 0);
            ConvertInteger(source, target, false, context);
        }

        private int EmitSocketWord(Expression argument, ValueKind kind, string name)
        {
            MachineArgument(argument, kind, name);
            int slot = emitter.NewSlot(); emitter.StoreSlot(slot); return slot;
        }

        private int EmitHttpsString(Expression argument, string name)
        {
            if (EmitExpression(argument) != ValueKind.String)
                throw new CompilerException("Native: " + name + " requires a string.", 0);
            emitter.TextToRawUtf8();
            return emitter.PrepareForeignArgument(ForeignKind.Utf16);
        }

        private ValueKind EmitNetAsyncIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = NetAsyncResultKind(name, args.Count);
            int op = NetAsyncOperation(name);
            if (op == 47)
            {
                int output = EmitSocketWord(args[0], ValueKind.uint64, name);
                int capacity = EmitSocketWord(args[1], ValueKind.uint32, name);
                int timeout = EmitSocketWord(args[2], ValueKind.uint32, name);
                emitter.MachineNetAsyncWaitMany(output, capacity, timeout, threadGetId);
            }
            else if (op == 38 || op == 39 || op == 48 || op == 49)
            {
                int socket = EmitSocketWord(args[0], ValueKind.uint64, name);
                int host = EmitHttpsString(args[1], name);
                emitter.MachineNetAsyncCall(op, socket, host, -1, threadGetId);
            }
            else if (op == 44)
            {
                int socket = EmitSocketWord(args[0], ValueKind.uint64, name);
                int send = EmitSocketWord(args[1], ValueKind.uint32, name);
                int receive = EmitSocketWord(args[2], ValueKind.uint32, name);
                emitter.MachineNetAsyncCall(op, socket, send, receive, threadGetId);
            }
            else if (op == 27 || op == 37)
            {
                int token = EmitSocketWord(args[0], ValueKind.uint64, name);
                int output = EmitSocketWord(args[1], ValueKind.uint64, name);
                emitter.MachineNetAsyncEndpointOutput(op, token, output, threadGetId);
            }
            else if (op == 28 || op == 29 || op == 31)
            {
                int endpoint = EmitSocketWord(args[0], ValueKind.uint64, name);
                int backlog = op == 29 ? EmitSocketWord(args[1], ValueKind.uint32, name) : -1;
                emitter.MachineNetAsyncEndpointInput(op, endpoint, backlog, threadGetId);
            }
            else if (op == 32 || op == 33)
            {
                int socket = EmitSocketWord(args[0], ValueKind.uint64, name);
                int data = EmitSocketWord(args[1], ValueKind.uint64, name);
                int length = EmitSocketWord(args[2], ValueKind.uint32, name);
                int address = EmitSocketWord(args[3], op == 32 ? ValueKind.uint32 : ValueKind.uint64, name);
                int port = op == 32 ? EmitSocketWord(args[4], ValueKind.uint16, name) : -1;
                emitter.MachineNetAsyncSendTo(op, socket, data, length, address, port, threadGetId);
            }
            else if (op == 19 || op == 26)
            {
                int host = EmitHttpsString(args[0], name);
                emitter.MachineNetAsyncCall(op, host, -1, -1, threadGetId);
            }
            else if (op == 20 || op == 21 || op == 30)
            {
                int ip = EmitSocketWord(args[0], ValueKind.uint32, name);
                int port = EmitSocketWord(args[1], ValueKind.uint16, name);
                int backlog = op == 21 ? EmitSocketWord(args[2], ValueKind.uint32, name) : -1;
                emitter.MachineNetAsyncCall(op, ip, port, backlog, threadGetId);
            }
            else if (args.Count == 0)
                emitter.MachineNetAsyncCall(op, -1, -1, -1, threadGetId);
            else
            {
                int first = EmitSocketWord(args[0], op == 3 ? ValueKind.uint32 : ValueKind.uint64, name);
                if (op == 0)
                    emitter.MachineNetAsyncAttach(first, threadGetId);
                else if (op == 1 || op == 7 || op == 45)
                {
                    int buffer = EmitSocketWord(args[1], ValueKind.uint64, name);
                    int count = EmitSocketWord(args[2], ValueKind.uint32, name);
                    emitter.MachineNetAsyncBuffer(op, first, buffer, count, threadGetId);
                }
                else if (op == 2 || op == 34 || op == 46)
                {
                    int count = EmitSocketWord(args[1], ValueKind.uint32, name);
                    emitter.MachineNetAsyncReceive(op, first, count, threadGetId);
                }
                else emitter.MachineNetAsyncCall(op, first, -1, -1, threadGetId);
            }
            return result;
        }

        private ValueKind EmitTlsIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = TlsResultKind(name, args.Count);
            int op = TlsOperation(name);
            if (op >= 5 && op <= 8)
                emitter.MachineTlsCall(op, -1, -1, -1, threadGetId);
            else if (op == 14 || op == 15)
                emitter.MachineTlsCall(op, EmitHttpsString(args[0], name), -1, -1, threadGetId);
            else
            {
                int token = EmitSocketWord(args[0], ValueKind.uint64, name);
                if (op == 0 || (op >= 11 && op <= 13))
                {
                    int host = EmitHttpsString(args[1], name);
                    emitter.MachineTlsUpgrade(op, token, host, threadGetId);
                }
                else if (op == 1 || op == 2)
                {
                    int buffer = EmitSocketWord(args[1], ValueKind.uint64, name);
                    int count = EmitSocketWord(args[2], ValueKind.uint32, name);
                    emitter.MachineTlsBuffer(op, token, buffer, count, threadGetId);
                }
                else if (op == 3)
                {
                    int send = EmitSocketWord(args[1], ValueKind.uint32, name);
                    int receive = EmitSocketWord(args[2], ValueKind.uint32, name);
                    emitter.MachineTlsCall(op, token, send, receive, threadGetId);
                }
                else emitter.MachineTlsCall(op, token, -1, -1, threadGetId);
            }
            return result;
        }

        private ValueKind EmitHttpsIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = HttpsResultKind(name, args.Count);
            if (name == "httpsOpen")
            {
                int host = EmitHttpsString(args[0], name);
                int port = EmitSocketWord(args[1], ValueKind.uint16, name);
                int method = EmitHttpsString(args[2], name);
                int path = EmitHttpsString(args[3], name);
                emitter.MachineHttpsOpen(host, port, method, path, threadGetId, httpsImports);
            }
            else if (name == "httpsError" || name == "httpsCount")
                emitter.MachineHttpsStats(threadGetId, name == "httpsError");
            else if (name == "httpsCloseAll") emitter.MachineHttpsCloseAll(threadGetId);
            else
            {
                int token = EmitSocketWord(args[0], ValueKind.uint64, name);
                if (name == "httpsClose") emitter.MachineHttpsClose(token, threadGetId);
                else if (name == "httpsStatus") emitter.MachineHttpsStatus(token, threadGetId);
                else if (name == "httpsAvailable")
                    emitter.MachineHttpsAvailable(token, threadGetId, httpsImports["WinHttpQueryDataAvailable"]);
                else if (name == "httpsAddHeader")
                {
                    int header = EmitHttpsString(args[1], name);
                    emitter.MachineHttpsAddHeader(token, header, threadGetId, httpsImports["WinHttpAddRequestHeaders"]);
                }
                else if (name == "httpsSetTimeouts")
                {
                    int[] timeouts = new int[4];
                    for (int i = 0; i < timeouts.Length; i++)
                        timeouts[i] = EmitSocketWord(args[i + 1], ValueKind.uint32, name);
                    emitter.MachineHttpsTimeouts(token, timeouts, threadGetId, httpsImports["WinHttpSetTimeouts"]);
                }
                else if (name == "httpsSend" || name == "httpsRead")
                {
                    int buffer = EmitSocketWord(args[1], ValueKind.uint64, name);
                    int count = EmitSocketWord(args[2], ValueKind.uint32, name);
                    if (name == "httpsSend")
                        emitter.MachineHttpsSend(token, buffer, count, threadGetId, httpsImports);
                    else emitter.MachineHttpsRead(token, buffer, count, threadGetId, httpsImports["WinHttpReadData"]);
                }
                else
                {
                    bool custom = name == "httpsHeader" || name == "httpsHeaderSize";
                    bool sizeOnly = name == "httpsHeadersSize" || name == "httpsHeaderSize";
                    int header = custom ? EmitHttpsString(args[1], name) : -1;
                    int buffer = -1, capacity = -1;
                    if (!sizeOnly)
                    {
                        buffer = EmitSocketWord(args[custom ? 2 : 1], ValueKind.uint64, name);
                        capacity = EmitSocketWord(args[custom ? 3 : 2], ValueKind.uint32, name);
                    }
                    emitter.MachineHttpsHeaders(token, header, buffer, capacity, threadGetId, httpsImports["WinHttpQueryHeaders"]);
                }
            }
            return result;
        }

        private ValueKind EmitMulticastIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = MulticastResultKind(name, args.Count);
            ForeignSignature error = tcpImports["WSAGetLastError"];
            int token = EmitSocketWord(args[0], ValueKind.uint64, name);
            int membership = MulticastMembershipOption(name);
            if (membership != 0)
            {
                bool ipv6 = name.EndsWith("6", StringComparison.Ordinal);
                bool filtered = membership > 13;
                if (ipv6)
                {
                    int group = EmitSocketWord(args[1], ValueKind.uint64, name);
                    int source = filtered ? EmitSocketWord(args[2], ValueKind.uint64, name) : -1;
                    emitter.MachineUdpMembership6(token, group, source, membership,
                        threadGetId, tcpImports["setsockopt"], error);
                }
                else
                {
                    int group = EmitSocketWord(args[1], ValueKind.uint32, name);
                    int source = filtered ? EmitSocketWord(args[2], ValueKind.uint32, name) : -1;
                    int local = EmitSocketWord(args[filtered ? 3 : 2], ValueKind.uint32, name);
                    emitter.MachineUdpMembership4(token, group, source, local, membership,
                        threadGetId, tcpImports["setsockopt"], error);
                }
            }
            else
            {
                int family, level, option; ValueKind argument;
                if (!TryMulticastOption(name, out family, out level, out option, out argument))
                    throw new CompilerException("Native: unknown multicast operation.", 0);
                if (name.StartsWith("udpSet", StringComparison.Ordinal))
                {
                    int value = EmitSocketWord(args[1], argument, name);
                    emitter.MachineUdpMulticastSet(token, value, level, option, family,
                        threadGetId, tcpImports["setsockopt"], error);
                }
                else emitter.MachineUdpMulticastGet(token, level, option, family, argument == ValueKind.uint1,
                    threadGetId, tcpImports["getsockopt"], error);
            }
            return result;
        }

        private ValueKind EmitIpv6Intrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = Ipv6ResultKind(name, args.Count);
            ForeignSignature error = tcpImports["WSAGetLastError"];
            int protocol = name.StartsWith("udp", StringComparison.Ordinal) ? 2 : 1;
            if (name == "tcpOpen6" || name == "udpOpen6")
                emitter.MachineTcpOpen(threadGetId, tcpImports["WSASocketW"], error, protocol, 23);
            else if (name == "ipv6Endpoint" || name == "netResolve6")
            {
                if (EmitExpression(args[0]) != ValueKind.String)
                    throw new CompilerException("Native: " + name + " requires a string.", 0);
                emitter.TextToRawUtf8();
                int host = emitter.PrepareForeignArgument(ForeignKind.Utf16);
                if (name == "ipv6Endpoint")
                {
                    int port = EmitSocketWord(args[1], ValueKind.uint16, name);
                    int scope = EmitSocketWord(args[2], ValueKind.uint32, name);
                    int endpoint = EmitSocketWord(args[3], ValueKind.uint64, name);
                    emitter.MachineIpv6Parse(host, port, scope, endpoint, threadGetId, tcpImports["InetPtonW"], error);
                }
                else
                {
                    int output = EmitSocketWord(args[1], ValueKind.uint64, name);
                    int capacity = EmitSocketWord(args[2], ValueKind.uint32, name);
                    emitter.MachineTcpResolveAll(host, output, capacity, threadGetId, true);
                }
            }
            else
            {
                int first = EmitSocketWord(args[0], ValueKind.uint64, name);
                if (name == "ipv6Text")
                {
                    emitter.MachineIpv6Text(first, threadGetId, tcpImports["InetNtopW"], error);
                    emitter.RawUtf8ToText();
                }
                else if (name == "netFamily")
                    emitter.MachineSocketFamily(first, threadGetId);
                else if (name == "netSetV6Only")
                {
                    int flag = EmitSocketWord(args[1], ValueKind.uint1, name);
                    emitter.MachineTcpSetOption(first, flag, 41, 27, threadGetId, tcpImports["setsockopt"], error, 0, 23);
                }
                else if (name == "udpSendTo6" || name == "udpReceiveFrom6")
                {
                    int buffer = EmitSocketWord(args[1], ValueKind.uint64, name);
                    int count = EmitSocketWord(args[2], ValueKind.uint32, name);
                    if (name == "udpSendTo6")
                    {
                        int endpoint = EmitSocketWord(args[3], ValueKind.uint64, name);
                        emitter.MachineUdpSendTo(first, buffer, count, endpoint, -1, threadGetId, tcpImports["sendto"], error, true);
                    }
                    else emitter.MachineUdpReceiveFrom(first, buffer, count, threadGetId, tcpImports["recvfrom"], error, true);
                }
                else
                {
                    int endpoint = EmitSocketWord(args[1], ValueKind.uint64, name);
                    if (name == "udpSenderEndpoint6")
                        emitter.MachineUdpSender6(first, endpoint, threadGetId);
                    else if (name.EndsWith("Endpoint6", StringComparison.Ordinal))
                        emitter.MachineIpv6Endpoint(first, endpoint, threadGetId,
                            tcpImports[name.Contains("Local") ? "getsockname" : "getpeername"], error, protocol);
                    else
                        emitter.MachineIpv6AddressOperation(first, endpoint, threadGetId,
                            tcpImports[name.EndsWith("Bind6", StringComparison.Ordinal) ? "bind" : "connect"], error, protocol);
                }
            }
            return result;
        }

        private ValueKind EmitUdpIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = UdpResultKind(name, args.Count);
            ForeignSignature error = tcpImports["WSAGetLastError"];
            const int udp = 2;
            if (name == "udpOpen") emitter.MachineTcpOpen(threadGetId, tcpImports["WSASocketW"], error, udp);
            else if (name == "udpCount" || name == "udpError")
                emitter.MachineTcpStats(threadGetId, name == "udpError", udp);
            else if (name == "udpCloseAll") emitter.MachineTcpCloseAll(threadGetId, udp);
            else if (name == "udpPoll" || name == "udpPollMany" || name == "netPollMany")
            {
                int first = EmitSocketWord(args[0], ValueKind.uint64, name);
                int second = EmitSocketWord(args[1], name == "udpPoll" ? ValueKind.uint8 : ValueKind.uint32, name);
                int timeout = EmitSocketWord(args[2], ValueKind.uint32, name);
                if (name == "udpPoll") emitter.MachineTcpPoll(first, second, timeout, threadGetId, udp);
                else emitter.MachineTcpPollMany(first, second, timeout, threadGetId, name == "netPollMany" ? 0 : udp);
            }
            else
            {
                int token = EmitSocketWord(args[0], ValueKind.uint64, name);
                if (name == "udpClose") emitter.MachineTcpClose(token, threadGetId, udp);
                else if (name == "udpPendingBytes")
                    emitter.MachineTcpPending(token, threadGetId, tcpImports["ioctlsocket"], error, udp);
                else if (name == "udpSocketError")
                    emitter.MachineTcpSocketError(token, threadGetId, tcpImports["getsockopt"], error, udp);
                else if (name == "udpSenderPort" || name == "udpSenderAddress")
                    emitter.MachineUdpSender(token, name == "udpSenderPort", threadGetId);
                else if (name == "udpLocalAddress" || name == "udpPeerAddress" || name == "udpLocalPort" || name == "udpPeerPort")
                    emitter.MachineTcpEndpoint(token, name.EndsWith("Port", StringComparison.Ordinal), threadGetId,
                        tcpImports[name.StartsWith("udpLocal", StringComparison.Ordinal) ? "getsockname" : "getpeername"], error, udp);
                else if (name == "udpBind" || name == "udpConnect")
                {
                    int ip = EmitSocketWord(args[1], ValueKind.uint32, name);
                    int port = EmitSocketWord(args[2], ValueKind.uint16, name);
                    emitter.MachineTcpAddressOperation(token, ip, port, threadGetId,
                        tcpImports[name == "udpBind" ? "bind" : "connect"], error, udp);
                }
                else if (name == "udpSend" || name == "udpReceive" || name == "udpSendTo" || name == "udpReceiveFrom")
                {
                    int buffer = EmitSocketWord(args[1], ValueKind.uint64, name);
                    int count = EmitSocketWord(args[2], ValueKind.uint32, name);
                    if (name == "udpSendTo")
                    {
                        int ip = EmitSocketWord(args[3], ValueKind.uint32, name);
                        int port = EmitSocketWord(args[4], ValueKind.uint16, name);
                        emitter.MachineUdpSendTo(token, buffer, count, ip, port, threadGetId, tcpImports["sendto"], error);
                    }
                    else if (name == "udpReceiveFrom")
                        emitter.MachineUdpReceiveFrom(token, buffer, count, threadGetId, tcpImports["recvfrom"], error);
                    else emitter.MachineTcpTransfer(token, buffer, count, threadGetId,
                        tcpImports[name == "udpSend" ? "send" : "recv"], error, udp, name == "udpSend");
                }
                else
                {
                    bool flag = name == "udpSetBlocking" || name == "udpSetBroadcast";
                    int argument = EmitSocketWord(args[1], flag ? ValueKind.uint1 : ValueKind.uint32, name);
                    if (name == "udpSetBlocking")
                        emitter.MachineTcpBlocking(token, argument, threadGetId, tcpImports["ioctlsocket"], error, udp);
                    else if (name == "udpSetBroadcast")
                        emitter.MachineTcpSetOption(token, argument, 0xFFFF, 0x20, threadGetId, tcpImports["setsockopt"], error, udp, 2);
                    else emitter.MachineTcpTimeout(token, argument, name == "udpSetReceiveTimeout", threadGetId,
                        tcpImports["setsockopt"], error, udp);
                }
            }
            return result;
        }

        private ValueKind EmitTcpIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = TcpResultKind(name, args.Count);
            if (name == "threadNetBuffer" || name == "threadNetCapacity")
            {
                emitter.WorkerNetworkBuffer(name == "threadNetCapacity");
                return result;
            }
            if (name == "ipv4")
            {
                var octets = new int[4];
                for (int i = 0; i < octets.Length; i++)
                {
                    MachineArgument(args[i], ValueKind.uint8, name);
                    octets[i] = emitter.NewSlot(); emitter.StoreSlot(octets[i]);
                }
                emitter.MachineIpv4(octets);
                return result;
            }
            if (name == "tcpResolve4" || name == "tcpResolveAll4")
            {
                if (EmitExpression(args[0]) != ValueKind.String)
                    throw new CompilerException("Native: " + name + " requires a string host name.", 0);
                emitter.TextToRawUtf8();
                int host = emitter.PrepareForeignArgument(ForeignKind.Utf16);
                if (name == "tcpResolve4") emitter.MachineTcpResolveOne(host, threadGetId);
                else
                {
                    MachineArgument(args[1], ValueKind.uint64, name);
                    int buffer = emitter.NewSlot(); emitter.StoreSlot(buffer);
                    MachineArgument(args[2], ValueKind.uint32, name);
                    int capacity = emitter.NewSlot(); emitter.StoreSlot(capacity);
                    emitter.MachineTcpResolveAll(host, buffer, capacity, threadGetId);
                }
                return result;
            }
            if (name == "tcpPoll" || name == "tcpPollMany")
            {
                MachineArgument(args[0], ValueKind.uint64, name);
                int first = emitter.NewSlot(); emitter.StoreSlot(first);
                MachineArgument(args[1], name == "tcpPoll" ? ValueKind.uint8 : ValueKind.uint32, name);
                int second = emitter.NewSlot(); emitter.StoreSlot(second);
                MachineArgument(args[2], ValueKind.uint32, name);
                int timeout = emitter.NewSlot(); emitter.StoreSlot(timeout);
                if (name == "tcpPoll") emitter.MachineTcpPoll(first, second, timeout, threadGetId);
                else emitter.MachineTcpPollMany(first, second, timeout, threadGetId);
                return result;
            }
            if (name == "tcpOpen") emitter.MachineTcpOpen(threadGetId, tcpImports["WSASocketW"], tcpImports["WSAGetLastError"]);
            else if (name == "tcpCount" || name == "tcpError")
                emitter.MachineTcpStats(threadGetId, name == "tcpError");
            else if (name == "tcpCloseAll") emitter.MachineTcpCloseAll(threadGetId);
            else
            {
                MachineArgument(args[0], ValueKind.uint64, name);
                int token = emitter.NewSlot(); emitter.StoreSlot(token);
                if (name == "tcpClose") emitter.MachineTcpClose(token, threadGetId);
                else if (name == "tcpPendingBytes")
                    emitter.MachineTcpPending(token, threadGetId, tcpImports["ioctlsocket"], tcpImports["WSAGetLastError"]);
                else if (name == "tcpSocketError")
                    emitter.MachineTcpSocketError(token, threadGetId, tcpImports["getsockopt"], tcpImports["WSAGetLastError"]);
                else if (name == "tcpSetBlocking" || name == "tcpSetNoDelay" || name == "tcpSetKeepAlive")
                {
                    MachineArgument(args[1], ValueKind.uint1, name);
                    int flag = emitter.NewSlot(); emitter.StoreSlot(flag);
                    if (name == "tcpSetBlocking")
                        emitter.MachineTcpBlocking(token, flag, threadGetId, tcpImports["ioctlsocket"], tcpImports["WSAGetLastError"]);
                    else
                        emitter.MachineTcpSetOption(token, flag, name == "tcpSetNoDelay" ? 6 : 0xFFFF,
                            name == "tcpSetNoDelay" ? 1 : 8, threadGetId, tcpImports["setsockopt"], tcpImports["WSAGetLastError"]);
                }
                else if (name == "tcpAccept")
                    emitter.MachineTcpAccept(token, threadGetId, tcpImports["accept"], tcpImports["WSAGetLastError"]);
                else if (name == "tcpLocalAddress" || name == "tcpPeerAddress" || name == "tcpLocalPort" || name == "tcpPeerPort")
                    emitter.MachineTcpEndpoint(token, name.EndsWith("Port", StringComparison.Ordinal), threadGetId,
                        tcpImports[name.StartsWith("tcpLocal", StringComparison.Ordinal) ? "getsockname" : "getpeername"],
                        tcpImports["WSAGetLastError"]);
                else if (name == "tcpBind" || name == "tcpConnect" || name == "tcpSend" || name == "tcpReceive")
                {
                    bool endpoint = name == "tcpBind" || name == "tcpConnect";
                    MachineArgument(args[1], endpoint ? ValueKind.uint32 : ValueKind.uint64, name);
                    int second = emitter.NewSlot(); emitter.StoreSlot(second);
                    MachineArgument(args[2], endpoint ? ValueKind.uint16 : ValueKind.uint32, name);
                    int third = emitter.NewSlot(); emitter.StoreSlot(third);
                    if (endpoint)
                        emitter.MachineTcpAddressOperation(token, second, third, threadGetId,
                            tcpImports[name == "tcpBind" ? "bind" : "connect"], tcpImports["WSAGetLastError"]);
                    else
                        emitter.MachineTcpTransfer(token, second, third, threadGetId,
                            tcpImports[name == "tcpSend" ? "send" : "recv"], tcpImports["WSAGetLastError"]);
                }
                else
                {
                    MachineArgument(args[1], name == "tcpShutdown" ? ValueKind.uint8 : ValueKind.uint32, name);
                    int argument = emitter.NewSlot(); emitter.StoreSlot(argument);
                    if (name == "tcpListen" || name == "tcpShutdown")
                        emitter.MachineTcpControl(token, argument, name == "tcpListen", threadGetId,
                            tcpImports[name == "tcpListen" ? "listen" : "shutdown"], tcpImports["WSAGetLastError"]);
                    else
                        emitter.MachineTcpTimeout(token, argument, name == "tcpSetReceiveTimeout", threadGetId,
                            tcpImports["setsockopt"], tcpImports["WSAGetLastError"]);
                }
            }
            return result;
        }

        private ValueKind EmitSyncIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = SyncResultKind(name, args.Count);
            if (name == "mutexCreate")
                emitter.MachineSyncCreate(3, -1, -1, threadGetId, syncCreateMutex);
            else if (name == "eventCreate" || name == "semaphoreCreate")
            {
                bool isEvent = name == "eventCreate";
                ValueKind kind = isEvent ? ValueKind.uint1 : ValueKind.uint32;
                MachineArgument(args[0], kind, name);
                int first = emitter.NewSlot(); emitter.StoreSlot(first);
                MachineArgument(args[1], kind, name);
                int second = emitter.NewSlot(); emitter.StoreSlot(second);
                emitter.MachineSyncCreate(isEvent ? 1 : 2, first, second, threadGetId,
                    isEvent ? syncCreateEvent : syncCreateSemaphore);
            }
            else if (name == "syncCloseAll") emitter.MachineSyncCloseAll(threadGetId);
            else if (name == "syncCount") emitter.MachineSyncCount(threadGetId);
            else
            {
                MachineArgument(args[0], ValueKind.uint64, name);
                int token = emitter.NewSlot(); emitter.StoreSlot(token);
                if (name == "syncClose") emitter.MachineSyncClose(token, threadGetId);
                else if (name == "syncWait" || name == "syncPoll")
                {
                    int timeout = -1;
                    if (name == "syncWait")
                    {
                        MachineArgument(args[1], ValueKind.uint32, name);
                        timeout = emitter.NewSlot(); emitter.StoreSlot(timeout);
                    }
                    emitter.MachineSyncWait(token, timeout, threadWait);
                }
                else if (name == "semaphoreRelease")
                {
                    MachineArgument(args[1], ValueKind.uint32, name);
                    int amount = emitter.NewSlot(); emitter.StoreSlot(amount);
                    emitter.MachineSemaphoreRelease(token, amount, syncReleaseSemaphore);
                }
                else if (name == "mutexRelease") emitter.MachineSyncSignal(token, 3, syncReleaseMutex);
                else emitter.MachineSyncSignal(token, 1, name == "eventSet" ? syncSetEvent : syncResetEvent);
            }
            return result;
        }

        private ValueKind EmitThreadIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            ValueKind result = ThreadResultKind(name, args.Count);
            if (name == "threadId") emitter.MachineThreadId(threadGetId);
            else if (name == "threadSleep")
            {
                MachineArgument(args[0], ValueKind.uint32, name);
                emitter.MachineThreadSleep(threadSleep);
            }
            else if (name == "threadStart")
            {
                string worker = ForeignSignature.CallbackName(args[0]);
                var values = new int[args.Count - 1];
                for (int i = 0; i < values.Length; i++)
                {
                    MachineArgument(args[i + 1], ValueKind.uint64, name);
                    values[i] = emitter.NewSlot(); emitter.StoreSlot(values[i]);
                }
                emitter.MachineThreadStart(threadEntries[worker], values, threadGetId, threadCreate);
            }
            else if (IsGroupWait(name))
            {
                int timeout = -1;
                if (args.Count == 1)
                {
                    MachineArgument(args[0], ValueKind.uint32, name);
                    timeout = emitter.NewSlot(); emitter.StoreSlot(timeout);
                }
                emitter.MachineThreadGroupWait(timeout, result == ValueKind.uint1, threadGetId, threadWaitMultiple);
            }
            else if (name == "threadJoinAll") emitter.MachineThreadJoinAll(threadGetId);
            else if (name == "threadCount") emitter.MachineThreadCount(threadGetId);
            else
            {
                MachineArgument(args[0], ValueKind.uint64, name);
                int token = emitter.NewSlot(); emitter.StoreSlot(token);
                if (name == "threadJoin") emitter.MachineThreadJoin(token, threadGetId);
                else if (name == "threadResult") emitter.MachineThreadResult(token, threadGetId, threadWait);
                else
                {
                    int timeout = -1; // threadReady is a zero-duration wait
                    if (name == "threadWait")
                    {
                        MachineArgument(args[1], ValueKind.uint32, name);
                        timeout = emitter.NewSlot(); emitter.StoreSlot(timeout);
                    }
                    emitter.MachineThreadWait(token, timeout, threadGetId, threadWait);
                }
            }
            return result;
        }

        private ValueKind EmitMachineIntrinsic(FunctionalExpression call)
        {
            string name = call.NativeName;
            var args = call.NativeArguments;
            if (CpuIntrinsic(name)) return EmitCpu(call);
            if (IsRawStructureIntrinsic(name)) return EmitRawStructureIntrinsic(call);
            if (IsArrayMemoryIntrinsic(name)) return EmitArrayMemoryIntrinsic(call);
            if (gcOps.Contains(name))
            {
                ValueKind gcKind = GcControlKind(name, args.Count);
                if (name == "gcSetThreshold") MachineArgument(args[0], ValueKind.uint64, name);
                emitter.GcControl(name, threadGetId);
                return gcKind;
            }
            if (sharedOps.ContainsKey(name)) return EmitShared(call);
            if (IsThreadIntrinsic(name)) return EmitThreadIntrinsic(call);
            if (IsSyncIntrinsic(name)) return EmitSyncIntrinsic(call);
            if (IsTcpIntrinsic(name)) return EmitTcpIntrinsic(call);
            if (IsUdpIntrinsic(name)) return EmitUdpIntrinsic(call);
            if (IsIpv6Intrinsic(name)) return EmitIpv6Intrinsic(call);
            if (IsMulticastIntrinsic(name)) return EmitMulticastIntrinsic(call);
            if (IsHttpsIntrinsic(name)) return EmitHttpsIntrinsic(call);
            if (NetAsyncOperation(name) >= 0) return EmitNetAsyncIntrinsic(call);
            if (TlsOperation(name) >= 0) return EmitTlsIntrinsic(call);
            if (IsClockIntrinsic(name))
            {
                if (args.Count != 0) throw BuiltinArity(name, 0);
                emitter.MachinePerformanceClock(name == "clockFrequency" ? clockFrequency : clockCounter,
                    name == "clockFrequency");
                return ValueKind.uint64;
            }
            ValueKind result = MachineResultKind(name, args.Count);
            if (emitter.HasWorkerMemory)
            {
                int memoryOp = WorkerMemoryOperation(name);
                if (memoryOp >= 0)
                {
                    EmitWorkerMemory(call, memoryOp);
                    return result;
                }
            }
            if (name.StartsWith(":", StringComparison.Ordinal))
            {
                string[] parts = name.Split('/');
                string sourceName = null;
                if (args.Count == 1)
                {
                    MachineArgument(args[0], result, parts[0]);
                    var rhs = args[0] as FunctionalExpression;
                    if (rhs != null && rhs.NativeName.StartsWith(":", StringComparison.Ordinal))
                        sourceName = rhs.NativeName;
                }
                emitter.DirectRegister(parts[0], parts.Length == 1 ? "" : parts[1], sourceName);
                return result;
            }
            if (name == "nativeRdtsc") { emitter.MachineTimestamp(); return result; }
            if (name == "atomicFence" || name == "cpuPause")
            {
                emitter.MachineSynchronization(name == "atomicFence"); return result;
            }
            string operation; int width, wordArity;
            if (TryFixedWordIntrinsic(name, out operation, out width, out wordArity))
            {
                ValueKind word = IntegerKind("uint" + width);
                if (operation.StartsWith("atomic", StringComparison.Ordinal))
                {
                    MachineArgument(args[0], ValueKind.uint64, name);
                    int address = emitter.NewSlot(); emitter.StoreSlot(address);
                    int first = -1, second = -1;
                    if (wordArity >= 2)
                    {
                        MachineArgument(args[1], word, name);
                        first = emitter.NewSlot(); emitter.StoreSlot(first);
                    }
                    if (wordArity == 3)
                    {
                        MachineArgument(args[2], word, name);
                        second = emitter.NewSlot(); emitter.StoreSlot(second);
                    }
                    emitter.MachineAtomic(operation, width, address, first, second);
                }
                else
                {
                    MachineArgument(args[0], word, name);
                    int countSlot = -1;
                    if (wordArity == 2)
                    {
                        int value = emitter.NewSlot(); emitter.StoreSlot(value);
                        MachineArgument(args[1], ValueKind.uint64, name);
                        countSlot = emitter.NewSlot(); emitter.StoreSlot(countSlot);
                        emitter.LoadSlot(value);
                    }
                    emitter.MachineWordBits(operation, width, countSlot);
                }
                return result;
            }
            if (name == "memLiveBytes" || name == "memLiveCount")
            { emitter.MachineMemoryStats(name == "memLiveCount"); return result; }
            if (name == "asm64")
            {
                var instructions = new List<string>();
                for (int i = 1; i < args.Count; i++)
                {
                    var literal = args[i] as ValueExpression;
                    var value = literal == null ? null : literal.NativeValue as StringValue;
                    if (value == null || string.IsNullOrWhiteSpace(value.ToString()))
                        throw new CompilerException("Native: asm64 instructions must be nonempty string literals.", 0);
                    instructions.Add(value.ToString());
                }
                MachineArgument(args[0], ValueKind.uint64, name);
                emitter.MachineAsm(instructions);
                return result;
            }
            if (name == "binOpen" || name == "binSize")
            {
                // Modes are deliberately restricted to the six binary CRT modes.
                string mode = "rb";
                if (name == "binOpen")
                {
                    var literal = args[1] as ValueExpression;
                    var value = literal == null ? null : literal.NativeValue as StringValue;
                    mode = value == null ? null : value.ToString();
                    if (mode != "rb" && mode != "wb" && mode != "ab" &&
                        mode != "r+b" && mode != "w+b" && mode != "a+b")
                        throw new CompilerException("Native: binOpen expects a literal binary file mode.", 0);
                }
                int path = EmitTextArgument(args[0], false);
                if (name == "binOpen") emitter.BinaryOpen(path, mode);
                else emitter.BinarySize(path);
                return result;
            }
            MachineArgument(args[0], ValueKind.uint64, name);
            if (name == "binClose" || name == "binFlush" || name == "binTell" ||
                name == "binSeek" || name == "binRead" || name == "binWrite")
            {
                int file = emitter.NewSlot(); emitter.StoreSlot(file);
                if (name == "binClose" || name == "binFlush") emitter.BinaryFinish(file, name == "binClose");
                else if (name == "binTell") emitter.BinaryTell(file);
                else
                {
                    MachineArgument(args[1], name == "binSeek" ? ValueKind.int64 : ValueKind.uint64, name);
                    int second = emitter.NewSlot(); emitter.StoreSlot(second);
                    MachineArgument(args[2], name == "binSeek" ? ValueKind.uint8 : ValueKind.uint64, name);
                    if (name == "binSeek") emitter.BinarySeek(file, second);
                    else emitter.BinaryTransfer(file, second, name == "binWrite");
                }
                return result;
            }
            if (name == "memBase" || name == "memSize" || name == "memRemaining")
                emitter.MachineMemoryQuery(name);
            else if (name == "memContains" || name == "memCheck")
            {
                int address = emitter.NewSlot(); emitter.StoreSlot(address);
                MachineArgument(args[1], ValueKind.uint64, name);
                emitter.MachineMemoryCheck(address, name == "memContains");
            }
            else if (name == "memSlice")
            {
                int address = emitter.NewSlot(); emitter.StoreSlot(address);
                MachineArgument(args[1], ValueKind.uint64, name);
                int offset = emitter.NewSlot(); emitter.StoreSlot(offset);
                MachineArgument(args[2], ValueKind.uint64, name);
                int count = emitter.NewSlot(); emitter.StoreSlot(count);
                emitter.MachineMemorySlice(address, offset, count);
            }
            else if (name == "ptrIndex" || name == "ptrCheckedIndex")
            {
                int address = emitter.NewSlot(); emitter.StoreSlot(address);
                MachineArgument(args[1], ValueKind.uint64, name);
                int index = emitter.NewSlot(); emitter.StoreSlot(index);
                MachineArgument(args[2], ValueKind.uint64, name);
                if (name == "ptrCheckedIndex") emitter.MachineCheckedPointerIndex(address, index);
                else emitter.MachinePointerIndex(address, index);
            }
            else if (name == "memAlloc") emitter.MachineAlloc();
            else if (name == "memFree") emitter.MachineFree();
            else if (name == "memRealloc" || name == "memClone")
            {
                int address = emitter.NewSlot(); emitter.StoreSlot(address);
                MachineArgument(args[1], ValueKind.uint64, name);
                if (name == "memRealloc") emitter.MachineRealloc(address);
                else emitter.MachineClone(address);
            }
            else if (name == "memCopy")
            {
                int destination = emitter.NewSlot(); emitter.StoreSlot(destination);
                MachineArgument(args[1], ValueKind.uint64, name);
                int source = emitter.NewSlot(); emitter.StoreSlot(source);
                MachineArgument(args[2], ValueKind.uint64, name);
                emitter.MachineCopy(destination, source);
            }
            else if (name == "memFill")
            {
                int destination = emitter.NewSlot(); emitter.StoreSlot(destination);
                MachineArgument(args[1], ValueKind.uint8, name);
                int value = emitter.NewSlot(); emitter.StoreSlot(value);
                MachineArgument(args[2], ValueKind.uint64, name);
                emitter.MachineFill(destination, value);
            }
            else if (name == "memReverse")
            {
                int address = emitter.NewSlot(); emitter.StoreSlot(address);
                MachineArgument(args[1], ValueKind.uint64, name);
                emitter.MachineReverse(address);
            }
            else if (name == "memCompare" || name == "memEqual" || name == "memFind" ||
                name == "memFindLast" || name == "memCount")
            {
                int address = emitter.NewSlot(); emitter.StoreSlot(address);
                bool scan = name == "memFind" || name == "memFindLast" || name == "memCount";
                MachineArgument(args[1], scan ? ValueKind.uint8 : ValueKind.uint64, name);
                int second = emitter.NewSlot(); emitter.StoreSlot(second);
                MachineArgument(args[2], ValueKind.uint64, name);
                if (scan) emitter.MachineScan(address, second, name);
                else emitter.MachineCompare(address, second, name == "memEqual");
            }
            else
            {
                bool store, bigEndian; ValueKind accessKind;
                if (!TryMemoryAccess(name, out store, out accessKind, out bigEndian))
                    throw new CompilerException("Native: unsupported machine intrinsic " + name, 0);
                if (!store) emitter.MachineLoad(IntegerBits(accessKind), !UnsignedInteger(accessKind), bigEndian);
                else
                {
                    int address = emitter.NewSlot(); emitter.StoreSlot(address);
                    MachineArgument(args[1], accessKind, name);
                    emitter.MachineStore(address, IntegerBits(accessKind), bigEndian);
                }
            }
            return result;
        }

        private static bool SupportsSizeOf(ValueKind kind)
        {
            return IsRuntimeNumericKind(kind) || kind == ValueKind.String || IsArrayKind(kind);
        }

        private static void ValidateSizeOf(ValueKind? kind)
        {
            if (kind.HasValue && !SupportsSizeOf(kind.Value))
                throw new CompilerException("Native: sizeof requires a numeric value, text, array or named structure.", 0);
        }

        private ValueKind InferSizeOf(FunctionalExpression call, Dictionary<string, ValueKind?> locals)
        {
            if (call.NativeArguments.Count != 1) throw BuiltinArity("sizeof", 1);
            Expression arg = call.NativeArguments[0];
            var structure = arg as VariableExpression;
            if (structure != null && !locals.ContainsKey(structure.NativeName))
            {
                string marker = StructureKey(structure.NativeName);
                if (locals.ContainsKey(marker))
                {
                    foreach (var pair in locals)
                        if (pair.Key != marker && pair.Key.StartsWith(marker, StringComparison.Ordinal))
                            ValidateSizeOf(pair.Value);
                    return ValueKind.uint64;
                }
                // Raw schema names refer to a compile-time layout, including alignment.
                RawLayout layout;
                if (rawDeclarations.ContainsKey(structure.NativeName) &&
                    rawLayouts.TryGetValue(structure.NativeName, out layout)) return ValueKind.uint64;
            }
            ValidateSizeOf(InferExpression(arg, locals));
            return ValueKind.uint64;
        }

        private void EmitSizeOfValue(ValueKind kind)
        {
            ValidateSizeOf(kind);
            if (kind == ValueKind.Number) emitter.LoadInteger(8);
            else if (IsSizedNumeric(kind))
                emitter.LoadInteger((ulong)(((IsSizedInteger(kind) ? IntegerBits(kind) : FloatBits(kind)) + 7) / 8));
            else if (kind == ValueKind.String) emitter.ArrayPayloadSize(6);
            else if (IsTypedArray(kind))
            {
                int rank = TypedRank(kind);
                if (rank == 1)
                    emitter.ArrayPayloadSize(TypedArrayTag(ElementKind(kind)));
                else
                {
                    // Typed multidimensional arrays are rectangular and have
                    // fixed, positive dimensions. Each uint1 row is separately packed.
                    int current = emitter.NewSlot(); emitter.StoreSlot(current);
                    int rows = emitter.NewSlot(); emitter.LoadInteger(1); emitter.StoreSlot(rows);
                    for (int i = 1; i < rank; i++)
                    {
                        emitter.LoadSlot(current); emitter.ArrayLength();
                        emitter.DoubleToSizedInteger(true, 64, false, "sizeof array dimension");
                        emitter.SizedBinary("*", rows, true); emitter.StoreSlot(rows);
                        emitter.LoadNumber(0); emitter.ArrayGet(current, 3); emitter.StoreSlot(current);
                    }
                    emitter.LoadSlot(current); emitter.ArrayPayloadSize(TypedArrayTag(ElementKind(kind)));
                    emitter.SizedBinary("*", rows, true);
                }
            }
            else if (IsArrayKind(kind)) emitter.ArrayPayloadSize(0);
            else throw new CompilerException("Native: sizeof requires a known storage type.", 0);
        }

        private void EmitSizeOfExpression(Expression arg)
        {
            var register = arg as FunctionalExpression;
            if (register != null && register.NativeName.StartsWith(":", StringComparison.Ordinal) &&
                register.NativeArguments.Count == 0)
            {
                EmitSizeOfValue(MachineResultKind(register.NativeName, 0));
                return;
            }
            if (!EmitRuntimeRead(arg, EmitSizeOfValue))
                EmitSizeOfValue(EmitExpression(arg));
        }

        private ValueKind EmitSizeOf(FunctionalExpression call)
        {
            if (call.NativeArguments.Count != 1) throw BuiltinArity("sizeof", 1);
            Expression arg = call.NativeArguments[0];
            var structure = arg as VariableExpression;
            if (structure != null && !assigned.Contains(structure.NativeName))
            {
                string marker = StructureKey(structure.NativeName);
                if (assigned.Contains(marker))
                {
                    int size = emitter.NewSlot(); emitter.LoadInteger(0); emitter.StoreSlot(size);
                    foreach (string key in assigned)
                    {
                        if (key == marker || !key.StartsWith(marker, StringComparison.Ordinal)) continue;
                        EmitSizeOfExpression(new StructureExpression(structure.NativeName, key.Substring(marker.Length)));
                        emitter.SizedBinary("+", size, true); emitter.StoreSlot(size);
                    }
                    emitter.LoadSlot(size);
                    return ValueKind.uint64;
                }
                RawLayout layout;
                if (rawDeclarations.ContainsKey(structure.NativeName) &&
                    rawLayouts.TryGetValue(structure.NativeName, out layout))
                {
                    emitter.LoadInteger((ulong)layout.Size);
                    return ValueKind.uint64;
                }
            }
            EmitSizeOfExpression(arg);
            return ValueKind.uint64;
        }

        private static ValueKind InferTextBuiltin(string name, int count, ValueKind? source)
        {
            if (name == "$textEncode") name = "encode";
            int arity = name == "$textView" || name == "encode" || name == "textChar" ? 2 : 1;
            if (count != arity) throw BuiltinArity(name, arity);
            if (source.HasValue)
            {
                bool requiresText = name == "encode" || name == "textLength" || name == "textChar";
                if (requiresText ? source.Value != ValueKind.String :
                    !IsByteArrayKind(source.Value) && source.Value != ValueKind.uint8)
                    throw new CompilerException("Native: " + name + " requires text or a rank-one uint8 array/scalar.", 0);
            }
            if (name == "encoding") return ValueKind.uint8;
            if (name == "textBytes") return TypedArrayKind(ValueKind.uint8);
            if (name == "textLength") return ValueKind.Number;
            return ValueKind.String;
        }

        private int EmitEncodingTarget(Expression arg)
        {
            var literal = arg as ValueExpression;
            var text = literal == null ? null : literal.NativeValue as StringValue;
            if (text != null)
            {
                byte id = TextEncoding.Id(text.ToString());
                if (id == 0) throw new CompilerException("Native: unknown text encoding.", 0);
                emitter.LoadInteger(id);
            }
            else
            {
                ValueKind kind = EmitExpression(arg);
                if (kind == ValueKind.String)
                {
                    emitter.TextToRawUtf8();
                    int raw = emitter.NewSlot(); emitter.StoreSlot(raw);
                    int result = emitter.NewSlot();
                    var done = new X64Emitter.Label();
                    foreach (string name in new[] { "ascii", "utf8", "utf16", "utf16le", "utf32", "utf32le", "cp1251", "cp1252", "koi8u" })
                    {
                        var next = new X64Emitter.Label();
                        emitter.LoadString(name);
                        int candidate = emitter.NewSlot(); emitter.StoreSlot(candidate);
                        emitter.StringCompare(ConditionalExpression.Operator.Equals, raw, candidate);
                        emitter.JumpIfFalse(next);
                        emitter.LoadInteger(TextEncoding.Id(name)); emitter.StoreSlot(result);
                        emitter.Jump(done);
                        emitter.Mark(next);
                    }
                    emitter.RuntimeFailure("unknown text encoding name");
                    emitter.Mark(done);
                    return result;
                }
                if (kind != ValueKind.Number && !IsSizedInteger(kind))
                    throw new CompilerException("Native: expected a text encoding name or integer ID.", 0);
                ConvertInteger(kind, ValueKind.uint8, false, "text encoding ID");
            }
            int slot = emitter.NewSlot(); emitter.StoreSlot(slot); return slot;
        }

        private ValueKind EmitTextBuiltin(FunctionalExpression call)
        {
            string name = call.NativeName == "$textEncode" ? "encode" : call.NativeName;
            var args = call.NativeArguments;
            InferTextBuiltin(name, args.Count, null);
            ValueKind sourceKind = EmitExpression(args[0]);
            ValueKind result = InferTextBuiltin(name, args.Count, sourceKind);
            if (sourceKind == ValueKind.uint8) emitter.ByteToTextArray();
            int source = emitter.NewSlot(); emitter.StoreSlot(source);
            if (name == "encoding")
            {
                emitter.LoadTextEncoding();
                return result;
            }
            if (name == "textLength" || name == "textChar")
            {
                emitter.TextToRawUtf8();
                if (name == "textLength") emitter.StringLength();
                else
                {
                    int raw = emitter.NewSlot(); emitter.StoreSlot(raw);
                    RequireArrayIndex(args[1]);
                    emitter.StringIndex(raw); emitter.RawUtf8ToText();
                }
                return result;
            }
            int id;
            if (name == "textBytes")
            {
                id = emitter.NewSlot(); emitter.LoadInteger(0); emitter.StoreSlot(id);
            }
            else
            {
                id = EmitEncodingTarget(args[1]);
                // Encoding zero is reserved for numeric arrays. The view
                // syntax always uses a valid literal ID; encode validates it.
            }
            emitter.LoadSlot(source);
            if (name == "encode") emitter.TranscodeText(id);
            else emitter.CopyTextBytes(id);
            return result;
        }

        private void EmitAlignmentArgument(Expression expression)
        {
            if (EmitRuntimeRead(expression, kind =>
            {
                if (kind != ValueKind.Number && !IsSizedInteger(kind))
                    emitter.RuntimeFailure("pointer alignment requires integral operands");
                else ConvertInteger(kind, ValueKind.uint64, false, "pointer alignment operand");
            })) return;
            ValueKind source = EmitExpression(expression);
            if (source != ValueKind.Number && !IsSizedInteger(source))
                throw new CompilerException("Native: pointer alignment requires integral operands.", 0);
            ConvertInteger(source, ValueKind.uint64, false, "pointer alignment operand");
        }

        private ValueKind EmitBuiltin(FunctionalExpression call, bool discardResult)
        {
            if (IsMachineIntrinsic(call.NativeName)) return EmitMachineIntrinsic(call);
            var args = call.NativeArguments;
            int pathArity = PathFunction.Arity(call.NativeName);
            if (pathArity >= 0)
            {
                if (args.Count != pathArity) throw BuiltinArity(call.NativeName, pathArity);
                int sourcePath = pathArity > 0 ? EmitTextArgument(args[0], false) : -1;
                int targetPath = pathArity > 1 ? EmitTextArgument(args[1], false) : -1;
                emitter.PathOperation(call.NativeName, sourcePath, targetPath, createDirectoryImport, removeDirectoryImport);
                return ValueKind.Number;
            }
            if (IsKernel32Function(call.NativeName))
            {
                if (!kernel32Imported)
                    throw new CompilerException("Native: kernel32.dll is not imported.", 0);
                int count = call.NativeName == "Sleep" ? 1 : 0;
                if (args.Count != count) throw BuiltinArity(call.NativeName, count);
                if (count == 1) RequireNumber(args[0]);
                emitter.Kernel32(call.NativeName);
                return ValueKind.Number;
            }
            switch (call.NativeName)
            {
                case "sizeof": return EmitSizeOf(call);
                case "$textView": case "$textEncode": case "encode": case "encoding": case "textBytes": case "textLength": case "textChar":
                    return EmitTextBuiltin(call);
                case "parallelMap":
                    if (args.Count != 3) throw BuiltinArity(call.NativeName, 3);
                    string mapWorker = ForeignSignature.CallbackName(args[0]);
                    int maxWorkers = ParallelMapMaximum(args[2]);
                    RequireArray(args[1]);
                    int mapInput = emitter.NewSlot(); emitter.StoreSlot(mapInput);
                    RequireNumber(args[2]);
                    int workerCount = emitter.CheckParallelMapWorkers();
                    emitter.LoadSlot(mapInput); emitter.ArrayLength(); emitter.NewArray();
                    int mapOutput = emitter.NewSlot(); emitter.StoreSlot(mapOutput);
                    emitter.ParallelMap(parallelMapEntries[mapWorker], createWork, submitWork, waitWork, closeWork,
                        mapInput, mapOutput, workerCount, maxWorkers);
                    emitter.LoadSlot(mapOutput); return ValueKind.Array;
                case "parallelPair":
                    if (args.Count != 3) throw BuiltinArity(call.NativeName, 3);
                    string worker = ForeignSignature.CallbackName(args[0]);
                    int firstInput = emitter.NewSlot();
                    int firstResult = emitter.NewSlot(); // adjacent to firstInput: worker context
                    int secondInput = emitter.NewSlot();
                    int secondResult = emitter.NewSlot();
                    RequireNumber(args[1]); emitter.StoreSlot(firstInput);
                    RequireNumber(args[2]); emitter.StoreSlot(secondInput);
                    emitter.ParallelPair(parallelEntries[worker], specializations[Signature(worker, new[] { ValueKind.Number })].Entry,
                        createWork, submitWork, waitWork, closeWork, firstInput, secondInput, secondResult);
                    // The worker is joined. Only the original thread allocates the result.
                    emitter.LoadNumber(2); emitter.NewArray();
                    int pairArray = emitter.NewSlot(); emitter.StoreSlot(pairArray);
                    int pairIndex = emitter.NewSlot();
                    emitter.LoadNumber(0); emitter.StoreSlot(pairIndex); emitter.ArraySet(pairArray, pairIndex, firstResult);
                    emitter.LoadNumber(1); emitter.StoreSlot(pairIndex); emitter.ArraySet(pairArray, pairIndex, secondResult);
                    emitter.LoadSlot(pairArray); return ValueKind.Array;
                case "sin": case "cos": case "tan": case "toNum":
                    if (args.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    ValueKind conversionKind = EmitExpression(args[0]);
                    if (conversionKind == ValueKind.String) { emitter.TextToRawUtf8(); emitter.StringToNumber(); }
                    else if (!IsNumericKind(conversionKind) && !IsSizedFloat(conversionKind))
                        throw new CompilerException("Native: a number or numeric string is required.", 0);
                    if (call.NativeName != "toNum") emitter.MathUnary(call.NativeName);
                    return ValueKind.Number;
                case "utf16Decode":
                    if (args.Count != 2) throw BuiltinArity(call.NativeName, 2);
                    ValueKind utf16Kind = EmitExpression(args[0]);
                    if (!IsByteArrayKind(utf16Kind) && utf16Kind != ValueKind.Array)
                        throw new CompilerException("Native: utf16Decode requires a byte array.", 0);
                    int utf16Array = emitter.NewSlot(); emitter.StoreSlot(utf16Array);
                    RequireArrayIndex(args[1]); emitter.DecodeUtf16(utf16Array, IsByteArrayKind(utf16Kind));
                    emitter.RawUtf8ToText();
                    return ValueKind.String;
                case "input":
                    if (args.Count != 0) throw BuiltinArity(call.NativeName, 0);
                    emitter.ReadLine(); emitter.RawUtf8ToText();
                    return ValueKind.String;
                case "readf": case "existsFile": case "writef": case "del":
                case "appendText": case "copy": case "move":
                    string fileOperation = call.NativeName;
                    bool twoArguments = fileOperation == "appendText" || fileOperation == "copy" || fileOperation == "move";
                    if (args.Count != (twoArguments ? 2 : 1)) throw BuiltinArity(fileOperation, twoArguments ? 2 : 1);
                    if (fileOperation != "readf" && fileOperation != "existsFile" && !discardResult)
                        throw new CompilerException("Native: '" + fileOperation + "' returns no value; use it as a statement.", 0);
                    int path = EmitTextArgument(args[0], false);
                    int other = twoArguments ? EmitTextArgument(args[1], fileOperation == "appendText") : -1;
                    switch (fileOperation)
                    {
                        case "readf": emitter.FileRead(path); emitter.RawUtf8ToText(); return ValueKind.String;
                        case "existsFile": emitter.FileExists(path); break;
                        case "writef": emitter.FileWrite(path, -1, false); break;
                        case "appendText": emitter.FileWrite(path, other, true); break;
                        case "copy": case "move": emitter.FileTransfer(path, other, fileOperation == "copy"); break;
                        case "del": emitter.FileDelete(path); break;
                    }
                    return ValueKind.Number;
                case "ptrAlignDown": case "ptrAlignUp":
                    if (args.Count != 2) throw BuiltinArity(call.NativeName, 2);
                    EmitAlignmentArgument(args[0]);
                    int addressSlot = emitter.NewSlot(); emitter.StoreSlot(addressSlot);
                    EmitAlignmentArgument(args[1]);
                    emitter.PointerAlign(addressSlot, call.NativeName == "ptrAlignUp");
                    return ValueKind.uint64;
                case "band": case "bor": case "bxor": case "bshl": case "bshr": case "bnot":
                    var bitwise = BitwiseBuiltinExpression(call);
                    if (discardResult && EmitRuntimeRead(bitwise, kind => { })) return ValueKind.Number;
                    return EmitExpression(bitwise);
                case "gcCollect":
                    if (args.Count != 0) throw BuiltinArity(call.NativeName, 0);
                    emitter.GcCollect();
                    return ValueKind.Number;
                case "gcLiveBytes":
                    if (args.Count != 0) throw BuiltinArity(call.NativeName, 0);
                    emitter.GcLiveBytes();
                    return ValueKind.Number;
                case "addToArr":
                    if (args.Count != 2) throw BuiltinArity(call.NativeName, 2);
                    if (discardResult) throw new CompilerException("Native: assign the result of addToArr to the array.", 0);
                    return EmitArrayAppend(args);
                case FunctionalExpression.ArrayLiteral:
                    var slots = new List<int>();
                    var tags = new List<int>();
                    ValueKind literalKind = LiteralKind(call);
                    ValueKind? elementKind = call.LiteralRank == 1
                        ? (ValueKind?)ElementKind(literalKind) : null;
                    var elementKinds = new List<ValueKind>();
                    var taggedElements = new List<RuntimeCell>();
                    foreach (Expression arg in args)
                    {
                        RuntimeCell captured = null;
                        ValueKind argKind;
                        if (elementKind.HasValue && !IsStableRuntimeBoolean(arg) && TryEmitRuntimeValue(arg, out captured))
                            argKind = ValueKind.RuntimeNumeric;
                        else argKind = EmitExpression(arg);
                        int slot = emitter.NewSlot();
                        if (captured == null) emitter.StoreSlot(slot);
                        slots.Add(slot);
                        elementKinds.Add(argKind);
                        taggedElements.Add(captured);
                    }
                    // Evaluate all arguments before conversions, as in the interpreter.
                    for (int i = 0; i < slots.Count; i++)
                    {
                        if (elementKind.HasValue)
                        {
                            if (taggedElements[i] != null)
                                EmitRuntimeCases(taggedElements[i], "typed array initializer", kind => ConvertTyped(kind, elementKind.Value, false, "typed array initializer"));
                            else
                            {
                                emitter.LoadSlot(slots[i]);
                                ConvertTyped(elementKinds[i], elementKind.Value, false, "typed array initializer");
                            }
                            emitter.StoreSlot(slots[i]);
                            tags.Add(TypedArrayTag(elementKind.Value));
                        }
                        else if (call.LiteralRank > 1)
                        {
                            if (elementKinds[i] != IndexedKind(literalKind, 1))
                                throw new CompilerException("Native: incorrect typed array child.", 0);
                            tags.Add(3); // Traced child reference. Only leaf arrays are packed.
                        }
                        else tags.Add(ArrayTag(elementKinds[i]));
                    }
                    emitter.LoadNumber(args.Count);
                    emitter.NewArray(elementKind.HasValue ? TypedArrayTag(elementKind.Value) : 0);
                    int array = emitter.NewSlot();
                    emitter.StoreSlot(array);
                    if (slots.Count != 0)
                    {
                        int index = emitter.NewSlot();
                        for (int i = 0; i < slots.Count; i++)
                        {
                            emitter.LoadNumber(i);
                            emitter.StoreSlot(index);
                            emitter.ArraySet(array, index, slots[i], tags[i]);
                        }
                    }
                    emitter.LoadSlot(array);
                    return literalKind;
                case "stringToArray":
                    if (args.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    ConvertToText(EmitExpression(args[0]));
                    emitter.StringToArray();
                    return ValueKind.StringArray;
                case "len":
                    if (args.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    ValueKind lengthKind = EmitExpression(args[0]);
                    if (IsArrayKind(lengthKind) || lengthKind == ValueKind.String) emitter.ArrayLength();
                    else
                    {
                        ConvertToText(lengthKind);
                        emitter.StringLength();
                    }
                    return ValueKind.Number;
                case "arrGet": case "arrGetString": case "arrGetArray":
                    if (args.Count < 2)
                        throw new CompilerException("Native: array getter expects array and index(es).", 0);
                    ValueKind result = call.NativeName == "arrGetString" ? ValueKind.String :
                        call.NativeName == "arrGetArray" ? ValueKind.Array : ValueKind.Number;
                    return EmitIndexedCall(args, false, result, call.NativeName);
                case "arrSet":
                    if (args.Count < 3)
                        throw new CompilerException("Native: array setter expects array, index(es), value.", 0);
                    return EmitIndexedCall(args, true, ValueKind.Number, call.NativeName);
                case "dims": case "shape":
                    if (args.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    ValueKind shapeKind = EmitExpression(args[0]);
                    shapeKind = ArrayStorageKind(shapeKind);
                    if (!IsTypedArray(shapeKind)) throw new CompilerException("Native: dims/shape currently require a typed array.", 0);
                    EmitTypedShape(TypedRank(shapeKind));
                    return ValueKind.Array;
                default:
                    throw new CompilerException("Native: unknown or unsupported function '" + call.NativeName + "'.", 0);
            }
        }

        private static int ArrayTag(ValueKind kind)
        {
            if (IsClosureKind(kind))
                throw ClosureError("storing functions in ordinary STL arrays is not supported yet.");
            if (kind == ValueKind.Null || IsSizedNumeric(kind) || IsTypedArray(kind))
                throw new CompilerException("Native: use a typed first numeric element for typed arrays; inserting typed arrays into legacy arrays and null elements are not supported.", 0);
            return kind == ValueKind.Number ? 1 : kind == ValueKind.String ? 2 : 3;
        }

        // Evaluate all call arguments before walking the array, matching the
        // interpreter's function-call evaluation order.
        private ValueKind EmitIndexedCall(IList<Expression> args, bool set, ValueKind result, string name)
        {
            ValueKind arrayKind = ArrayStorageKind(EmitExpression(args[0]));
            if (!IsArrayKind(arrayKind)) throw new CompilerException("Native: an array is required.", 0);
            bool typed = IsTypedArray(arrayKind);
            ValueKind target = typed ? TypedAccessKind(arrayKind, args.Count - (set ? 2 : 1), set, name) : result;
            int current = emitter.NewSlot(); emitter.StoreSlot(current);
            var indices = new List<int>();
            for (int i = 1; i < args.Count - (set ? 1 : 0); i++)
            {
                RequireArrayIndex(args[i]);
                int index = emitter.NewSlot(); emitter.StoreSlot(index); indices.Add(index);
            }
            int value = -1;
            if (set)
            {
                Expression rhs = args[args.Count - 1];
                if (typed && EmitRuntimeRead(rhs, kind => ConvertTyped(kind, target, false, "typed array element")))
                    result = target;
                else
                {
                    result = EmitExpression(rhs);
                    if (typed) { ConvertTyped(result, target, false, "typed array element"); result = target; }
                }
                value = emitter.NewSlot(); emitter.StoreSlot(value);
            }
            for (int i = 0; i < indices.Count - 1; i++)
            {
                emitter.LoadSlot(indices[i]); emitter.ArrayGet(current, 3); emitter.StoreSlot(current);
            }
            int last = indices[indices.Count - 1];
            if (typed) result = target;
            int tag = typed ? (IsTypedArray(result) ? 3 : TypedArrayTag(result)) : ArrayTag(result);
            if (set)
            {
                emitter.ArraySet(current, last, value, tag);
                emitter.LoadSlot(value);
            }
            else { emitter.LoadSlot(last); emitter.ArrayGet(current, tag); }
            return result;
        }

        private static ValueKind ArrayAppendKind(ValueKind kind)
        {
            if (kind == ValueKind.Array || (IsTypedArray(kind) && TypedRank(kind) == 1))
                return kind;
            throw new CompilerException("Native: addToArr requires an ordinary array or a rank-one numeric typed array.", 0);
        }

        // The caller assigns the returned array. Keep both arrays rooted while
        // copying. A rank-one typed array retains its packed element kind.
        private ValueKind EmitArrayAppend(IList<Expression> args)
        {
            ValueKind kind = ArrayAppendKind(EmitExpression(args[0]));
            int source = emitter.NewSlot(); emitter.StoreSlot(source);
            if (IsTypedArray(kind))
            {
                ValueKind element = ElementKind(kind);
                int packedTag = TypedArrayTag(element);
                if (!EmitRuntimeRead(args[1], sourceKind => ConvertTyped(sourceKind, element, false, "typed array append")))
                    ConvertTyped(EmitExpression(args[1]), element, false, "typed array append");
                int appended = emitter.NewSlot(); emitter.StoreSlot(appended);
                emitter.LoadSlot(source); emitter.ArrayLength();
                int count = emitter.NewSlot(); emitter.StoreSlot(count);
                emitter.LoadNumber(1); emitter.Binary("+", count); emitter.NewArray(packedTag);
                int grown = emitter.NewSlot(); emitter.StoreSlot(grown);
                emitter.CopyArrayPrefix(source, grown, count, packedTag);
                emitter.ArraySet(grown, count, appended, packedTag);
                emitter.LoadSlot(grown);
                return kind;
            }
            int tag = ArrayTag(EmitExpression(args[1]));
            int item = emitter.NewSlot(); emitter.StoreSlot(item);
            emitter.LoadSlot(source); emitter.ArrayLength();
            int length = emitter.NewSlot(); emitter.StoreSlot(length);
            emitter.LoadNumber(1); emitter.Binary("+", length); emitter.NewArray();
            int result = emitter.NewSlot(); emitter.StoreSlot(result);
            int index = emitter.NewSlot(); emitter.LoadNumber(0); emitter.StoreSlot(index);
            int value = emitter.NewSlot();
            var loop = new X64Emitter.Label();
            var end = new X64Emitter.Label();
            emitter.Mark(loop);
            emitter.LoadSlot(length); emitter.Compare(ConditionalExpression.Operator.LT, index);
            emitter.JumpIfFalse(end);
            emitter.LoadSlot(index); emitter.ArrayGet(source, tag); emitter.StoreSlot(value);
            emitter.ArraySet(result, index, value, tag);
            emitter.LoadNumber(1); emitter.Binary("+", index); emitter.StoreSlot(index);
            emitter.Jump(loop); emitter.Mark(end);
            emitter.ArraySet(result, length, item, tag);
            emitter.LoadSlot(result);
            return ValueKind.Array;
        }

        // Typed dimensions are positive and rectangular. Read one child per
        // level to build the ordinary numeric shape array; no leaf conversion.
        private void EmitTypedShape(int rank)
        {
            int current = emitter.NewSlot(); emitter.StoreSlot(current);
            emitter.LoadNumber(rank); emitter.NewArray();
            int shape = emitter.NewSlot(); emitter.StoreSlot(shape);
            int index = emitter.NewSlot(), length = emitter.NewSlot();
            for (int i = 0; i < rank; i++)
            {
                emitter.LoadSlot(current); emitter.ArrayLength(); emitter.StoreSlot(length);
                emitter.LoadNumber(i); emitter.StoreSlot(index);
                emitter.ArraySet(shape, index, length);
                if (i + 1 < rank)
                { emitter.LoadNumber(0); emitter.ArrayGet(current, 3); emitter.StoreSlot(current); }
            }
            emitter.LoadSlot(shape);
        }

        private ValueKind EmitArrayComprehension(ArrayComprehensionExpression expression)
        {
            // Evaluate the initializer in the surrounding scope, then shadow
            // the loop variable with an independent temporary local slot.
            ValueKind counterKind = EmitExpression(expression.Initial);
            if (!IsComprehensionCounter(counterKind))
                throw new CompilerException("Native: array comprehension requires a numeric loop variable.", 0);
            int counter = emitter.NewSlot();
            emitter.StoreSlot(counter);
            FlowState outer = CaptureFlow();
            ClosureBox shadowedBox;
            boxes.TryGetValue(expression.Variable, out shadowedBox);
            boxes.Remove(expression.Variable);
            variables[expression.Variable] = counter;
            kinds[expression.Variable] = counterKind;
            assigned.Add(expression.Variable);
            uncertain.Remove(expression.Variable);
            try
            {
                int array = emitter.NewSlot();
                int count = emitter.NewSlot();
                int capacity = emitter.NewSlot();
                emitter.LoadNumber(0); emitter.StoreSlot(count);
                emitter.LoadNumber(8); emitter.StoreSlot(capacity);

                // Allocation code is placed after the loop body. Its jump
                // executes first, once the selected element kind is known.
                var allocate = new X64Emitter.Label();
                var test = new X64Emitter.Label();
                var end = new X64Emitter.Label();
                emitter.Jump(allocate);
                emitter.Mark(test);
                int conditionSlots = emitter.SlotCount;
                RequireCondition(expression.Condition);
                emitter.ClearTemporariesSince(conditionSlots);
                emitter.JumpIfFalse(end);

                emitter.LoadNumber(1); emitter.Binary("+", count);
                emitter.CheckArraySize(); // maximum ten million elements
                int iterationSlots = emitter.SlotCount;
                ValueKind elementKind = EmitExpression(expression.Selector);
                ValueKind arrayKind = ComprehensionArrayKind(elementKind);
                int packedTag = IsSizedNumeric(elementKind) ? TypedArrayTag(elementKind) : 0;
                int elementTag = IsTypedArray(elementKind) ? 3 : packedTag == 0 ? ArrayTag(elementKind) : packedTag;
                int element = emitter.NewSlot(); emitter.StoreSlot(element);

                // Grow geometrically. The selected value and old array stay
                // rooted across allocation; copy only the initialized prefix.
                var grow = new X64Emitter.Label();
                emitter.LoadSlot(capacity);
                emitter.Compare(ConditionalExpression.Operator.LT, count);
                emitter.JumpIfFalse(grow);
                var append = new X64Emitter.Label();
                emitter.Jump(append);
                emitter.Mark(grow);
                emitter.LoadNumber(2); emitter.Binary("*", capacity);
                emitter.StoreSlot(capacity);
                emitter.LoadNumber(10000000);
                emitter.Compare(ConditionalExpression.Operator.GT, capacity);
                var capped = new X64Emitter.Label();
                emitter.JumpIfFalse(capped);
                emitter.LoadNumber(10000000); emitter.StoreSlot(capacity);
                emitter.Mark(capped);
                emitter.LoadSlot(capacity); emitter.NewArray(packedTag);
                int grown = emitter.NewSlot(); emitter.StoreSlot(grown);
                emitter.CopyArrayPrefix(array, grown, count, packedTag);
                emitter.LoadSlot(grown); emitter.StoreSlot(array);
                emitter.Mark(append);

                emitter.ArraySet(array, count, element, elementTag);
                emitter.ClearTemporariesSince(iterationSlots);
                emitter.LoadNumber(1); emitter.Binary("+", count); emitter.StoreSlot(count);

                int stepSlots = emitter.SlotCount;
                ValueKind stepKind = EmitExpression(expression.Increment.NativeExpression);
                ValidateComprehensionUpdate(counterKind, stepKind, expression.Increment.NativeExpression);
                if (IsSizedNumeric(counterKind) && stepKind != counterKind)
                    ConvertTyped(stepKind, counterKind, false, "array comprehension update");
                emitter.StoreSlot(counter);
                emitter.ClearTemporariesSince(stepSlots);
                emitter.Jump(test);

                emitter.Mark(allocate);
                emitter.LoadSlot(capacity); emitter.NewArray(packedTag);
                emitter.StoreSlot(array);
                emitter.Jump(test);
                emitter.Mark(end);
                emitter.SetArrayLogicalLength(array, count);
                emitter.LoadSlot(array);
                return arrayKind;
            }
            finally
            {
                RestoreFlow(outer);
                if (shadowedBox != null) boxes[expression.Variable] = shadowedBox;
            }
        }

        private static CompilerException BuiltinArity(string name, int count)
        {
            return new CompilerException("Native: '" + name + "' expects " + count + " argument(s).", 0);
        }

        private void LoadArrayVariable(string name)
        {
            int offset;
            if (!assigned.Contains(name) || !variables.TryGetValue(name, out offset))
                throw new CompilerException("Native: variable '" + name + "' is not definitely assigned.", 0);
            if (!IsArrayKind(ArrayStorageKind(kinds[name])))
                throw new CompilerException("Native: '" + name + "' is not an array.", 0);
            LoadNamedValue(name, offset);
        }

        private void EmitArraySet(Expression index, Expression value, ValueKind arrayKind)
        {
            arrayKind = ArrayStorageKind(arrayKind);
            // Save the reference before evaluating index/value; these may call functions.
            int arraySlot = emitter.NewSlot();
            emitter.StoreSlot(arraySlot);
            RequireArrayIndex(index);
            int indexSlot = emitter.NewSlot();
            emitter.StoreSlot(indexSlot);
            int tag;
            if (IsTypedArray(arrayKind))
            {
                ValueKind target = TypedAccessKind(arrayKind, 1, true, "arrSet");
                if (!EmitRuntimeRead(value, kind => ConvertTyped(kind, target, false, "typed array element")))
                    ConvertTyped(EmitExpression(value), target, false, "typed array element");
                tag = TypedArrayTag(target);
            }
            else tag = ArrayTag(EmitExpression(value));
            int valueSlot = emitter.NewSlot();
            emitter.StoreSlot(valueSlot);
            emitter.ArraySet(arraySlot, indexSlot, valueSlot, tag);
        }

        private void EmitWrite(Expression expression, bool newline)
        {
            if (emitter.Target != NativeTarget.Windows)
            {
                EmitFirmwareWrite(expression, newline);
                return;
            }
            if (EmitRuntimeRead(expression, kind => EmitWriteKind(kind, newline))) return;
            EmitWriteKind(EmitExpression(expression), newline);
        }

        private void EmitWriteKind(ValueKind kind, bool newline)
        {
            if (IsClosureKind(kind)) { emitter.LoadString("<lambda>"); emitter.Write(newline, true); return; }
            if (IsArrayKind(kind))
                throw new CompilerException("Native: direct array output is not supported; output an element or len(array).", 0);
            if (IsSizedInteger(kind)) { emitter.WriteSizedInteger(newline, UnsignedInteger(kind)); return; }
            if (kind == ValueKind.Null || kind == ValueKind.String) ConvertToText(kind);
            emitter.Write(newline, kind == ValueKind.String || kind == ValueKind.Null);
        }

        private void EmitStatement(Statement statement)
        {
            int first = emitter.SlotCount;
            EmitStatementCore(statement);
            // Blocks already clear their individual statements. Control-flow
            // exits can leave temporary roots until the next join or return;
            // that only conservatively retains a bounded number of objects.
            if (!(statement is BlockStatement)) emitter.ClearTemporariesSince(first);
        }

        private int NamedSlot(string name, ValueKind kind)
        {
            Dictionary<ValueKind, int> locations;
            if (!namedSlots.TryGetValue(name, out locations))
            {
                locations = new Dictionary<ValueKind, int>();
                namedSlots.Add(name, locations);
            }
            ValueKind encoding = IsSizedNumeric(kind) ? kind : ValueKind.Number;
            int slot;
            if (!locations.TryGetValue(encoding, out slot))
            {
                slot = IsSizedNumeric(kind) ? emitter.NewPackedVariableSlot(TypedArrayTag(kind)) : emitter.NewVariableSlot();
                locations.Add(encoding, slot);
            }
            return slot;
        }

        private static void RecordKind(Dictionary<string, HashSet<ValueKind>> map, string name, ValueKind kind)
        {
            HashSet<ValueKind> values;
            if (!map.TryGetValue(name, out values))
            {
                values = new HashSet<ValueKind>();
                map.Add(name, values);
            }
            values.Add(kind);
        }

        private void StoreNamedValue(string name, ValueKind kind, bool explicitChange = true)
        {
            foreach (LoopFlow loop in loopFlows)
            {
                if (loop.Entry.Assigned.Contains(name)) continue;
                if (!assigned.Contains(name) && !explicitChange) RecordKind(loop.FirstOrdinary, name, kind);
                if (IsProtectedKind(kind)) RecordKind(loop.ProtectedWrites, name, kind);
            }
            if (StoreBoxedValue(name, kind)) return;
            int slot = NamedSlot(name, kind);
            // The old ordinary pointer slot must not retain an object after a
            // numeric retype. This MOV leaves the expression result intact.
            int root;
            if (namedSlots[name].TryGetValue(ValueKind.Number, out root) && root != slot)
                emitter.ClearNamedRoot(root);
            variables[name] = slot;
            kinds[name] = kind;
            emitter.StoreSlot(slot);
            assigned.Add(name);
            uncertain.Remove(name);
        }

        private RuntimeCell GetRuntimeCell(string name)
        {
            RuntimeCell cell;
            if (!runtimeCells.TryGetValue(name, out cell))
            {
                cell = new RuntimeCell
                {
                    Payload = emitter.NewPackedVariableSlot(TypedArrayTag(ValueKind.int64)),
                    Tag = emitter.NewPackedVariableSlot(TypedArrayTag(ValueKind.uint8))
                };
                runtimeCells.Add(name, cell);
            }
            return cell;
        }

        private bool TryRuntimeName(Expression expression, out string name)
        {
            var variable = expression as VariableExpression;
            var field = expression as StructureExpression;
            name = variable != null ? variable.NativeName : field != null ? FieldKey(field.NativeStructureName, field.NativeFieldName) : null;
            ValueKind kind;
            return name != null && assigned.Contains(name) && kinds.TryGetValue(name, out kind) && kind == ValueKind.RuntimeNumeric;
        }

        // XMM0 contains the raw representation of the particular case on entry.
        // Every emitted case reaches the common continuation or terminates.
        private void EmitRuntimeCases(string name, Action<ValueKind> body)
        {
            EmitRuntimeCases(GetRuntimeCell(name), name, body);
        }

        private void EmitRuntimeCases(RuntimeCell cell, string name, Action<ValueKind> body)
        {
            var end = new X64Emitter.Label();
            for (int i = 0; i <= TypedKindCount; i++)
            {
                ValueKind kind = i == 0 ? ValueKind.Number : (ValueKind)((int)ValueKind.uint1 + i - 1);
                if (cell.PossibleKinds != null && !cell.PossibleKinds.Contains(kind)) continue;
                var next = new X64Emitter.Label();
                emitter.JumpIfTagDiffers(cell.Tag, (ulong)kind, next);
                emitter.LoadSlot(cell.Payload);
                emitter.EmitScratchCase(() => body(kind));
                emitter.Jump(end);
                emitter.Mark(next);
            }
            emitter.RuntimeFailure("invalid runtime numeric tag for '" + name + "'");
            emitter.Mark(end);
        }

        // A runtime expression has an independently evaluated payload and tag.
        // Fixed operands do not need a tag dispatch; nested expressions store
        // their result before the next operand is evaluated.
        private sealed class NumericOperand
        {
            internal RuntimeCell Cell;
            internal ValueKind? FixedKind;
        }

        private RuntimeCell NewRuntimeTemporary()
        {
            return new RuntimeCell { Payload = emitter.NewSlot(), Tag = emitter.NewSlot(), PossibleKinds = new HashSet<ValueKind>() };
        }

        private bool IsKnownText(Expression expression)
        {
            var ternary = expression as TernaryExpression;
            if (ternary != null)
                return IsKnownText(ternary.WhenTrue) && IsKnownText(ternary.WhenFalse);
            var literal = expression as ValueExpression;
            if (literal != null) return literal.NativeValue is StringValue;
            var variable = expression as VariableExpression;
            var field = expression as StructureExpression;
            string name = variable != null ? variable.NativeName : field != null ? FieldKey(field.NativeStructureName, field.NativeFieldName) : null;
            ValueKind kind;
            if (name != null) return assigned.Contains(name) && kinds.TryGetValue(name, out kind) && kind == ValueKind.String;
            var index = expression as ArrayAccesExpression;
            if (index != null) return kinds.TryGetValue(index.NativeVariable, out kind) && kind == ValueKind.StringArray;
            var binary = expression as BinaryExpression;
            if (binary != null) return binary.NativeOperator == "+" && (IsKnownText(binary.NativeLeft) || IsKnownText(binary.NativeRight));
            var call = expression as FunctionalExpression;
            return call != null && (call.NativeName == "input" || call.NativeName == "readf" || call.NativeName == "utf16Decode" || call.NativeName == "arrGetString" || call.NativeName == "$textView" || call.NativeName == "$textEncode" || call.NativeName == "encode" || call.NativeName == "textChar");
        }

        private bool ContainsRuntimeNumeric(Expression expression)
        {
            string name;
            if (TryRuntimeName(expression, out name)) return true;
            var bitwiseCall = BitwiseBuiltinExpression(expression as FunctionalExpression);
            if (bitwiseCall != null) return ContainsRuntimeNumeric(bitwiseCall);
            var binary = expression as BinaryExpression;
            if (binary != null) return !IsKnownText(binary) && (ContainsRuntimeNumeric(binary.NativeLeft) || ContainsRuntimeNumeric(binary.NativeRight));
            var comparison = expression as ConditionalExpression;
            if (comparison != null) return ContainsRuntimeNumeric(comparison.NativeLeft) || ContainsRuntimeNumeric(comparison.NativeRight);
            var unary = expression as UnaryExpression;
            return unary != null && ContainsRuntimeNumeric(unary.NativeOperand);
        }

        private NumericOperand CaptureNumericOperand(Expression expression)
        {
            RuntimeCell captured;
            if (TryEmitRuntimeValue(expression, out captured)) return new NumericOperand { Cell = captured };
            var cell = NewRuntimeTemporary();
            ValueKind kind = EmitExpression(expression);
            if (kind != ValueKind.Number && !IsSizedNumeric(kind))
                throw new CompilerException("Native: runtime numeric expression requires numeric operands.", 0);
            emitter.StoreSlot(cell.Payload);
            return new NumericOperand { Cell = cell, FixedKind = kind };
        }

        private void EmitOperandCases(NumericOperand operand, Action<ValueKind> body)
        {
            if (operand.FixedKind.HasValue)
            {
                emitter.LoadSlot(operand.Cell.Payload);
                emitter.EmitScratchCase(() => body(operand.FixedKind.Value));
            }
            else EmitRuntimeCases(operand.Cell, "numeric expression", body);
        }

        private bool EmitRuntimeRead(Expression expression, Action<ValueKind> body)
        {
            RuntimeCell result;
            if (!TryEmitRuntimeValue(expression, out result)) return false;
            EmitRuntimeCases(result, "numeric expression", body);
            return true;
        }

        private bool TryEmitRuntimeValue(Expression expression, out RuntimeCell cell)
        {
            cell = null;
            var bitwiseCall = BitwiseBuiltinExpression(expression as FunctionalExpression);
            if (bitwiseCall != null) expression = bitwiseCall;
            if (!ContainsRuntimeNumeric(expression)) return false;
            // Capture result storage outside all alternative dispatch scopes.
            RuntimeCell result = NewRuntimeTemporary();
            string name;
            if (TryRuntimeName(expression, out name)) SnapshotRuntimeCell(GetRuntimeCell(name), result);
            else
            {
                var binary = expression as BinaryExpression;
                var comparison = expression as ConditionalExpression;
                var unary = expression as UnaryExpression;
                if (binary != null || comparison != null)
                {
                    string operation = binary == null ? null : binary.NativeOperator;
                    if (binary != null && !IsBitwiseOperator(operation) && operation != "+" && operation != "-" && operation != "*" && operation != "/")
                        throw new CompilerException("Native: unsupported runtime numeric binary operator.", 0);
                    NumericOperand left = CaptureNumericOperand(binary != null ? binary.NativeLeft : comparison.NativeLeft);
                    NumericOperand right = CaptureNumericOperand(binary != null ? binary.NativeRight : comparison.NativeRight);
                    int scratch = emitter.NewSlot();
                    EmitOperandCases(left, l => EmitOperandCases(right, r =>
                    {
                        ValueKind kind;
                        bool success = binary != null
                            ? EmitRuntimeBinary(operation, l, r, left.Cell.Payload, right.Cell.Payload, scratch, out kind)
                            : EmitRuntimeComparison(comparison.NativeOperator, l, r, left.Cell.Payload, right.Cell.Payload, scratch, out kind);
                        if (success) StoreRuntimePayload(result, kind);
                    }));
                }
                else if (unary != null)
                {
                    NumericOperand operand = CaptureNumericOperand(unary.NativeOperand);
                    EmitOperandCases(operand, kind =>
                    {
                        if (unary.NativeOperator == '!')
                        {
                            EmitTruth(kind); emitter.LogicalNot();
                            emitter.DoubleToSizedInteger(true, 1, false, "logical result");
                            StoreRuntimePayload(result, ValueKind.uint1);
                        }
                        else if (unary.NativeOperator == '-')
                        {
                            if (IsSizedInteger(kind)) emitter.SizedNegate(UnsignedInteger(kind));
                            else emitter.Negate();
                            if (IsSizedNumeric(kind)) ConvertTyped(kind, kind, false, "negation of " + kind);
                            StoreRuntimePayload(result, kind);
                        }
                        else if (unary.NativeOperator == '~' && !IsSizedFloat(kind))
                        {
                            EmitBitwiseNot(kind);
                            StoreRuntimePayload(result, kind);
                        }
                        else emitter.RuntimeFailure("runtime numeric unary operator is not supported for this type");
                    });
                }
                else throw new CompilerException("Native: unsupported runtime numeric expression.", 0);
            }
            cell = result;
            return true;
        }

        private static bool IncompatibleIntegers(ValueKind left, ValueKind right)
        {
            return (left == ValueKind.uint64 && !UnsignedInteger(IntegerOperand(right))) ||
                (right == ValueKind.uint64 && !UnsignedInteger(IntegerOperand(left)));
        }

        private bool EmitRuntimeBinary(string operation, ValueKind left, ValueKind right, int leftRaw, int rightRaw,
            int scratch, out ValueKind result)
        {
            result = ValueKind.Number;
            if (IsBitwiseOperator(operation))
            {
                if (IsSizedFloat(left) || IsSizedFloat(right))
                {
                    emitter.RuntimeFailure("bitwise operations require integers");
                    return false;
                }
                if (!IsShift(operation) && IncompatibleIntegers(left, right))
                {
                    emitter.RuntimeFailure("mixing uint64 with signed integers requires an explicit conversion");
                    return false;
                }
                emitter.LoadSlot(leftRaw); emitter.StoreSlot(scratch);
                emitter.LoadSlot(rightRaw);
                result = EmitBitwise(operation, left, right, scratch);
                return true;
            }
            if (IsSizedFloat(left) || IsSizedFloat(right))
            {
                result = PromoteFloat(left, right);
                emitter.LoadSlot(leftRaw); ConvertToFloatOperand(left, false, "left floating operand"); emitter.StoreSlot(scratch);
                emitter.LoadSlot(rightRaw); ConvertToFloatOperand(right, false, "right floating operand");
                emitter.Binary(operation, scratch);
                ConvertTyped(result, result, false, "arithmetic result of " + result);
            }
            else if (IsSizedInteger(left) || IsSizedInteger(right))
            {
                if (IncompatibleIntegers(left, right))
                {
                    emitter.RuntimeFailure("mixing uint64 with signed integers requires an explicit conversion");
                    return false;
                }
                result = PromoteSized(left, right);
                emitter.LoadSlot(leftRaw); ConvertInteger(left, result, false, "left integer operand"); emitter.StoreSlot(scratch);
                emitter.LoadSlot(rightRaw); ConvertInteger(right, result, false, "right integer operand");
                emitter.SizedBinary(operation, scratch, UnsignedInteger(result));
                ConvertInteger(result, result, false, "arithmetic result of " + result);
            }
            else
            {
                emitter.LoadSlot(leftRaw); emitter.StoreSlot(scratch);
                emitter.LoadSlot(rightRaw); emitter.Binary(operation, scratch);
            }
            return true;
        }

        private bool EmitRuntimeComparison(ConditionalExpression.Operator operation, ValueKind left, ValueKind right,
            int leftRaw, int rightRaw, int scratch, out ValueKind result)
        {
            // Comparisons and logical operations involving runtime values have
            // a stable uint1 result, irrespective of the selected input tags.
            result = ValueKind.uint1;
            if (operation == ConditionalExpression.Operator.And || operation == ConditionalExpression.Operator.Or)
            {
                emitter.LoadSlot(leftRaw); EmitTruth(left); emitter.StoreSlot(scratch);
                emitter.LoadSlot(rightRaw); EmitTruth(right); emitter.Compare(operation, scratch);
            }
            else if (IsSizedFloat(left) || IsSizedFloat(right))
            {
                emitter.LoadSlot(leftRaw); ConvertToFloatOperand(left, false, "left floating comparison operand"); emitter.StoreSlot(scratch);
                emitter.LoadSlot(rightRaw); ConvertToFloatOperand(right, false, "right floating comparison operand");
                emitter.Compare(operation, scratch);
            }
            else if (IsSizedInteger(left) || IsSizedInteger(right))
            {
                if (IncompatibleIntegers(left, right))
                {
                    emitter.RuntimeFailure("mixing uint64 with signed integers requires an explicit conversion");
                    return false;
                }
                ValueKind promoted = PromoteSized(left, right);
                emitter.LoadSlot(leftRaw); ConvertInteger(left, promoted, false, "left integer comparison operand"); emitter.StoreSlot(scratch);
                emitter.LoadSlot(rightRaw); ConvertInteger(right, promoted, false, "right integer comparison operand");
                emitter.SizedCompare(operation, scratch, UnsignedInteger(promoted));
                return true;
            }
            else
            {
                emitter.LoadSlot(leftRaw); emitter.StoreSlot(scratch);
                emitter.LoadSlot(rightRaw); emitter.Compare(operation, scratch);
            }
            emitter.DoubleToSizedInteger(true, 1, false, "comparison result");
            return true;
        }

        private void SnapshotRuntimeCell(RuntimeCell source, RuntimeCell destination)
        {
            emitter.LoadSlot(source.Payload); emitter.StoreSlot(destination.Payload);
            emitter.LoadSlot(source.Tag); emitter.StoreSlot(destination.Tag);
            if (destination.PossibleKinds != null)
                destination.PossibleKinds = source.PossibleKinds == null ? null : new HashSet<ValueKind>(source.PossibleKinds);
        }

        private void StoreRuntimePayload(RuntimeCell cell, ValueKind kind)
        {
            if (cell.PossibleKinds != null) cell.PossibleKinds.Add(kind);
            emitter.StoreSlot(cell.Payload);
            emitter.LoadInteger((ulong)kind);
            emitter.StoreSlot(cell.Tag);
        }

        private void EmitNamedAssignment(string name, Expression expression)
        {
            bool explicitChange = SizedTypes.AllowsTypeChange(expression);
            ValueKind previous;
            bool existing = assigned.Contains(name) && kinds.TryGetValue(name, out previous);
            // C# definite-assignment analysis does not correlate the boolean.
            previous = existing ? kinds[name] : ValueKind.Number;
            // Comparisons and logical NOT have a statically known result kind.
            // Other runtime expressions carry a tag through assignments.
            RuntimeCell source;
            if (!IsStableRuntimeBoolean(expression) && TryEmitRuntimeValue(expression, out source))
            {
                if (boxes.ContainsKey(name))
                    throw ClosureError("explicitly convert runtime-typed numeric assignments to captured variable '" + name + "'.");
                if (uncertain.Contains(name) && !explicitChange)
                    throw new CompilerException("Native: explicitly reset uncertain variable '" + name + "'.", 0);
                if (existing && previous == ValueKind.String && !explicitChange)
                    throw new CompilerException("Native: '" + name + "' has string type; use an explicit numeric prefix to change it.", 0);
                if (existing && IsSizedNumeric(previous) && !explicitChange)
                {
                    EmitRuntimeCases(source, name, kind =>
                    {
                        ConvertTyped(kind, previous, false, "variable or field '" + name + "' (" + previous + ")");
                        emitter.StoreSlot(variables[name]);
                    });
                }
                else if (existing && previous == ValueKind.RuntimeNumeric && !explicitChange)
                {
                    RuntimeCell destination = GetRuntimeCell(name);
                    // RHS is already snapshotted; inspect the destination only
                    // after evaluating the entire expression, including calls.
                    EmitRuntimeCases(destination, name, target =>
                        EmitRuntimeCases(source, "assignment source", kind =>
                        {
                            if (target != ValueKind.Number)
                                ConvertTyped(kind, target, false, "variable or field '" + name + "' (" + target + ")");
                            StoreRuntimePayload(destination, target == ValueKind.Number ? kind : target);
                        }));
                }
                else
                {
                    RuntimeCell destination = GetRuntimeCell(name);
                    SnapshotRuntimeCell(source, destination);
                    int root;
                    Dictionary<ValueKind, int> locations;
                    if (namedSlots.TryGetValue(name, out locations) && locations.TryGetValue(ValueKind.Number, out root))
                        emitter.ClearNamedRoot(root);
                    foreach (LoopFlow loop in loopFlows)
                    {
                        if (loop.Entry.Assigned.Contains(name)) continue;
                        if (!assigned.Contains(name) && !explicitChange) RecordKind(loop.FirstOrdinary, name, ValueKind.RuntimeNumeric);
                        RecordKind(loop.ProtectedWrites, name, ValueKind.RuntimeNumeric);
                    }
                    variables[name] = destination.Payload; kinds[name] = ValueKind.RuntimeNumeric;
                    assigned.Add(name); uncertain.Remove(name);
                }
                return;
            }
            ValueKind next = EmitExpression(expression);
            if (existing && previous == ValueKind.RuntimeNumeric && !explicitChange)
            {
                if (!IsRuntimeNumericKind(next) || next == ValueKind.RuntimeNumeric)
                    throw new CompilerException("Native: runtime numeric assignment requires a numeric value or an explicit type change.", 0);
                int rhs = emitter.NewSlot();
                emitter.StoreSlot(rhs); // evaluate RHS once before inspecting the target tag
                RuntimeCell cell = GetRuntimeCell(name);
                EmitRuntimeCases(name, target =>
                {
                    emitter.LoadSlot(rhs);
                    if (target != ValueKind.Number)
                        ConvertTyped(next, target, false, "variable or field '" + name + "' (" + target + ")");
                    StoreRuntimePayload(cell, target == ValueKind.Number ? next : target);
                });
                return;
            }
            next = PreserveAssignedKind(name, next, expression);
            StoreNamedValue(name, next, explicitChange);
        }

        private void EmitStructure(StructAssigmentStatement structure)
        {
            if (returnTarget != null || controlDepth != 0)
                throw StructureError("structures and enums must be declared outside functions and control flow.");
            string marker = StructureKey(structure.NativeName);
            if (assigned.Contains(marker)) throw StructureError("duplicate structure '" + structure.NativeName + "'.");
            var slots = new List<int>();
            var types = new List<ValueKind>();
            foreach (string field in structure.NativeFields)
            {
                ValueKind fieldKind = EmitExpression(structure.NativeInitializers[field]);
                types.Add(fieldKind);
                int slot = emitter.NewSlot();
                emitter.StoreSlot(slot);
                slots.Add(slot);
            }
            // Temporary roots keep early initializers live across calls/GC in later ones.
            assigned.Add(marker);
            for (int i = 0; i < slots.Count; i++)
            {
                emitter.LoadSlot(slots[i]);
                StoreNamedValue(FieldKey(structure.NativeName, structure.NativeFields[i]), types[i]);
            }
        }

        private void EmitStatementCore(Statement statement)
        {
            var block = statement as BlockStatement;
            if (block != null)
            {
                foreach (Statement child in block.NativeStatements)
                {
                    EmitStatement(child);
                    if (!FlowFallsThrough(child)) break;
                }
                return;
            }
            var returned = statement as ReturnStatement;
            if (returned != null)
            {
                if (returnTarget == null)
                    throw new CompilerException("Native: return outside a function.", 0);
                if (!FitsClosure(EmitExpression(returned.NativeExpression), activeReturnKind))
                    throw new CompilerException("Native: inconsistent function return type.", 0);
                emitter.Jump(returnTarget);
                return;
            }
            var callStatement = statement as FunctionalStatement;
            if (callStatement != null)
            {
                var standaloneCall = callStatement.NativeFunction as FunctionalExpression;
                if (standaloneCall != null) EmitCall(standaloneCall, true);
                else EmitExpression(callStatement.NativeFunction);
                return;
            }
            if (statement is FunctionDefineStatement)
                throw new CompilerException("Native: functions must be declared at top level.", 0);
            var arrayAssignment = statement as ArrayAssigmentStatement;
            if (arrayAssignment != null)
            {
                LoadArrayVariable(arrayAssignment.NativeVariable);
                EmitArraySet(arrayAssignment.NativeIndex, arrayAssignment.NativeExpression, kinds[arrayAssignment.NativeVariable]);
                return;
            }
            var structure = statement as StructAssigmentStatement;
            if (structure != null) { EmitStructure(structure); return; }
            var fieldAssignment = statement as StructValueAssigmentStatement;
            if (fieldAssignment != null)
            {
                if (returnTarget != null || !assigned.Contains(StructureKey(fieldAssignment.NativeStructureName)))
                    throw StructureError("structure '" + fieldAssignment.NativeStructureName + "' is not definitely declared in this scope.");
                string key = FieldKey(fieldAssignment.NativeStructureName, fieldAssignment.NativeFieldName);
                EmitNamedAssignment(key, fieldAssignment.NativeExpression);
                return;
            }
            var assignment = statement as AssigmentStatement;
            if (assignment != null)
            {
                string name = assignment.NativeVariable;
                EmitNamedAssignment(name, assignment.NativeExpression);
                return;
            }
            var write = statement as WriteStatement;
            if (write != null)
            {
                EmitWrite(write.NativeExpression, false);
                return;
            }
            var writeLine = statement as WriteLineStatement;
            if (writeLine != null)
            {
                EmitWrite(writeLine.NativeExpression, true);
                return;
            }
            var conditional = statement as IfStatement;
            if (conditional != null)
            {
                EmitIf(conditional);
                return;
            }
            var whileLoop = statement as WhileStatement;
            if (whileLoop != null)
            {
                EmitLoop(whileLoop.NativeCondition, whileLoop.NativeBody, null, false);
                return;
            }
            var doLoop = statement as DoWhileStatement;
            if (doLoop != null)
            {
                EmitLoop(doLoop.NativeCondition, doLoop.NativeBody, null, true);
                return;
            }
            var forLoop = statement as ForStatement;
            if (forLoop != null)
            {
                EmitStatement(forLoop.NativeInitialization);
                EmitLoop(forLoop.NativeCondition, forLoop.NativeBody, forLoop.NativeIncrement, false);
                return;
            }
            if (statement is BreakStatement || statement is ContinueStatement)
            {
                if (breakTargets.Count == 0)
                    throw new CompilerException("Native MVP: break/continue outside a loop.", 0);
                if (statement is BreakStatement)
                {
                    var exit = new FlowExit { State = CaptureFlow(), Label = new X64Emitter.Label() };
                    loopFlows.Peek().BreakExits.Add(exit);
                    emitter.ClearTemporariesSince(0);
                    emitter.Jump(exit.Label);
                }
                else
                {
                    RequireLoopEdge(loopFlows.Peek(), "continue");
                    emitter.ClearTemporariesSince(0);
                    emitter.Jump(continueTargets.Peek());
                }
                return;
            }
            throw Unsupported(statement);
        }

        private FlowState CaptureFlow()
        {
            return new FlowState
            {
                Assigned = new HashSet<string>(assigned, StringComparer.Ordinal),
                Uncertain = new HashSet<string>(uncertain, StringComparer.Ordinal),
                Kinds = new Dictionary<string, ValueKind>(kinds, StringComparer.Ordinal),
                Slots = new Dictionary<string, int>(variables, StringComparer.Ordinal)
            };
        }

        private void RestoreFlow(FlowState state)
        {
            assigned = new HashSet<string>(state.Assigned, StringComparer.Ordinal);
            uncertain.Clear(); uncertain.UnionWith(state.Uncertain);
            kinds.Clear(); foreach (var pair in state.Kinds) kinds.Add(pair.Key, pair.Value);
            variables.Clear(); foreach (var pair in state.Slots) variables.Add(pair.Key, pair.Value);
        }

        private static bool MayBeProtected(FlowState state, string name)
        {
            ValueKind kind;
            return state.Uncertain.Contains(name) || (state.Assigned.Contains(name) &&
                state.Kinds.TryGetValue(name, out kind) && (IsProtectedKind(kind) || IsClosureKind(kind)));
        }

        private void JoinFlows(IList<FlowState> paths)
        {
            assigned.Clear(); uncertain.Clear(); kinds.Clear(); variables.Clear();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (FlowState path in paths) { names.UnionWith(path.Assigned); names.UnionWith(path.Uncertain); }
            foreach (string name in names)
            {
                ValueKind first;
                bool firstKind = paths[0].Kinds.TryGetValue(name, out first);
                bool allAssigned = true, allSame = true, allNumeric = true, allCallable = true, mayProtect = false;
                ValueKind? callableKind = null;
                foreach (FlowState path in paths)
                {
                    ValueKind kind;
                    bool hasKind = path.Kinds.TryGetValue(name, out kind);
                    allAssigned &= path.Assigned.Contains(name);
                    allSame &= hasKind == firstKind && (!hasKind || kind == first);
                    allNumeric &= hasKind && IsRuntimeNumericKind(kind);
                    allCallable &= hasKind && IsClosureKind(kind);
                    if (hasKind && IsClosureKind(kind))
                        callableKind = callableKind.HasValue ? UnionClosures(callableKind.Value, kind) : kind;
                    mayProtect |= MayBeProtected(path, name);
                }
                if (allAssigned && allSame)
                {
                    assigned.Add(name);
                    if (firstKind) { kinds.Add(name, first); variables.Add(name, paths[0].Slots[name]); }
                }
                else if (allAssigned && allCallable)
                {
                    assigned.Add(name); kinds.Add(name, callableKind.Value); variables.Add(name, paths[0].Slots[name]);
                }
                else if (allAssigned && allNumeric)
                {
                    assigned.Add(name);
                    kinds.Add(name, ValueKind.RuntimeNumeric);
                    variables.Add(name, GetRuntimeCell(name).Payload);
                }
                else if (mayProtect) uncertain.Add(name);
            }
        }

        // Must be emitted on the predecessor edge, not at the common label:
        // only the slot belonging to the actually executed branch is valid.
        private void MaterializeRuntimeJoin(FlowState predecessor)
        {
            foreach (var pair in kinds)
            {
                if (pair.Value != ValueKind.RuntimeNumeric) continue;
                ValueKind from = predecessor.Kinds[pair.Key];
                if (from == ValueKind.RuntimeNumeric) continue; // same canonical cell
                emitter.LoadSlot(predecessor.Slots[pair.Key]);
                StoreRuntimePayload(GetRuntimeCell(pair.Key), from);
            }
        }

        private void EmitIf(IfStatement conditional)
        {
            var otherwise = new X64Emitter.Label();
            var thenExit = new X64Emitter.Label();
            var end = new X64Emitter.Label();
            int firstConditionSlot = emitter.SlotCount;
            RequireCondition(conditional.NativeCondition);
            emitter.ClearTemporariesSince(firstConditionSlot);
            emitter.JumpIfFalse(otherwise);
            var before = CaptureFlow();
            controlDepth++;
            EmitStatement(conditional.NativeThen);
            var thenState = CaptureFlow();
            bool thenLive = FlowFallsThrough(conditional.NativeThen);
            emitter.Jump(thenExit);
            emitter.Mark(otherwise);
            RestoreFlow(before);
            if (conditional.NativeElse != null) EmitStatement(conditional.NativeElse);
            bool elseLive = conditional.NativeElse == null || FlowFallsThrough(conditional.NativeElse);
            var elseState = CaptureFlow();
            if (thenLive && elseLive) JoinFlows(new[] { thenState, elseState });
            else if (thenLive) RestoreFlow(thenState);
            else if (elseLive) RestoreFlow(elseState);
            else RestoreFlow(before); // no reachable continuation
            if (elseLive) MaterializeRuntimeJoin(elseState);
            emitter.Jump(end);
            emitter.Mark(thenExit);
            if (thenLive) MaterializeRuntimeJoin(thenState);
            controlDepth--;
            emitter.Mark(end);
        }

        private void RequireLoopEdge(LoopFlow loop, string edge)
        {
            foreach (string name in loop.Entry.Assigned)
            {
                ValueKind expected, actual;
                if (!loop.Entry.Kinds.TryGetValue(name, out expected)) continue; // structure marker
                bool available = assigned.Contains(name) && kinds.TryGetValue(name, out actual);
                actual = available ? kinds[name] : ValueKind.Number;
                if (available && expected == ValueKind.RuntimeNumeric && IsRuntimeNumericKind(actual))
                {
                    if (actual != ValueKind.RuntimeNumeric)
                    {
                        emitter.LoadSlot(variables[name]);
                        StoreRuntimePayload(GetRuntimeCell(name), actual);
                    }
                    continue;
                }
                if (!available || actual != expected)
                    throw new CompilerException("Native: '" + name + "' must restore type " + expected +
                        " before loop " + edge + ". Runtime-varying loop types are not supported yet.", 0);
            }
        }

        private void EmitLoop(Expression condition, Statement body, Statement increment, bool postTest)
        {
            var test = new X64Emitter.Label();
            var start = new X64Emitter.Label();
            var next = new X64Emitter.Label();
            var normalExit = new X64Emitter.Label();
            var end = new X64Emitter.Label();
            var loop = new LoopFlow { Entry = CaptureFlow() };
            controlDepth++;
            loopFlows.Push(loop);
            breakTargets.Push(end);
            continueTargets.Push(next);
            if (!postTest)
            {
                emitter.Mark(test);
                int firstConditionSlot = emitter.SlotCount;
                RequireCondition(condition);
                emitter.ClearTemporariesSince(firstConditionSlot);
                emitter.JumpIfFalse(normalExit);
            }
            emitter.Mark(start);
            EmitStatement(body);
            if (FlowFallsThrough(body)) RequireLoopEdge(loop, "body exit");
            emitter.Mark(next);
            // Continue and normal body exit agree with the entry types. A
            // variable created in the body is not definitely assigned here.
            RestoreFlow(loop.Entry);
            if (increment != null) EmitStatement(increment);
            RequireLoopEdge(loop, "back edge");
            RestoreFlow(loop.Entry);
            if (postTest)
            {
                int firstConditionSlot = emitter.SlotCount;
                RequireCondition(condition);
                emitter.ClearTemporariesSince(firstConditionSlot);
                emitter.JumpIfFalse(normalExit);
                emitter.Jump(start);
            }
            else emitter.Jump(test);
            continueTargets.Pop();
            breakTargets.Pop();
            loopFlows.Pop();
            controlDepth--;
            var paths = new List<FlowState> { loop.Entry };
            foreach (FlowExit exit in loop.BreakExits) paths.Add(exit.State);
            JoinFlows(paths);
            emitter.Mark(normalExit);
            MaterializeRuntimeJoin(loop.Entry);
            emitter.Jump(end);
            foreach (FlowExit exit in loop.BreakExits)
            {
                emitter.Mark(exit.Label);
                MaterializeRuntimeJoin(exit.State);
                emitter.Jump(end);
            }
            emitter.Mark(end);
            // A new name can retain a protected type from an earlier iteration.
            // Reject an implicit first write that could change that type.
            foreach (var pair in loop.ProtectedWrites)
            {
                HashSet<ValueKind> first;
                if (loop.FirstOrdinary.TryGetValue(pair.Key, out first))
                    foreach (ValueKind initial in first)
                        foreach (ValueKind previous in pair.Value)
                            if (initial != previous)
                                throw new CompilerException("Native: initialize loop variable '" + pair.Key +
                                    "' with an explicit type on every path before changing its type.", 0);
                if (!assigned.Contains(pair.Key)) uncertain.Add(pair.Key);
            }
        }

        // Fold only arithmetic that is exact in binary64 for any rounding mode.
        // Leave overflow, fractional results, NaN and zero-producing arithmetic
        // to the original runtime instructions (including signed zero).
        private static bool TryExactInteger(double value, out long integer)
        {
            const double limit = 9007199254740991d;
            integer = 0;
            if (!(value >= -limit && value <= limit) || value != Math.Truncate(value)) return false;
            integer = (long)value;
            return true;
        }

        private static bool TryFoldNumber(Expression expression, out double value)
        {
            value = 0;
            var literal = expression as ValueExpression;
            if (literal != null)
            {
                var number = literal.NativeValue as DoubleValue;
                if (number == null) return false;
                value = number.ToDouble();
                return true;
            }
            var unary = expression as UnaryExpression;
            double operand;
            if (unary != null && unary.NativeOperator == '-' && TryFoldNumber(unary.NativeOperand, out operand))
            {
                value = BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(operand) ^ long.MinValue);
                return true;
            }
            var binary = expression as BinaryExpression;
            if (binary == null) return false;
            string op = binary.NativeOperator;
            if (op != "+" && op != "-" && op != "*" && op != "/") return false;
            double left, right;
            long a, b, result;
            if (!TryFoldNumber(binary.NativeLeft, out left) || !TryExactInteger(left, out a) ||
                !TryFoldNumber(binary.NativeRight, out right) || !TryExactInteger(right, out b)) return false;
            try
            {
                checked
                {
                    switch (op)
                    {
                        case "+": result = a + b; break;
                        case "-": result = a - b; break;
                        case "*": result = a * b; break;
                        default:
                            if (b == 0 || a % b != 0) return false;
                            result = a / b; break;
                    }
                }
            }
            catch (OverflowException) { return false; }
            const long limit = 9007199254740991L;
            if (result == 0 || result < -limit || result > limit) return false;
            value = (double)result;
            return true;
        }

        // This shortcut is only used after the left expression is emitted, so
        // its calls and other side effects cannot be reordered with the read.
        private bool TryRightNumberSlot(Expression expression, out int slot)
        {
            slot = 0;
            var variable = expression as VariableExpression;
            if (variable == null) return false;
            string name = variable.NativeName;
            return !boxes.ContainsKey(name) && assigned.Contains(name) && variables.TryGetValue(name, out slot) && kinds[name] == ValueKind.Number;
        }

        // XMM0 contains binary64 or the raw bits of a string/array pointer.
        private bool IsStableRuntimeBoolean(Expression expression)
        {
            var unary = expression as UnaryExpression;
            return (expression is ConditionalExpression || (unary != null && unary.NativeOperator == '!')) && ContainsRuntimeNumeric(expression);
        }

        private ValueKind EmitTernary(TernaryExpression expression)
        {
            var otherwise = new X64Emitter.Label();
            var end = new X64Emitter.Label();

            // Evaluate the condition once. Execute exactly one value branch;
            // both paths produce the selected raw value in XMM0.
            int conditionSlots = emitter.SlotCount;
            RequireCondition(expression.Condition);
            emitter.ClearTemporariesSince(conditionSlots);
            emitter.JumpIfFalse(otherwise);

            int trueSlots = emitter.SlotCount;
            ValueKind trueKind = EmitExpression(expression.WhenTrue);
            emitter.ClearTemporariesSince(trueSlots);
            emitter.Jump(end);

            emitter.Mark(otherwise);
            int falseSlots = emitter.SlotCount;
            ValueKind falseKind = EmitExpression(expression.WhenFalse);
            emitter.ClearTemporariesSince(falseSlots);
            if (IsClosureKind(trueKind) && IsClosureKind(falseKind))
            {
                emitter.Mark(end); return UnionClosures(trueKind, falseKind);
            }
            if (trueKind != falseKind)
                throw new CompilerException("Native: ternary results must have the same type (" +
                    trueKind + " versus " + falseKind + "). Use explicit conversions.", 0);
            emitter.Mark(end);
            return trueKind;
        }

        private ValueKind EmitExpression(Expression expression)
        {
            var lambda = expression as LambdaExpression;
            if (lambda != null) return EmitLambda(lambda);
            var ternary = expression as TernaryExpression;
            if (ternary != null) return EmitTernary(ternary);
            if (IsStableRuntimeBoolean(expression))
            {
                RuntimeCell result;
                TryEmitRuntimeValue(expression, out result);
                emitter.LoadSlot(result.Payload);
                return ValueKind.uint1;
            }
            var explicitInteger = expression as ExplicitTypeExpression;
            if (explicitInteger != null) return EmitExplicitNumber(explicitInteger);
            double folded;
            if (TryFoldNumber(expression, out folded))
            {
                emitter.LoadNumber(folded);
                return ValueKind.Number;
            }
            var comprehension = expression as ArrayComprehensionExpression;
            if (comprehension != null) return EmitArrayComprehension(comprehension);
            var call = expression as FunctionalExpression;
            if (call != null)
            {
                return EmitCall(call);
            }
            var arrayAccess = expression as ArrayAccesExpression;
            if (arrayAccess != null)
            {
                string name = arrayAccess.NativeVariable;
                int offset;
                if (!assigned.Contains(name) || !variables.TryGetValue(name, out offset))
                    throw new CompilerException("Native: variable '" + name + "' is not definitely assigned.", 0);
                ValueKind kind = kinds[name];
                if (IsClosureKind(kind)) throw ClosureError("a function value cannot be indexed.");
                if (IsNumericKind(kind) || IsSizedNumeric(kind) || kind == ValueKind.RuntimeNumeric)
                    throw new CompilerException("Native: numeric/null indexing is not supported.", 0);
                LoadNamedValue(name, offset);
                int arraySlot = emitter.NewSlot();
                emitter.StoreSlot(arraySlot);
                RequireArrayIndex(arrayAccess.NativeIndex);
                if (IsTypedArray(kind))
                {
                    ValueKind element = IndexedKind(kind, 1);
                    emitter.ArrayGet(arraySlot, IsTypedArray(element) ? 3 : TypedArrayTag(element));
                    return element;
                }
                if (kind == ValueKind.String)
                {
                    emitter.ArrayGet(arraySlot, 6);
                    return ValueKind.uint8;
                }
                if (kind == ValueKind.StringArray)
                {
                    emitter.ArrayGet(arraySlot, 2);
                    return ValueKind.String;
                }
                emitter.ArrayGet(arraySlot);
                return ValueKind.Number;
            }
            var literal = expression as ValueExpression;
            if (literal != null)
            {
                var number = literal.NativeValue as DoubleValue;
                if (number != null)
                {
                    emitter.LoadNumber(number.ToDouble());
                    return ValueKind.Number;
                }
                var str = literal.NativeValue as StringValue;
                if (str != null)
                {
                    emitter.LoadTextLiteral(str.Bytes, str.EncodingId);
                    return ValueKind.String;
                }
                if (literal.NativeValue is NullValue)
                {
                    emitter.LoadNumber(0);
                    return ValueKind.Null;
                }
                throw new CompilerException("Native MVP: unsupported literal type " +
                    (literal.NativeValue == null ? "null" : literal.NativeValue.GetType().Name) + ".", 0);
            }
            var field = expression as StructureExpression;
            if (field != null)
            {
                string key = FieldKey(field.NativeStructureName, field.NativeFieldName);
                int slot;
                if (!assigned.Contains(key) || !variables.TryGetValue(key, out slot))
                    throw StructureError("field '" + key + "' is not definitely assigned.");
                if (kinds[key] == ValueKind.RuntimeNumeric)
                    throw new CompilerException("Native: use an explicit numeric conversion for runtime-typed field '" + key + "' in this expression.", 0);
                emitter.LoadSlot(slot);
                return kinds[key];
            }
            var variable = expression as VariableExpression;
            if (variable != null)
            {
                string name = variable.NativeName;
                if (uncertain.Contains(name))
                    throw new CompilerException("Native: type of '" + name + "' depends on control flow; explicitly reassign it before reading.", 0);
                int offset;
                if (!assigned.Contains(name) || !variables.TryGetValue(name, out offset))
                {
                    ValueKind callable;
                    if (EmittedCallable(name, out callable)) { LoadCallable(name); return callable; }
                    FunctionDefineStatement reference;
                    if (functions.TryGetValue(name, out reference)) return EmitNamedFunctionClosure(reference);
                    throw new CompilerException("Native MVP: variable '" + name + "' is not definitely assigned.", 0);
                }
                if (kinds[name] == ValueKind.RuntimeNumeric)
                    throw new CompilerException("Native: use an explicit numeric conversion for runtime-typed '" + name + "' in this expression.", 0);
                LoadNamedValue(name, offset);
                return kinds[name];
            }
            var binary = expression as BinaryExpression;
            if (binary != null)
            {
                if (CpuPointerMath(binary, null, activeCpuInfo))
                {
                    EmitPointerMath(binary);
                    return ValueKind.uint64;
                }
                string operation = binary.NativeOperator;
                bool bitwise = IsBitwiseOperator(operation);
                if (!bitwise && operation != "+" && operation != "-" && operation != "*" && operation != "/")
                    throw new CompilerException("Native MVP: unsupported binary operator '" + operation + "'.", 0);
                if (operation == "+" && IsKnownText(binary) &&
                    (ContainsRuntimeNumeric(binary.NativeLeft) || ContainsRuntimeNumeric(binary.NativeRight)))
                {
                    if (!EmitRuntimeRead(binary.NativeLeft, ConvertToText)) ConvertToText(EmitExpression(binary.NativeLeft));
                    int leftText = emitter.NewSlot(); emitter.StoreSlot(leftText);
                    if (!EmitRuntimeRead(binary.NativeRight, ConvertToText)) ConvertToText(EmitExpression(binary.NativeRight));
                    int rightText = emitter.NewSlot(); emitter.StoreSlot(rightText);
                    emitter.StringConcat(leftText, rightText); emitter.RawUtf8ToText();
                    return ValueKind.String;
                }
                ValueKind left = EmitExpression(binary.NativeLeft);
                if (IsClosureKind(left)) throw ClosureError("a callable is not a numeric or string operand.");
                if (!bitwise && left == ValueKind.Number)
                {
                    double constant;
                    int rightVariable;
                    if (TryFoldNumber(binary.NativeRight, out constant))
                    {
                        emitter.BinaryConstant(operation, constant);
                        return ValueKind.Number;
                    }
                    if (TryRightNumberSlot(binary.NativeRight, out rightVariable))
                    {
                        emitter.BinaryRightSlot(operation, rightVariable);
                        return ValueKind.Number;
                    }
                }
                int temporary = emitter.NewSlot();
                emitter.StoreSlot(temporary);
                ValueKind right = EmitExpression(binary.NativeRight);
                if (IsClosureKind(right)) throw ClosureError("a callable is not a numeric or string operand.");
                if (bitwise) return EmitBitwise(operation, left, right, temporary);
                if ((IsSizedFloat(left) || IsSizedFloat(right)) && left != ValueKind.String && right != ValueKind.String)
                {
                    ValueKind promoted = PromoteFloat(left, right);
                    ConvertToFloatOperand(right, false, "right floating operand");
                    int rightReal = emitter.NewSlot(); emitter.StoreSlot(rightReal);
                    emitter.LoadSlot(temporary); ConvertToFloatOperand(left, false, "left floating operand");
                    emitter.StoreSlot(temporary); emitter.LoadSlot(rightReal);
                    emitter.Binary(operation, temporary);
                    ConvertTyped(promoted, promoted, false, "arithmetic result of " + promoted);
                    return promoted;
                }
                if ((IsSizedInteger(left) || IsSizedInteger(right)) && left != ValueKind.String && right != ValueKind.String)
                {
                    ValueKind promoted = PromoteSized(left, right);
                    ConvertInteger(right, promoted, false, "right integer operand");
                    int rightInteger = emitter.NewSlot(); emitter.StoreSlot(rightInteger);
                    emitter.LoadSlot(temporary);
                    ConvertInteger(left, promoted, false, "left integer operand");
                    emitter.StoreSlot(temporary);
                    emitter.LoadSlot(rightInteger);
                    emitter.SizedBinary(operation, temporary, UnsignedInteger(promoted));
                    ConvertInteger(promoted, promoted, false, "arithmetic result of " + promoted);
                    return promoted;
                }
                if (IsNumericKind(left) && IsNumericKind(right))
                {
                    emitter.Binary(operation, temporary);
                    return ValueKind.Number;
                }
                if (operation != "+" || IsArrayKind(left) || IsArrayKind(right))
                    throw new CompilerException("Native: only concatenation (+) is supported for string arithmetic.", 0);
                int rightSlot = emitter.NewSlot();
                ConvertToText(right);
                emitter.StoreSlot(rightSlot);
                emitter.LoadSlot(temporary);
                ConvertToText(left);
                emitter.StoreSlot(temporary);
                emitter.StringConcat(temporary, rightSlot); emitter.RawUtf8ToText();
                return ValueKind.String;
            }
            var comparison = expression as ConditionalExpression;
            if (comparison != null)
            {
                ValueKind left = EmitExpression(comparison.NativeLeft);
                int temporary = emitter.NewSlot();
                emitter.StoreSlot(temporary);
                ValueKind right = EmitExpression(comparison.NativeRight);
                if (IsSizedNumeric(left) || IsSizedNumeric(right))
                {
                    if (comparison.NativeOperator == ConditionalExpression.Operator.And || comparison.NativeOperator == ConditionalExpression.Operator.Or)
                    {
                        if (IsSizedInteger(right)) emitter.SizedTruthToNumber();
                        else if (IsSizedFloat(right)) emitter.CheckFloatTruth();
                        else if (right != ValueKind.Number) throw new CompilerException("Native: numeric logical operand required.", 0);
                        int rightTruth = emitter.NewSlot(); emitter.StoreSlot(rightTruth);
                        emitter.LoadSlot(temporary);
                        if (IsSizedInteger(left)) emitter.SizedTruthToNumber();
                        else if (IsSizedFloat(left)) emitter.CheckFloatTruth();
                        else if (left != ValueKind.Number) throw new CompilerException("Native: numeric logical operand required.", 0);
                        emitter.StoreSlot(temporary); emitter.LoadSlot(rightTruth);
                        emitter.Compare(comparison.NativeOperator, temporary);
                        emitter.DoubleToSizedInteger(true, 1, false, "logical result");
                    }
                    else if (IsSizedFloat(left) || IsSizedFloat(right))
                    {
                        ConvertToFloatOperand(right, false, "right floating comparison operand");
                        int rightReal = emitter.NewSlot(); emitter.StoreSlot(rightReal);
                        emitter.LoadSlot(temporary); ConvertToFloatOperand(left, false, "left floating comparison operand");
                        emitter.StoreSlot(temporary); emitter.LoadSlot(rightReal);
                        emitter.Compare(comparison.NativeOperator, temporary);
                        emitter.DoubleToSizedInteger(true, 1, false, "comparison result");
                    }
                    else
                    {
                        ValueKind promoted = PromoteSized(left, right);
                        ConvertInteger(right, promoted, false, "right comparison operand");
                        int rightInteger = emitter.NewSlot(); emitter.StoreSlot(rightInteger);
                        emitter.LoadSlot(temporary); ConvertInteger(left, promoted, false, "left comparison operand");
                        emitter.StoreSlot(temporary); emitter.LoadSlot(rightInteger);
                        emitter.SizedCompare(comparison.NativeOperator, temporary, UnsignedInteger(promoted));
                    }
                    return ValueKind.uint1;
                }
                if (IsNumericKind(left) && IsNumericKind(right))
                    emitter.Compare(comparison.NativeOperator, temporary);
                else if (left == ValueKind.String && !IsArrayKind(right) &&
                    comparison.NativeOperator != ConditionalExpression.Operator.And &&
                    comparison.NativeOperator != ConditionalExpression.Operator.Or)
                {
                    ConvertToText(right);
                    int rightSlot = emitter.NewSlot();
                    emitter.StoreSlot(rightSlot);
                    emitter.LoadSlot(temporary); ConvertToText(left); emitter.StoreSlot(temporary);
                    emitter.StringCompare(comparison.NativeOperator, temporary, rightSlot);
                }
                else throw new CompilerException("Native: unsupported operand types for comparison.", 0);
                return ValueKind.Number;
            }
            var unary = expression as UnaryExpression;
            if (unary != null && (unary.NativeOperator == '-' || unary.NativeOperator == '!' || unary.NativeOperator == '~'))
            {
                ValueKind operand = EmitExpression(unary.NativeOperand);
                if (unary.NativeOperator == '~') return EmitBitwiseNot(operand);
                if (IsSizedFloat(operand))
                {
                    if (unary.NativeOperator == '!')
                    {
                        emitter.CheckFloatTruth(); emitter.LogicalNot();
                        emitter.DoubleToSizedInteger(true, 1, false, "logical result"); return ValueKind.uint1;
                    }
                    emitter.Negate(); ConvertTyped(operand, operand, false, "negation of " + operand);
                    return operand;
                }
                if (IsSizedInteger(operand))
                {
                    if (unary.NativeOperator == '!')
                    {
                        emitter.SizedTruthToNumber(); emitter.LogicalNot();
                        emitter.DoubleToSizedInteger(true, 1, false, "logical result"); return ValueKind.uint1;
                    }
                    emitter.SizedNegate(UnsignedInteger(operand));
                    ConvertInteger(operand, operand, false, "negation of " + operand);
                    return operand;
                }
                if (!IsNumericKind(operand)) throw new CompilerException("Native: numeric operand required.", 0);
                if (unary.NativeOperator == '-') emitter.Negate();
                else emitter.LogicalNot();
                return ValueKind.Number;
            }
            throw Unsupported(expression);
        }

        private int EmitTextArgument(Expression expression, bool allowNumber)
        {
            ValueKind kind = EmitExpression(expression);
            if ((IsNumericKind(kind) && allowNumber) || kind == ValueKind.String) ConvertToText(kind);
            else throw new CompilerException("Native: file operation requires a string.", 0);
            int slot = emitter.NewSlot(); emitter.StoreSlot(slot); return slot;
        }

        private void RequireNumber(Expression expression)
        {
            if (!IsNumericKind(EmitExpression(expression)))
                throw new CompilerException("Native: a numeric expression is required.", 0);
        }

        private void RequireArrayIndex(Expression expression)
        {
            if (EmitRuntimeRead(expression, runtimeKind => ConvertToFloatOperand(runtimeKind, false, "array index or size"))) return;
            ValueKind kind = EmitExpression(expression);
            if (IsSizedInteger(kind)) emitter.SizedIntegerToDouble(UnsignedInteger(kind), false, "array index or size");
            else if (!IsNumericKind(kind) && !IsSizedFloat(kind))
                throw new CompilerException("Native: a numeric index or size is required.", 0);
        }

        private void RequireArray(Expression expression)
        {
            ValueKind kind = EmitExpression(expression);
            if (!IsArrayKind(kind))
                throw new CompilerException("Native: an array is required.", 0);
            if (IsTypedArray(kind))
                throw new CompilerException("Native: this operation is not implemented for typed arrays.", 0);
        }

        private static CompilerException Unsupported(object node)
        {
            return new CompilerException("Native MVP: unsupported node " + node.GetType().Name + ".", 0);
        }
    }
}

namespace STL.Compiler.Native
{
    internal enum ForeignKind { I32, U32, F64, Utf8, Utf16, NullPointer, Void, I64, U64, F32, Handle, OutBytes, InOutBytes, EnumCallback, DialogCallback, WindowClass, FileDialog,
        TypedInt8, TypedUInt8, TypedInt16, TypedUInt16, TypedInt32, TypedUInt32,
        TypedInt64, TypedUInt64, TypedFloat32, TypedFloat64, Aggregate }

    internal static class ForeignKinds
    {
        // Full STL names opt into exact, typed ABI values; legacy names retain their behavior.
        internal static string SizedName(this ForeignKind kind)
        {
            switch (kind)
            {
                case ForeignKind.TypedInt8: return "int8";
                case ForeignKind.TypedUInt8: return "uint8";
                case ForeignKind.TypedInt16: return "int16";
                case ForeignKind.TypedUInt16: return "uint16";
                case ForeignKind.TypedInt32: return "int32";
                case ForeignKind.TypedUInt32: return "uint32";
                case ForeignKind.TypedInt64: return "int64";
                case ForeignKind.TypedUInt64: return "uint64";
                case ForeignKind.TypedFloat32: return "float32";
                case ForeignKind.TypedFloat64: return "float64";
                default: return null;
            }
        }
        internal static bool IsText(this ForeignKind kind)
        { return kind == ForeignKind.Utf8 || kind == ForeignKind.Utf16; }
        internal static bool IsBuffer(this ForeignKind kind)
        { return kind == ForeignKind.OutBytes || kind == ForeignKind.InOutBytes || kind == ForeignKind.FileDialog; }
    }

    // A DLL cannot communicate its ABI through the PE export table. The author
    // must supply the exact signature. No implicit conversions or varargs.
    internal sealed class ForeignSignature
    {
        internal string Alias, Library, Export;
        internal ForeignKind Result;
        internal ForeignKind[] Parameters;
        internal string ResultAggregateName;
        internal string[] ParameterAggregateNames;
        internal int ResultAggregateSize;
        internal int[] ParameterAggregateSizes;
        internal bool HasAggregates
        { get { return Result == ForeignKind.Aggregate || (Parameters != null && Array.IndexOf(Parameters, ForeignKind.Aggregate) >= 0); } }
        internal static bool IsRegisterAggregate(int size)
        { return size == 1 || size == 2 || size == 4 || size == 8; }
        internal bool HasHiddenAggregateResult
        { get { return Result == ForeignKind.Aggregate && !IsRegisterAggregate(ResultAggregateSize); } }
        internal int IatOffset;
        // USER/GDI object handles have 32 significant bits on Win64. Do not
        // apply this rule to HMODULE, arbitrary pointers, or third-party DLLs.
        internal bool IsGdiHandleResult
        {
            get
            {
                if (Result != ForeignKind.Handle) return false;
                if (string.Equals(Library, "user32.dll", StringComparison.OrdinalIgnoreCase))
                    return Export == "GetDC" || Export == "GetDCEx" || Export == "GetWindowDC" ||
                        Export == "BeginPaint" || Export == "LoadImageW" || Export == "LoadImageA";
                if (!string.Equals(Library, "gdi32.dll", StringComparison.OrdinalIgnoreCase)) return false;
                switch (Export)
                {
                    case "CreateCompatibleDC": case "CreateCompatibleBitmap":
                    case "CreatePen": case "CreateSolidBrush": case "SelectObject":
                    case "GetStockObject": case "CreateFontIndirectW": case "CreateFontIndirectA":
                        return true;
                    default: return false;
                }
            }
        }

        internal bool IsGdiHandleArgument(int index)
        {
            if (Parameters[index] != ForeignKind.Handle) return false;
            if (string.Equals(Library, "user32.dll", StringComparison.OrdinalIgnoreCase))
                return Export == "ReleaseDC" && index == 1;
            if (!string.Equals(Library, "gdi32.dll", StringComparison.OrdinalIgnoreCase)) return false;
            switch (Export)
            {
                case "CreateCompatibleDC": case "CreateCompatibleBitmap": case "SelectObject":
                case "DeleteObject": case "DeleteDC": case "MoveToEx": case "LineTo":
                case "Rectangle": case "Ellipse": case "SetPixel": case "SetTextColor":
                case "SetBkMode": case "TextOutW": case "TextOutA": case "SetDCBrushColor":
                case "PatBlt": case "BitBlt": case "StretchBlt": case "GetDeviceCaps":
                    return true;
                default: return false;
            }
        }

        internal bool IsWindowText
        {
            get { return string.Equals(Library, "user32.dll", StringComparison.OrdinalIgnoreCase) && Export == "GetWindowTextW"; }
        }

        internal bool IsFileDialog
        {
            get { return string.Equals(Library, "comdlg32.dll", StringComparison.OrdinalIgnoreCase) &&
                (Export == "GetOpenFileNameW" || Export == "GetSaveFileNameW"); }
        }
        internal int FileDialogFlags
        {
            // EXPLORER | PATHMUSTEXIST | NOCHANGEDIR; open requires an existing
            // file, save prompts before overwriting. No hooks or multiselect.
            get { return 0x80808 | (Export == "GetOpenFileNameW" ? 0x1000 : 2); }
        }
        internal bool IsManagedInvoke
        {
            get { return string.Equals(Library, "stlmanaged.dll", StringComparison.OrdinalIgnoreCase) && Export == "StlManagedInvoke"; }
        }

        internal bool IsLogFont
        {
            get { return string.Equals(Library, "gdi32.dll", StringComparison.OrdinalIgnoreCase) && Export == "CreateFontIndirectW"; }
        }

        // MSG is 48 bytes on Windows x64 (including lPrivate). These APIs
        // dereference the entire struct, irrespective of the STL array size.
        internal int MinimumBufferLength
        {
            get
            {
                if (IsManagedInvoke) return 4;
                if (IsFileDialog) return 512;
                if (IsLogFont) return 92;
                if (!string.Equals(Library, "user32.dll", StringComparison.OrdinalIgnoreCase)) return 1;
                switch (Export)
                {
                    case "PeekMessageW": case "PeekMessageA":
                    case "GetMessageW": case "GetMessageA":
                    case "TranslateMessage": case "DispatchMessageW": case "DispatchMessageA":
                        return 48;
                    case "BeginPaint": case "EndPaint": return 72;
                    case "GetClientRect": return 16;
                    case "GetWindowTextW": return 2;
                    default: return 1;
                }
            }
        }

        internal string BufferSizeMessage
        {
            get
            {
                if (IsManagedInvoke) return "extern managed result buffer requires at least 4 bytes";
                if (IsFileDialog) return "extern file dialog buffer requires at least 512 bytes";
                if (IsLogFont) return "extern LOGFONTW buffer requires at least 92 bytes";
                if (IsWindowText) return "extern UTF-16 buffer requires at least 2 bytes";
                if (MinimumBufferLength == 72) return "extern PAINTSTRUCT buffer requires at least 72 bytes on Windows x64";
                if (MinimumBufferLength == 16) return "extern RECT buffer requires at least 16 bytes on Windows x64";
                return "extern MSG buffer requires at least 48 bytes on Windows x64";
            }
        }

        private void ValidateMessageSignature()
        {
            if (IsManagedInvoke)
            {
                var expected = new[] { ForeignKind.Utf16, ForeignKind.Utf16, ForeignKind.Utf16,
                    ForeignKind.Utf16, ForeignKind.OutBytes };
                bool managedSignatureValid = Result == ForeignKind.I32 && Parameters.Length == expected.Length;
                if (managedSignatureValid)
                    for (int i = 0; i < expected.Length; i++) managedSignatureValid &= Parameters[i] == expected[i];
                if (!managedSignatureValid) throw Invalid("StlManagedInvoke requires i32(utf16,utf16,utf16,utf16,outbytes).");
                return;
            }
            if (IsFileDialog || Array.IndexOf(Parameters, ForeignKind.FileDialog) >= 0)
            {
                if (!IsFileDialog || Result != ForeignKind.I32 || Parameters.Length != 1 || Parameters[0] != ForeignKind.FileDialog)
                    throw Invalid("filedialog requires GetOpenFileNameW or GetSaveFileNameW with signature i32(filedialog).");
                return;
            }
            if (IsLogFont)
            {
                if (Result != ForeignKind.Handle || Parameters.Length != 1 || Parameters[0] != ForeignKind.InOutBytes)
                    throw Invalid("CreateFontIndirectW requires handle(inoutbytes).");
                return;
            }
            if (MinimumBufferLength == 1) return;
            ForeignKind[] required;
            ForeignKind result;
            switch (Export)
            {
                case "PeekMessageW": case "PeekMessageA":
                    required = new[] { ForeignKind.OutBytes, ForeignKind.Handle, ForeignKind.U32, ForeignKind.U32, ForeignKind.U32 };
                    result = ForeignKind.I32; break;
                case "GetMessageW": case "GetMessageA":
                    required = new[] { ForeignKind.OutBytes, ForeignKind.Handle, ForeignKind.U32, ForeignKind.U32 };
                    result = ForeignKind.I32; break;
                case "BeginPaint":
                    required = new[] { ForeignKind.Handle, ForeignKind.OutBytes };
                    result = ForeignKind.Handle; break;
                case "EndPaint":
                    required = new[] { ForeignKind.Handle, ForeignKind.InOutBytes };
                    result = ForeignKind.I32; break;
                case "GetWindowTextW":
                    required = new[] { ForeignKind.Handle, ForeignKind.OutBytes, ForeignKind.I32 };
                    result = ForeignKind.I32; break;
                case "GetClientRect":
                    required = new[] { ForeignKind.Handle, ForeignKind.OutBytes };
                    result = ForeignKind.I32; break;
                case "TranslateMessage":
                    required = new[] { ForeignKind.InOutBytes };
                    result = ForeignKind.I32; break;
                default: // DispatchMessage returns pointer-sized LRESULT.
                    required = new[] { ForeignKind.InOutBytes };
                    result = ForeignKind.I64; break;
            }
            bool valid = Result == result && Parameters.Length == required.Length;
            if (valid)
                for (int i = 0; i < required.Length; i++) valid &= Parameters[i] == required[i];
            if (!valid) throw Invalid("incorrect " + (IsWindowText ? "UTF-16 buffer" : MinimumBufferLength == 72 ? "PAINTSTRUCT" : MinimumBufferLength == 16 ? "RECT" : "MSG") + " signature for " + Export + ".");
        }

        private static readonly HashSet<string> Reserved = new HashSet<string>(
            ("extern write writeln if else while for foreach do break continue function return import struct enum public private null true false " +
             "ascii utf8 utf16 utf16le utf32 utf32le cp1251 cp1252 koi8u " +
             "sin cos tan len sizeof encode encoding textBytes textLength textChar dims shape stringToArray arrGet arrSet arrGetString arrGetArray " +
             "readf writef move copy del " +
             "existsFile appendText input toNum " +
             "band bor bxor bnot bshl bshr ptrAlignDown ptrAlignUp addToArr gcCollect gcLiveBytes utf16Decode parallelPair parallelMap GetTickCount64 GetCurrentProcessId GetCurrentThreadId Sleep").Split(' '),
            StringComparer.Ordinal);

        private static CompilerException Invalid(string message)
        { return new CompilerException("STL extern: " + message, 0); }

        private static bool Letter(char c)
        { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
        private static bool Digit(char c) { return c >= '0' && c <= '9'; }

        private static ForeignKind ParseKind(string text, bool result)
        {
            switch (text)
            {
                case "int8": return ForeignKind.TypedInt8;
                case "uint8": return ForeignKind.TypedUInt8;
                case "int16": return ForeignKind.TypedInt16;
                case "uint16": return ForeignKind.TypedUInt16;
                case "int32": return ForeignKind.TypedInt32;
                case "uint32": return ForeignKind.TypedUInt32;
                case "int64": return ForeignKind.TypedInt64;
                case "ptr": case "uint64": return ForeignKind.TypedUInt64;
                case "float32": return ForeignKind.TypedFloat32;
                case "float64": return ForeignKind.TypedFloat64;
                case "i32": return ForeignKind.I32;
                case "u32": return ForeignKind.U32;
                case "f64": return ForeignKind.F64;
                case "f32": return ForeignKind.F32;
                case "i64": return ForeignKind.I64;
                case "u64": return ForeignKind.U64;
                case "handle": return ForeignKind.Handle;
                case "void": if (result) return ForeignKind.Void; break;
                case "utf8": if (!result) return ForeignKind.Utf8; break;
                case "utf16": if (!result) return ForeignKind.Utf16; break;
                case "nullptr": if (!result) return ForeignKind.NullPointer; break;
                case "outbytes": if (!result) return ForeignKind.OutBytes; break;
                case "inoutbytes": if (!result) return ForeignKind.InOutBytes; break;
                case "enumcallback": if (!result) return ForeignKind.EnumCallback; break;
                case "dialogcallback": if (!result) return ForeignKind.DialogCallback; break;
                case "windowclass": if (!result) return ForeignKind.WindowClass; break;
                case "filedialog": if (!result) return ForeignKind.FileDialog; break;
            }
            throw Invalid("unsupported " + (result ? "return" : "parameter") + " type '" + text + "'.");
        }

        private static ForeignKind ParseAggregateKind(string text, bool result, out string schema)
        {
            schema = null;
            if (!text.StartsWith("struct:", StringComparison.Ordinal)) return ParseKind(text, result);
            schema = text.Substring(7);
            if (schema.Length == 0 || schema.Length > 128 || (!Letter(schema[0]) && schema[0] != '_'))
                throw Invalid("invalid aggregate schema name.");
            foreach (char c in schema)
                if (!Letter(c) && !Digit(c) && c != '_') throw Invalid("invalid aggregate schema name.");
            return ForeignKind.Aggregate;
        }

        internal static string CallbackName(Expression expression)
        {
            var literal = expression as ValueExpression;
            var value = literal == null ? null : literal.NativeValue as StringValue;
            if (value == null || string.IsNullOrEmpty(value.ToString()))
                throw Invalid("callback requires a literal STL function name.");
            return value.ToString();
        }

        internal static ForeignSignature Parse(FunctionalExpression call)
        {
            var args = call.NativeArguments;
            if (args.Count < 4 || args.Count > 16)
                throw Invalid("expected alias, DLL, export, return type and 0..12 parameter types.");
            var words = new string[args.Count];
            for (int i = 0; i < args.Count; i++)
            {
                var literal = args[i] as ValueExpression;
                var text = literal == null ? null : literal.NativeValue as StringValue;
                if (text == null || string.IsNullOrEmpty(text.ToString()))
                    throw Invalid("declaration arguments must be nonempty string literals.");
                words[i] = text.ToString();
            }
            string alias = words[0], library = words[1], export = words[2];
            if (alias.Length > 128 || !Letter(alias[0]) || Reserved.Contains(alias) || PathFunction.Arity(alias) >= 0 || NativeCompiler.IsMachineIntrinsic(alias))
                throw Invalid("invalid or reserved alias '" + alias + "'.");
            foreach (char c in alias) if (!Letter(c) && !Digit(c) && c != '_') throw Invalid("invalid alias.");
            if (library.Length <= 4 || library.Length > 128 || !library.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                throw Invalid("DLL must be a basename ending in .dll.");
            // Basenames only; never accept absolute/relative paths or search patterns.
            foreach (char c in library.Substring(0, library.Length - 4))
                if (!Letter(c) && !Digit(c) && c != '_' && c != '-') throw Invalid("invalid DLL basename.");
            if (export.Length > 255) throw Invalid("export name too long.");
            foreach (char c in export) if (c < 33 || c > 126) throw Invalid("export must be printable ASCII.");
            var signature = new ForeignSignature { Alias = alias, Library = library, Export = export,
                Parameters = new ForeignKind[args.Count - 4], ParameterAggregateNames = new string[args.Count - 4] };
            signature.Result = ParseAggregateKind(words[3], true, out signature.ResultAggregateName);
            int bufferCount = 0;
            for (int i = 0; i < signature.Parameters.Length; i++)
            {
                signature.Parameters[i] = ParseAggregateKind(words[i + 4], false, out signature.ParameterAggregateNames[i]);
                if (signature.Parameters[i].IsBuffer()) bufferCount++;
            }
            if (signature.HasAggregates)
                foreach (ForeignKind parameter in signature.Parameters)
                    if (parameter.IsBuffer() || parameter == ForeignKind.EnumCallback ||
                        parameter == ForeignKind.DialogCallback || parameter == ForeignKind.WindowClass)
                        throw Invalid("aggregate signatures cannot contain managed byte buffers or callback adapters.");
            // Reject multiple buffers until aliasing (the same array passed twice)
            // can preserve the exact pointer identity and in/out semantics.
            if (bufferCount > 1) throw Invalid("at most one mutable byte buffer is supported per declaration.");
            // Only documented synchronous, caller-thread enumerators are enabled.
            // The native GC and interpreter state are not thread-safe.
            if (Array.IndexOf(signature.Parameters, ForeignKind.EnumCallback) >= 0)
            {
                bool valid = string.Equals(library, "user32.dll", StringComparison.OrdinalIgnoreCase) &&
                    signature.Result == ForeignKind.I32 && (
                    (export == "EnumWindows" && signature.Parameters.Length == 2 &&
                        signature.Parameters[0] == ForeignKind.EnumCallback && signature.Parameters[1] == ForeignKind.Handle) ||
                    (export == "EnumChildWindows" && signature.Parameters.Length == 3 &&
                        signature.Parameters[0] == ForeignKind.Handle && signature.Parameters[1] == ForeignKind.EnumCallback &&
                        signature.Parameters[2] == ForeignKind.Handle) ||
                    (export == "EnumThreadWindows" && signature.Parameters.Length == 3 &&
                        signature.Parameters[0] == ForeignKind.U32 && signature.Parameters[1] == ForeignKind.EnumCallback &&
                        signature.Parameters[2] == ForeignKind.Handle));
                if (!valid) throw Invalid("enumcallback is restricted to EnumWindows, EnumChildWindows and EnumThreadWindows with their exact signatures.");
            }
            if (Array.IndexOf(signature.Parameters, ForeignKind.DialogCallback) >= 0)
            {
                var required = new[] { ForeignKind.Handle, ForeignKind.InOutBytes, ForeignKind.NullPointer,
                    ForeignKind.DialogCallback, ForeignKind.Handle };
                bool valid = string.Equals(library, "user32.dll", StringComparison.OrdinalIgnoreCase) &&
                    export == "DialogBoxIndirectParamW" && signature.Result == ForeignKind.I64 &&
                    signature.Parameters.Length == required.Length;
                if (valid)
                    for (int i = 0; i < required.Length; i++) valid &= signature.Parameters[i] == required[i];
                if (!valid) throw Invalid("dialogcallback requires the exact DialogBoxIndirectParamW signature (no owner).");
            }
            if (Array.IndexOf(signature.Parameters, ForeignKind.WindowClass) >= 0 ||
                (string.Equals(library, "user32.dll", StringComparison.OrdinalIgnoreCase) && export == "RegisterClassW"))
            {
                if (!string.Equals(library, "user32.dll", StringComparison.OrdinalIgnoreCase) || export != "RegisterClassW" ||
                    signature.Result != ForeignKind.U32 || signature.Parameters.Length != 1 ||
                    signature.Parameters[0] != ForeignKind.WindowClass)
                    throw Invalid("windowclass requires RegisterClassW with signature u32(windowclass).");
            }
            signature.ValidateMessageSignature();
            return signature;
        }

        internal bool SameAs(ForeignSignature other)
        {
            if (!string.Equals(Library, other.Library, StringComparison.OrdinalIgnoreCase) || Export != other.Export ||
                Result != other.Result || Parameters.Length != other.Parameters.Length) return false;
            if (Result == ForeignKind.Aggregate && ResultAggregateName != other.ResultAggregateName) return false;
            for (int i = 0; i < Parameters.Length; i++)
            {
                if (Parameters[i] != other.Parameters[i]) return false;
                if (Parameters[i] == ForeignKind.Aggregate && ParameterAggregateNames[i] != other.ParameterAggregateNames[i]) return false;
            }
            return true;
        }
    }

    // Interpreter-only bridge. The generated executable imports the real DLL
    // directly; it does not load CLR or execute this managed code.
    internal static class ForeignInterpreter
    {
        private sealed class Binding
        {
            internal ForeignSignature Signature;
            internal Delegate Target;
        }
        private static readonly Dictionary<string, Binding> bindings = new Dictionary<string, Binding>(StringComparer.Ordinal);
        private static readonly Dictionary<string, IntPtr> modules = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Type> delegateTypes = new Dictionary<string, Type>(StringComparer.Ordinal);
        private static System.Reflection.Emit.ModuleBuilder delegateModule;

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
            ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi,
            ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        // A modal dialog pumps messages. Reject a second editor execution while
        // its STL callback and foreign bindings are active.
        private static int modalDepth;
        internal static void Reset()
        {
            if (modalDepth != 0) throw new Exception("STL extern: close the active dialog before running another program.");
            bindings.Clear();
        }
        internal static bool HasAlias(string name) { return name == "utf16Decode" || name == "parallelPair" || name == "parallelMap" || bindings.ContainsKey(name); }

        private static Type ManagedType(ForeignKind kind)
        {
            switch (kind)
            {
                case ForeignKind.TypedInt8: return typeof(sbyte);
                case ForeignKind.TypedUInt8: return typeof(byte);
                case ForeignKind.TypedInt16: return typeof(short);
                case ForeignKind.TypedUInt16: return typeof(ushort);
                case ForeignKind.TypedInt32: return typeof(int);
                case ForeignKind.TypedUInt32: return typeof(uint);
                case ForeignKind.TypedInt64: return typeof(long);
                case ForeignKind.TypedUInt64: return typeof(ulong);
                case ForeignKind.TypedFloat32: return typeof(float);
                case ForeignKind.TypedFloat64: return typeof(double);
                case ForeignKind.I32: return typeof(int);
                case ForeignKind.U32: return typeof(uint);
                case ForeignKind.F64: return typeof(double);
                case ForeignKind.F32: return typeof(float);
                case ForeignKind.I64: return typeof(long);
                case ForeignKind.U64: return typeof(ulong);
                case ForeignKind.Handle: return typeof(IntPtr);
                case ForeignKind.Void: return typeof(void);
                default: return typeof(IntPtr);
            }
        }

        private static Type DelegateType(ForeignSignature signature)
        {
            string key = signature.Result.ToString();
            foreach (ForeignKind kind in signature.Parameters) key += ":" + ManagedType(kind).Name;
            Type type;
            if (delegateTypes.TryGetValue(key, out type)) return type;
            if (delegateTypes.Count >= 512) throw new Exception("STL extern: delegate cache limit exceeded.");
            if (delegateModule == null)
            {
                var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(new System.Reflection.AssemblyName("STL.ForeignDelegates"),
                    System.Reflection.Emit.AssemblyBuilderAccess.Run);
                delegateModule = assembly.DefineDynamicModule("Delegates");
            }
            var attrs = System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Sealed;
            var builder = delegateModule.DefineType("ForeignDelegate" + delegateTypes.Count, attrs, typeof(MulticastDelegate));
            var attribute = typeof(System.Runtime.InteropServices.UnmanagedFunctionPointerAttribute).GetConstructor(
                new[] { typeof(System.Runtime.InteropServices.CallingConvention) });
            builder.SetCustomAttribute(new System.Reflection.Emit.CustomAttributeBuilder(attribute,
                new object[] { System.Runtime.InteropServices.CallingConvention.Winapi }));
            var ctor = builder.DefineConstructor(System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.HideBySig |
                System.Reflection.MethodAttributes.RTSpecialName, System.Reflection.CallingConventions.Standard,
                new[] { typeof(object), typeof(IntPtr) });
            ctor.SetImplementationFlags(System.Reflection.MethodImplAttributes.Runtime | System.Reflection.MethodImplAttributes.Managed);
            var parameters = new Type[signature.Parameters.Length];
            for (int i = 0; i < parameters.Length; i++) parameters[i] = ManagedType(signature.Parameters[i]);
            var invoke = builder.DefineMethod("Invoke", System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.HideBySig |
                System.Reflection.MethodAttributes.NewSlot | System.Reflection.MethodAttributes.Virtual,
                ManagedType(signature.Result), parameters);
            invoke.SetImplementationFlags(System.Reflection.MethodImplAttributes.Runtime | System.Reflection.MethodImplAttributes.Managed);
            type = builder.CreateType(); delegateTypes.Add(key, type); return type;
        }

        internal static void Declare(FunctionalExpression call)
        {
            ForeignSignature signature = ForeignSignature.Parse(call);
            if (signature.HasAggregates)
                throw new Exception("STL extern: aggregate signatures require the Native x64 compiler.");
            if (Array.IndexOf(signature.Parameters, ForeignKind.WindowClass) >= 0)
                throw new Exception("STL extern: windowclass is currently native EXE only; compile this program instead of running it in the editor.");
            if (IntPtr.Size != 8 || Environment.OSVersion.Platform != PlatformID.Win32NT)
                throw new Exception("STL extern: the interpreter must run on Windows x64 (build STL as x64).");
            Binding previous;
            if (bindings.TryGetValue(signature.Alias, out previous))
            {
                if (!previous.Signature.SameAs(signature)) throw new Exception("STL extern: conflicting alias '" + signature.Alias + "'.");
                return;
            }
            if (bindings.Count >= 128 || Functions.IsExists(signature.Alias))
                throw new Exception("STL extern: alias conflicts with an existing function or limit exceeded.");
            IntPtr module;
            if (!modules.TryGetValue(signature.Library, out module))
            {
                if (modules.Count >= 128) throw new Exception("STL extern: DLL cache limit exceeded.");
                // Safe default directories (application directory, user directories, System32).
                module = LoadLibraryExW(signature.Library, IntPtr.Zero, 0x1000);
                if (module == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),
                    "STL extern: cannot load " + signature.Library);
                modules.Add(signature.Library, module); // Retain until editor exit; delegates may use DLL state.
            }
            IntPtr address = GetProcAddress(module, signature.Export);
            if (address == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error(),
                "STL extern: export not found: " + signature.Export);
            var target = System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer(address, DelegateType(signature));
            bindings.Add(signature.Alias, new Binding { Signature = signature, Target = target });
        }

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Winapi)]
        private delegate int EnumCallbackDelegate(IntPtr window, IntPtr context);

        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Winapi)]
        private delegate IntPtr DialogCallbackDelegate(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
        private static extern int EndDialog(IntPtr window, IntPtr result);

        private static double ExactDialogHandle(IntPtr value)
        {
            long raw = value.ToInt64();
            if (raw < 0 || raw > 9007199254740991L)
                throw new Exception("STL extern: dialog callback argument out of exact range.");
            return raw;
        }

        private static Value InvokeParallelSerial(string name, Value[] args, FunctionalExpression call)
        {
            if (args.Length != 3) throw new Exception("STL " + name + " expects three arguments.");
            string workerName = ForeignSignature.CallbackName(call.NativeArguments[0]);
            var worker = Functions.Get(workerName) as UserDefineFunction;
            NativeCompiler.ValidateInterpreterWorker(workerName, worker);
            if (name == "parallelPair")
            {
                var first = args[1] as DoubleValue;
                var second = args[2] as DoubleValue;
                if (first == null || second == null)
                    throw new Exception("STL parallelPair: both inputs must be numbers.");
                return new ArrayValue(new Value[] {
                    worker.ExecuteNumericWorker(first), worker.ExecuteNumericWorker(second) });
            }
            var input = args[1] as ArrayValue;
            var count = args[2] as DoubleValue;
            if (input == null) throw new Exception("STL parallelMap: input must be an array.");
            if (count == null) throw new Exception("STL parallelMap: worker count must be a number.");
            double n = count.ToDouble();
            if (double.IsNaN(n) || n < 1 || n > 8 || n != Math.Truncate(n))
                throw new Exception("STL parallelMap: worker count must be an integer from 1 to 8.");
            // Validate every cell before running the first worker, as native does.
            var cells = input.ToValues();
            foreach (Value cell in cells)
                if (!(cell is DoubleValue))
                    throw new Exception("STL parallelMap: input must contain only initialized numbers.");
            var output = new Value[cells.Length];
            for (int i = 0; i < cells.Length; i++)
                output[i] = worker.ExecuteNumericWorker((DoubleValue)cells[i]);
            return new ArrayValue(output);
        }

        internal static bool TryInvoke(string name, Value[] args, out Value value, FunctionalExpression call)
        {
            value = null;
            if (name == "parallelPair" || name == "parallelMap")
            {
                value = InvokeParallelSerial(name, args, call);
                return true;
            }
            if (name == "utf16Decode")
            {
                if (args.Length != 2 || !(args[0] is ArrayValue) || !(args[1] is DoubleValue || args[1] is SizedNumber))
                    throw new Exception("STL utf16Decode expects a byte array and code unit count.");
                var array = (ArrayValue)args[0];
                double count = args[1].ToDouble();
                if (double.IsNaN(count) || count < 0 || count > 32767 || count != Math.Truncate(count))
                    throw new Exception("STL utf16Decode count out of range.");
                if (count == 0) { value = new StringValue(""); return true; }
                int length = array.Length();
                if (count * 2 > length || length > 1048576)
                    throw new Exception("STL utf16Decode byte buffer size out of range.");
                var bytes = new byte[length];
                for (int i = 0; i < length; i++)
                {
                    var cell = array.GetValue(i);
                    if (!(cell is DoubleValue || cell is SizedNumber)) throw new Exception("STL utf16Decode requires initialized numeric cells.");
                    double b = cell.ToDouble();
                    if (double.IsNaN(b) || b < 0 || b > 255 || b != Math.Truncate(b))
                        throw new Exception("STL utf16Decode requires integers in 0..255.");
                    bytes[i] = (byte)b;
                }
                string text = new System.Text.UnicodeEncoding(false, false, true).GetString(bytes, 0, (int)count * 2);
                if (text.IndexOf('\0') >= 0) throw new Exception("STL utf16Decode embedded NUL.");
                value = new StringValue(text);
                return true;
            }
            Binding binding;
            if (!bindings.TryGetValue(name, out binding)) return false;
            var types = binding.Signature.Parameters;
            if (args.Length != types.Length) throw new Exception("STL extern: incorrect argument count for '" + name + "'.");
            var values = new object[args.Length];
            var buffers = new List<IntPtr>();
            ArrayValue mutableArray = null;
            IntPtr mutableBuffer = IntPtr.Zero;
            byte[] mutableBytes = null;
            EnumCallbackDelegate callbackRoot = null;
            DialogCallbackDelegate dialogRoot = null;
            Exception callbackError = null;
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (types[i] == ForeignKind.EnumCallback)
                    {
                        string callbackName = ForeignSignature.CallbackName(call.NativeArguments[i]);
                        var target = Functions.Get(callbackName) as UserDefineFunction;
                        if (target == null || target.GetArgsCount() != 2)
                            throw new Exception("STL extern: callback must name a user function with two arguments.");
                        callbackRoot = (window, context) =>
                        {
                            // Never unwind a managed exception across an unmanaged callback.
                            if (callbackError != null) return 0;
                            try
                            {
                                long hwnd = window.ToInt64(), data = context.ToInt64();
                                const long limit = 9007199254740991L;
                                if (hwnd < 0 || hwnd > limit || data < 0 || data > limit)
                                    throw new Exception("STL extern: callback argument out of exact range.");
                                var invocation = new FunctionalExpression(callbackName, new List<Expression> {
                                    new ValueExpression(new DoubleValue((double)hwnd)),
                                    new ValueExpression(new DoubleValue((double)data)) });
                                var resultValue = invocation.Eval() as DoubleValue;
                                if (resultValue == null) throw new Exception("STL extern: callback must return a number.");
                                return resultValue.ToDouble() != 0 ? 1 : 0;
                            }
                            catch (Exception error) { callbackError = error; return 0; }
                        };
                        values[i] = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(callbackRoot);
                        continue;
                    }
                    if (types[i] == ForeignKind.DialogCallback)
                    {
                        string callbackName = ForeignSignature.CallbackName(call.NativeArguments[i]);
                        var target = Functions.Get(callbackName) as UserDefineFunction;
                        if (target == null || target.GetArgsCount() != 4)
                            throw new Exception("STL extern: dialog callback must name a user function with four arguments.");
                        dialogRoot = (window, message, wParam, lParam) =>
                        {
                            // Only numeric, synchronous events are exposed. In particular,
                            // never convert arbitrary struct pointers from other messages.
                            if (message != 0x110 && message != 0x111 && message != 0x10) return IntPtr.Zero;
                            if (callbackError != null) { EndDialog(window, new IntPtr(-1)); return new IntPtr(1); }
                            try
                            {
                                double w = message == 0x111 ? (double)unchecked((uint)wParam.ToInt64()) :
                                    message == 0x110 ? ExactDialogHandle(wParam) : 0;
                                double l = message == 0x10 ? 0 : ExactDialogHandle(lParam);
                                var invocation = new FunctionalExpression(callbackName, new List<Expression> {
                                    new ValueExpression(new DoubleValue(ExactDialogHandle(window))),
                                    new ValueExpression(new DoubleValue((double)message)),
                                    new ValueExpression(new DoubleValue(w)),
                                    new ValueExpression(new DoubleValue(l)) });
                                var resultValue = invocation.Eval() as DoubleValue;
                                if (resultValue == null) throw new Exception("STL extern: dialog callback must return a number.");
                                return resultValue.ToDouble() != 0 ? new IntPtr(1) : IntPtr.Zero;
                            }
                            catch (Exception error)
                            {
                                callbackError = error;
                                EndDialog(window, new IntPtr(-1)); // unblock the modal call before reporting the exception
                                return new IntPtr(1);
                            }
                        };
                        values[i] = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(dialogRoot);
                        continue;
                    }
                    if (types[i].IsBuffer())
                    {
                        mutableArray = args[i] as ArrayValue;
                        if (mutableArray == null || (mutableArray.TypedRank != 0 &&
                            (mutableArray.TypedRank != 1 || mutableArray.ElementKind != "uint8")))
                            throw new Exception("STL extern: expected a legacy byte array or a one-dimensional uint8 array.");
                        int length = mutableArray.Length();
                        if (length < 1 || length > 1048576)
                            throw new Exception("STL extern: byte buffer size out of range (1..1048576).");
                        if (length < binding.Signature.MinimumBufferLength)
                            throw new Exception("STL " + binding.Signature.BufferSizeMessage + ".");
                        mutableBytes = new byte[length];
                        if (types[i] == ForeignKind.InOutBytes)
                        {
                            for (int j = 0; j < length; j++)
                            {
                                Value item = mutableArray.GetValue(j);
                                if (!(item is DoubleValue) && !(mutableArray.TypedRank == 1 && item is SizedNumber)) throw new Exception("STL extern: byte buffer requires initialized numeric cells.");
                                double b = item.ToDouble();
                                if (double.IsNaN(b) || b < 0 || b > 255 || b != Math.Truncate(b))
                                    throw new Exception("STL extern: byte buffer requires integers in 0..255.");
                                mutableBytes[j] = (byte)b;
                            }
                        }
                        mutableBuffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(length);
                        buffers.Add(mutableBuffer);
                        System.Runtime.InteropServices.Marshal.Copy(mutableBytes, 0, mutableBuffer, length);
                        values[i] = mutableBuffer;
                        if (binding.Signature.IsFileDialog)
                        {
                            if (length > 65536 || length % 2 != 0)
                                throw new Exception("STL extern file dialog buffer must be even and at most 65536 bytes.");
                            IntPtr structure = System.Runtime.InteropServices.Marshal.AllocHGlobal(152);
                            buffers.Add(structure);
                            System.Runtime.InteropServices.Marshal.Copy(new byte[152], 0, structure, 152);
                            System.Runtime.InteropServices.Marshal.WriteInt32(structure, 0, 152);
                            System.Runtime.InteropServices.Marshal.WriteIntPtr(structure, 48, mutableBuffer);
                            System.Runtime.InteropServices.Marshal.WriteInt32(structure, 56, length / 2);
                            System.Runtime.InteropServices.Marshal.WriteInt32(structure, 96, binding.Signature.FileDialogFlags);
                            values[i] = structure;
                        }
                        continue;
                    }
                    if (types[i].IsText())
                    {
                        var text = args[i] as StringValue;
                        if (text == null || text.ToString().IndexOf('\0') >= 0)
                            throw new Exception("STL extern: expected a string without NUL.");
                        string str = text.ToString();
                        if (types[i] == ForeignKind.Utf16 && str.Length > 32767)
                            throw new Exception("STL extern: UTF-16 argument too long.");
                        byte[] bytes = (types[i] == ForeignKind.Utf8 ? (System.Text.Encoding)new System.Text.UTF8Encoding(false, true) :
                            new System.Text.UnicodeEncoding(false, false, true)).GetBytes(str + "\0");
                        IntPtr buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes.Length);
                        buffers.Add(buffer);
                        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, buffer, bytes.Length);
                        values[i] = buffer;
                        continue;
                    }
                    string typedName = types[i].SizedName();
                    if (typedName != null)
                    {
                        var typed = (SizedNumber)SizedTypes.ConvertValue(typedName, args[i], false);
                        switch (types[i])
                        {
                            case ForeignKind.TypedInt8: values[i] = (sbyte)typed.Integer; break;
                            case ForeignKind.TypedUInt8: values[i] = (byte)typed.Integer; break;
                            case ForeignKind.TypedInt16: values[i] = (short)typed.Integer; break;
                            case ForeignKind.TypedUInt16: values[i] = (ushort)typed.Integer; break;
                            case ForeignKind.TypedInt32: values[i] = (int)typed.Integer; break;
                            case ForeignKind.TypedUInt32: values[i] = (uint)typed.Integer; break;
                            case ForeignKind.TypedInt64: values[i] = (long)typed.Integer; break;
                            case ForeignKind.TypedUInt64: values[i] = (ulong)typed.Integer; break;
                            case ForeignKind.TypedFloat32: values[i] = (float)typed.Real; break;
                            case ForeignKind.TypedFloat64: values[i] = typed.Real; break;
                        }
                        continue;
                    }
                    if (!(args[i] is DoubleValue) && !(args[i] is SizedNumber))
                        throw new Exception("STL extern: expected a number.");
                    double n = args[i].ToDouble(), integer = Math.Truncate(n);
                    switch (types[i])
                    {
                        case ForeignKind.F64: values[i] = n; break;
                        case ForeignKind.F32: values[i] = (float)n; break;
                        case ForeignKind.I64: case ForeignKind.U64: case ForeignKind.Handle:
                            if (double.IsNaN(n) || n != integer || n > 9007199254740991d ||
                                n < (types[i] == ForeignKind.I64 ? -9007199254740991d : 0d))
                                throw new Exception("STL extern: 64-bit argument out of exact range or not an integer.");
                            if (types[i] == ForeignKind.I64) values[i] = (long)n;
                            else if (types[i] == ForeignKind.U64) values[i] = (ulong)n;
                            else if (binding.Signature.IsGdiHandleArgument(i))
                            {
                                if (n > uint.MaxValue)
                                    throw new Exception("STL extern: GDI handle out of range.");
                                values[i] = new IntPtr(unchecked((int)(uint)n));
                            }
                            else values[i] = new IntPtr((long)n);
                            break;
                        case ForeignKind.I32:
                            if (double.IsNaN(integer) || integer < int.MinValue || integer > int.MaxValue)
                                throw new Exception("STL extern: i32 argument out of range.");
                            values[i] = (int)integer; break;
                        case ForeignKind.U32:
                            if (double.IsNaN(integer) || integer < 0 || integer > uint.MaxValue)
                                throw new Exception("STL extern: u32 argument out of range.");
                            values[i] = (uint)integer; break;
                        case ForeignKind.NullPointer:
                            if (n != 0) throw new Exception("STL extern: nullptr requires numeric zero.");
                            values[i] = IntPtr.Zero; break;
                    }
                }
                if (binding.Signature.IsWindowText && ((int)values[2] < 1 || (int)values[2] > mutableBytes.Length / 2))
                    throw new Exception("STL extern UTF-16 buffer capacity out of range.");
                object result;
                bool modal = dialogRoot != null || binding.Signature.IsFileDialog;
                if (modal) modalDepth++;
                try { result = binding.Target.DynamicInvoke(values); }
                finally { if (modal) modalDepth--; }
                if (callbackError != null) throw new Exception("STL extern: callback failed.", callbackError);
                string resultName = binding.Signature.Result.SizedName();
                if (resultName != null)
                {
                    // Copy-back must occur even for a typed result; do not convert integers through double.
                    if (mutableArray != null)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(mutableBuffer, mutableBytes, 0, mutableBytes.Length);
                        for (int j = 0; j < mutableBytes.Length; j++)
                            mutableArray.Set(j, new DoubleValue(mutableBytes[j]));
                    }
                    value = SizedTypes.IsInteger(resultName)
                        ? (Value)new SizedNumber(resultName, Convert.ToDecimal(result))
                        : SizedTypes.ConvertValue(resultName, new DoubleValue(Convert.ToDouble(result)), false);
                    return true;
                }
                double numeric;
                const long maxExact = 9007199254740991L;
                switch (binding.Signature.Result)
                {
                    case ForeignKind.I64:
                        long signed = (long)result;
                        if (signed < -maxExact || signed > maxExact)
                            throw new Exception("STL extern: 64-bit result out of exact range.");
                        numeric = signed; break;
                    case ForeignKind.U64:
                        ulong unsigned = (ulong)result;
                        if (unsigned > (ulong)maxExact)
                            throw new Exception("STL extern: 64-bit result out of exact range.");
                        numeric = unsigned; break;
                    case ForeignKind.Handle:
                        long handle = ((IntPtr)result).ToInt64();
                        if (binding.Signature.IsGdiHandleResult)
                            numeric = unchecked((uint)handle);
                        else
                        {
                            if (handle < 0 || handle > maxExact)
                                throw new Exception("STL extern: handle result out of exact range.");
                            numeric = handle;
                        }
                        break;
                    default: numeric = result == null ? 0 : Convert.ToDouble(result); break;
                }
                if (mutableArray != null)
                {
                    System.Runtime.InteropServices.Marshal.Copy(mutableBuffer, mutableBytes, 0, mutableBytes.Length);
                    for (int j = 0; j < mutableBytes.Length; j++)
                        mutableArray.Set(j, new DoubleValue(mutableBytes[j]));
                }
                value = new DoubleValue(numeric);
                return true;
            }
            finally
            {
                GC.KeepAlive(callbackRoot);
                GC.KeepAlive(dialogRoot);
                foreach (IntPtr buffer in buffers) System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
            }
        }
    }
}

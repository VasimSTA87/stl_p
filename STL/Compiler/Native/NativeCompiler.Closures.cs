using System;
using System.Collections.Generic;
using STL.Expressions;
using STL.LIb;
using STL.Statements;

namespace STL.Compiler.Native
{
    internal sealed partial class NativeCompiler
    {
        // A closure is a traced record containing a descriptor ID followed by
        // references to shared, heap-allocated cells. A kind describes the
        // possible descriptors; the record itself selects the actual target.
        private const int FirstClosureKind = 2000;
        private sealed class ClosureShape
        {
            internal ValueKind Kind;
            internal FunctionDefineStatement Definition;
            internal LambdaExpression Expression;
            internal bool Named;
            internal string SelfName;
            internal string[] Names;
            internal ValueKind[] Captures;
        }
        private sealed class ClosureBox
        {
            internal int Slot;
            internal ValueKind Kind;
        }
        private readonly List<ClosureShape> closureShapes = new List<ClosureShape>();
        private readonly Dictionary<ValueKind, List<ClosureShape>> closureTypes =
            new Dictionary<ValueKind, List<ClosureShape>>();
        private readonly Dictionary<string, ValueKind> closureUnions =
            new Dictionary<string, ValueKind>(StringComparer.Ordinal);
        private int nextClosureKind = FirstClosureKind;
        private readonly Dictionary<string, ValueKind> mainBoxes =
            new Dictionary<string, ValueKind>(StringComparer.Ordinal);
        private Dictionary<string, ValueKind> inferringBoxes;
        private FunctionInfo inferringFunction;
        private Dictionary<string, ValueKind?> mainKinds;
        private readonly Dictionary<string, int> globalClosureData = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, ClosureBox> boxes = new Dictionary<string, ClosureBox>(StringComparer.Ordinal);
        private readonly HashSet<string> comprehensionCounters = new HashSet<string>(StringComparer.Ordinal);
        private bool emittingFunction, rootlessClosureFrame;

        private static bool IsClosureKind(ValueKind kind) { return (int)kind >= FirstClosureKind; }
        private static bool IsClosureKind(ValueKind? kind) { return kind.HasValue && IsClosureKind(kind.Value); }

        private static CompilerException ClosureError(string message)
        { return new CompilerException("Native closure: " + message, 0); }

        // Only names referenced by the body (including nested lambdas) can
        // become captures. A nested parameter or comprehension counter hides
        // the name in its own lexical region.
        private static void ClosureNames(object node, HashSet<string> names)
        {
            if (node == null) return;
            if (node is VariableExpression variable) { names.Add(variable.NativeName); return; }
            if (node is FunctionalExpression call)
            {
                names.Add(call.NativeName);
                foreach (var arg in call.NativeArguments) ClosureNames(arg, names);
                return;
            }
            if (node is LambdaExpression lambda)
            {
                var inner = new HashSet<string>(StringComparer.Ordinal);
                ClosureNames(lambda.Body, inner);
                inner.ExceptWith(lambda.Parameters);
                names.UnionWith(inner); return;
            }
            if (node is ArrayComprehensionExpression comprehension)
            {
                ClosureNames(comprehension.Initial, names);
                var inner = new HashSet<string>(StringComparer.Ordinal);
                ClosureNames(comprehension.Condition, inner);
                ClosureNames(comprehension.Increment, inner);
                ClosureNames(comprehension.Selector, inner);
                inner.Remove(comprehension.Variable);
                names.UnionWith(inner); return;
            }
            if (node is BinaryExpression binary) { ClosureNames(binary.NativeLeft, names); ClosureNames(binary.NativeRight, names); return; }
            if (node is ConditionalExpression comparison) { ClosureNames(comparison.NativeLeft, names); ClosureNames(comparison.NativeRight, names); return; }
            if (node is UnaryExpression unary) { ClosureNames(unary.NativeOperand, names); return; }
            if (node is ExplicitTypeExpression explicitType) { ClosureNames(explicitType.NativeOperand, names); return; }
            if (node is TernaryExpression ternary)
            {
                ClosureNames(ternary.Condition, names); ClosureNames(ternary.WhenTrue, names); ClosureNames(ternary.WhenFalse, names); return;
            }
            if (node is ArrayAccesExpression index) { names.Add(index.NativeVariable); ClosureNames(index.NativeIndex, names); return; }
            if (node is AssigmentStatement assignment) { names.Add(assignment.NativeVariable); ClosureNames(assignment.NativeExpression, names); return; }
            if (node is ArrayAssigmentStatement element)
            {
                names.Add(element.NativeVariable); ClosureNames(element.NativeIndex, names); ClosureNames(element.NativeExpression, names); return;
            }
            if (node is BlockStatement block) { foreach (var child in block.NativeStatements) ClosureNames(child, names); return; }
            if (node is ReturnStatement returned) { ClosureNames(returned.NativeExpression, names); return; }
            if (node is FunctionalStatement statement) { ClosureNames(statement.NativeFunction, names); return; }
            if (node is WriteStatement write) { ClosureNames(write.NativeExpression, names); return; }
            if (node is WriteLineStatement line) { ClosureNames(line.NativeExpression, names); return; }
            if (node is IfStatement conditional)
            {
                ClosureNames(conditional.NativeCondition, names); ClosureNames(conditional.NativeThen, names); ClosureNames(conditional.NativeElse, names); return;
            }
            if (node is WhileStatement loop) { ClosureNames(loop.NativeCondition, names); ClosureNames(loop.NativeBody, names); return; }
            if (node is DoWhileStatement doLoop) { ClosureNames(doLoop.NativeCondition, names); ClosureNames(doLoop.NativeBody, names); return; }
            if (node is ForStatement forLoop)
            {
                ClosureNames(forLoop.NativeInitialization, names); ClosureNames(forLoop.NativeCondition, names);
                ClosureNames(forLoop.NativeIncrement, names); ClosureNames(forLoop.NativeBody, names);
            }
        }

        private static void RequireFixedCapture(Dictionary<string, ValueKind> plan, string name, ValueKind kind)
        {
            ValueKind previous;
            if (kind == ValueKind.RuntimeNumeric || (plan.TryGetValue(name, out previous) && previous != kind))
                throw ClosureError("captured variable '" + name + "' must retain a single concrete type.");
            plan[name] = kind;
        }

        private ValueKind? DescribeLambda(LambdaExpression lambda, Dictionary<string, ValueKind?> locals, bool infer, string self = null)
        {
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            ClosureNames(lambda, referenced);
            var names = new List<string>();
            foreach (string parameter in lambda.Parameters)
                if (parameter == "pi" || parameter == "e" || parameter == "zero" || staticLambdaNames.Contains(parameter))
                    throw ClosureError("invalid parameter '" + parameter + "'.");
            foreach (string name in referenced)
            {
                if (name == "pi" || name == "e" || name == "zero") continue;
                if (locals.ContainsKey(name) || name == self) names.Add(name);
            }
            names.Sort(StringComparer.Ordinal);
            var captures = new ValueKind[names.Count];
            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i];
                if (name == self) continue; // descriptor is its own recursive capture type
                if (!locals[name].HasValue) return null;
                if (comprehensionCounters.Contains(name))
                    throw ClosureError("capturing an array-comprehension counter is not supported yet.");
                captures[i] = locals[name].Value;
                if (infer) RequireFixedCapture(inferringBoxes, name, captures[i]);
            }

            foreach (ClosureShape shape in closureShapes)
            {
                if (!ReferenceEquals(shape.Expression, lambda) || shape.Names.Length != names.Count || shape.SelfName != self) continue;
                bool same = true;
                for (int i = 0; i < names.Count; i++)
                    same &= shape.Names[i] == names[i] && (names[i] == self || shape.Captures[i] == captures[i]);
                if (same)
                {
                    if (infer && self != null) RequireFixedCapture(inferringBoxes, self, shape.Kind);
                    return shape.Kind;
                }
            }
            if (!infer) throw ClosureError("unresolved lambda descriptor.");
            if (closureShapes.Count >= 128) throw ClosureError("lambda descriptor limit (128) exceeded.");
            var created = new ClosureShape
            {
                Kind = (ValueKind)nextClosureKind++, Expression = lambda, SelfName = self,
                Definition = new FunctionDefineStatement("$lambda" + closureShapes.Count,
                    new List<string>(lambda.Parameters), lambda.Body),
                Names = names.ToArray(), Captures = captures
            };
            if (self != null)
            {
                created.Captures[names.IndexOf(self)] = created.Kind;
                RequireFixedCapture(inferringBoxes, self, created.Kind);
            }
            closureShapes.Add(created);
            closureTypes.Add(created.Kind, new List<ClosureShape> { created });
            inferenceChanged = true;
            return created.Kind;
        }

        private ValueKind? InferLambdaBinding(AssigmentStatement binding, Dictionary<string, ValueKind?> locals)
        {
            var lambda = binding.NativeExpression as LambdaExpression;
            if (lambda == null || locals.ContainsKey(binding.NativeVariable))
                return InferExpression(binding.NativeExpression, locals);
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            ClosureNames(lambda, referenced);
            return DescribeLambda(lambda, locals, true, referenced.Contains(binding.NativeVariable) ? binding.NativeVariable : null);
        }

        private ValueKind NamedFunctionClosure(FunctionDefineStatement definition, bool infer)
        {
            foreach (var shape in closureShapes)
                if (shape.Named && ReferenceEquals(shape.Definition, definition)) return shape.Kind;
            if (!infer) throw ClosureError("unresolved named function value.");
            if (closureShapes.Count >= 128) throw ClosureError("lambda descriptor limit (128) exceeded.");
            var created = new ClosureShape
            {
                Named = true, Kind = (ValueKind)nextClosureKind++, Definition = definition,
                Names = new string[0], Captures = new ValueKind[0]
            };
            closureShapes.Add(created);
            closureTypes.Add(created.Kind, new List<ClosureShape> { created });
            inferenceChanged = true;
            return created.Kind;
        }

        private ValueKind UnionClosures(ValueKind left, ValueKind right)
        {
            if (left == right) return left;
            var members = new List<ClosureShape>(closureTypes[left]);
            foreach (ClosureShape shape in closureTypes[right])
                if (!members.Contains(shape)) members.Add(shape);
            members.Sort((a, b) => ((int)a.Kind).CompareTo((int)b.Kind));
            if (members.Count == 1) return members[0].Kind;
            var key = new System.Text.StringBuilder();
            foreach (var shape in members) key.Append((int)shape.Kind).Append(',');
            ValueKind kind;
            if (!closureUnions.TryGetValue(key.ToString(), out kind))
            {
                kind = (ValueKind)nextClosureKind++;
                closureUnions.Add(key.ToString(), kind);
                closureTypes.Add(kind, members);
            }
            return kind;
        }

        private bool FitsClosure(ValueKind actual, ValueKind expected)
        {
            if (actual == expected) return true;
            if (!IsClosureKind(actual) || !IsClosureKind(expected)) return false;
            foreach (var shape in closureTypes[actual])
                if (!closureTypes[expected].Contains(shape)) return false;
            return true;
        }

        private ValueKind? MergeClosureResult(ValueKind? a, ValueKind? b)
        {
            if (!a.HasValue || !b.HasValue) return a ?? b;
            if (a == b) return a;
            if (IsClosureKind(a) && IsClosureKind(b)) return UnionClosures(a.Value, b.Value);
            throw ClosureError("possible call targets return incompatible types.");
        }

        private FunctionInfo ClosureSpecialization(ClosureShape shape, ValueKind[] args, bool infer)
        {
            if (args.Length != shape.Definition.NativeParameters.Count)
                throw ClosureError("incorrect argument count (expected " + shape.Definition.NativeParameters.Count + ").");
            if (Array.IndexOf(args, ValueKind.RuntimeNumeric) >= 0)
                throw ClosureError("explicitly convert runtime-typed numeric arguments.");
            FunctionInfo info;
            if (infer)
            {
                info = GetSpecialization(shape.Definition, args);
                if (!shape.Named) info.Closure = shape;
            }
            else if (!specializations.TryGetValue(Signature(shape.Definition.NativeName, args), out info) ||
                     !info.ReturnKind.HasValue)
                throw ClosureError("unresolved call specialization.");
            return info;
        }

        private bool InferCallable(string name, Dictionary<string, ValueKind?> locals, out ValueKind? type)
        {
            if (foreignFunctions.ContainsKey(name) || IsMachineIntrinsic(name)) { type = null; return false; }
            if (locals.TryGetValue(name, out type)) return !type.HasValue || IsClosureKind(type);
            // Main lives until program exit. Named functions may access a
            // global callable through its rooted main-frame cell.
            if (inferringFunction != null && mainKinds != null &&
                mainKinds.TryGetValue(name, out type) && (!type.HasValue || IsClosureKind(type)))
            {
                if (type.HasValue) RequireFixedCapture(mainBoxes, name, type.Value);
                return true;
            }
            type = null; return false;
        }

        private ValueKind? InferClosureCall(FunctionalExpression call, ValueKind? callable, Dictionary<string, ValueKind?> locals)
        {
            var types = new ValueKind[call.NativeArguments.Count];
            bool known = callable.HasValue;
            for (int i = 0; i < types.Length; i++)
            {
                ValueKind? arg = InferExpression(call.NativeArguments[i], locals);
                if (arg.HasValue) types[i] = arg.Value;
                else known = false;
            }
            if (!known) return null;
            ValueKind? result = null;
            foreach (var shape in closureTypes[callable.Value])
                result = MergeClosureResult(result, ClosureSpecialization(shape, types, true).ReturnKind);
            return result;
        }

        private void InitializeClosureBoxes(Dictionary<string, ValueKind> plan, ClosureShape incoming, int environment)
        {
            boxes.Clear();
            if (incoming != null)
            {
                for (int i = 0; i < incoming.Names.Length; i++)
                {
                    string name = incoming.Names[i];
                    int slot = emitter.NewVariableSlot();
                    emitter.LoadClosureField(environment, i + 1);
                    emitter.StoreSlot(slot);
                    boxes.Add(name, new ClosureBox { Kind = incoming.Captures[i], Slot = slot });
                    variables.Add(name, slot); kinds.Add(name, incoming.Captures[i]); assigned.Add(name);
                }
            }
            var ordered = new List<string>(plan.Keys);
            ordered.Sort(StringComparer.Ordinal);
            foreach (string name in ordered)
            {
                if (boxes.ContainsKey(name)) continue;
                ValueKind kind = plan[name];
                int cell = emitter.NewVariableSlot();
                emitter.LoadNumber(1); emitter.NewArray(); emitter.StoreSlot(cell);
                if (assigned.Contains(name))
                {
                    if (kinds[name] != kind) throw ClosureError("captured variable '" + name + "' changes type.");
                    emitter.LoadSlot(variables[name]);
                    emitter.StoreClosureField(cell, 0);
                    emitter.ClearNamedRoot(variables[name]);
                }
                boxes.Add(name, new ClosureBox { Kind = kind, Slot = cell });
                if (!emittingFunction)
                {
                    int data = emitter.NewClosureGlobal();
                    globalClosureData.Add(name, data);
                    emitter.LoadSlot(cell); emitter.StoreClosureGlobal(data);
                }
            }
        }

        private void LoadNamedValue(string name, int ordinarySlot)
        {
            ClosureBox box;
            if (boxes.TryGetValue(name, out box)) emitter.LoadClosureField(box.Slot, 0);
            else emitter.LoadSlot(ordinarySlot);
        }

        private bool StoreBoxedValue(string name, ValueKind kind)
        {
            ClosureBox box;
            if (!boxes.TryGetValue(name, out box)) return false;
            if (kind != box.Kind)
                throw ClosureError("captured variable '" + name + "' must retain a single concrete type.");
            emitter.StoreClosureField(box.Slot, 0);
            variables[name] = box.Slot; kinds[name] = box.Kind;
            assigned.Add(name); uncertain.Remove(name);
            return true;
        }

        private ValueKind EmitLambda(LambdaExpression lambda)
        {
            if (rootlessClosureFrame) throw ClosureError("closures require a GC-rooted frame.");
            var locals = new Dictionary<string, ValueKind?>(StringComparer.Ordinal);
            foreach (string name in assigned)
                if (kinds.ContainsKey(name)) locals[name] = kinds[name];
            string self = null;
            foreach (var shape in closureShapes)
            {
                ClosureBox cell;
                if (ReferenceEquals(shape.Expression, lambda) && shape.SelfName != null &&
                    boxes.TryGetValue(shape.SelfName, out cell) && cell.Kind == shape.Kind &&
                    !locals.ContainsKey(shape.SelfName)) { self = shape.SelfName; break; }
            }
            ValueKind? kind = DescribeLambda(lambda, locals, false, self);
            if (!kind.HasValue) throw ClosureError("cannot infer lambda descriptor.");
            return EmitClosureRecord(closureTypes[kind.Value][0]);
        }

        private ValueKind EmitNamedFunctionClosure(FunctionDefineStatement definition)
        {
            return EmitClosureRecord(closureTypes[NamedFunctionClosure(definition, false)][0]);
        }

        private ValueKind EmitClosureRecord(ClosureShape shape)
        {
            if (rootlessClosureFrame) throw ClosureError("closures require a GC-rooted frame.");
            int record = emitter.NewSlot();
            emitter.LoadNumber(shape.Names.Length + 1); emitter.NewArray(); emitter.StoreSlot(record);
            emitter.LoadInteger((ulong)shape.Kind); emitter.StoreClosureField(record, 0);
            for (int i = 0; i < shape.Names.Length; i++)
            {
                ClosureBox box;
                if (!boxes.TryGetValue(shape.Names[i], out box))
                    throw ClosureError("missing shared capture cell '" + shape.Names[i] + "'.");
                emitter.LoadSlot(box.Slot); emitter.StoreClosureField(record, i + 1);
            }
            emitter.LoadSlot(record);
            return shape.Kind;
        }

        private bool EmittedCallable(string name, out ValueKind kind)
        {
            if (foreignFunctions.ContainsKey(name) || IsMachineIntrinsic(name)) { kind = ValueKind.Number; return false; }
            if (uncertain.Contains(name)) throw ClosureError("call target '" + name + "' has no definite type.");
            if (assigned.Contains(name) && kinds.TryGetValue(name, out kind)) return IsClosureKind(kind);
            int data;
            if (emittingFunction && globalClosureData.TryGetValue(name, out data) && mainBoxes.TryGetValue(name, out kind))
                return IsClosureKind(kind);
            kind = ValueKind.Number; return false;
        }

        private void LoadCallable(string name)
        {
            if (rootlessClosureFrame) throw ClosureError("closure values require a GC-rooted frame.");
            int slot;
            if (assigned.Contains(name) && variables.TryGetValue(name, out slot)) LoadNamedValue(name, slot);
            else
            {
                emitter.LoadClosureGlobal(globalClosureData[name]);
                int globalCell = emitter.NewSlot(); emitter.StoreSlot(globalCell);
                emitter.LoadClosureField(globalCell, 0);
            }
        }

        private ValueKind EmitClosureCall(FunctionalExpression call, ValueKind callable)
        {
            if (rootlessClosureFrame) throw ClosureError("closure calls require a GC-rooted frame.");
            // Hidden first argument carries the environment. Explicit
            // arguments are evaluated left-to-right exactly once.
            int first = emitter.NewSlot();
            var types = new ValueKind[call.NativeArguments.Count];
            for (int i = 0; i < types.Length; i++) emitter.NewSlot();
            for (int i = 0; i < types.Length; i++)
            {
                types[i] = EmitExpression(call.NativeArguments[i]);
                emitter.StoreSlot(first + (i + 1) * 8);
            }
            LoadCallable(call.NativeName); emitter.StoreSlot(first);
            emitter.LoadClosureField(first, 0);
            int tag = emitter.NewSlot(); emitter.StoreSlot(tag);
            var end = new X64Emitter.Label();
            ValueKind? result = null;
            foreach (ClosureShape shape in closureTypes[callable])
            {
                FunctionInfo info = ClosureSpecialization(shape, types, false);
                var next = new X64Emitter.Label();
                emitter.JumpIfTagDiffers(tag, (ulong)shape.Kind, next);
                emitter.Call(info.Entry, shape.Named ? (types.Length == 0 ? -1 : first + 8) : first);
                emitter.Jump(end);
                emitter.Mark(next);
                result = MergeClosureResult(result, info.ReturnKind);
            }
            emitter.RuntimeFailure("invalid closure descriptor");
            emitter.Mark(end);
            return result.Value;
        }
    }
}

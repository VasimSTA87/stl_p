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
    internal sealed class NativeCompiler
    {
        private readonly X64Emitter emitter = new X64Emitter();
        private readonly Dictionary<string, int> variables = new Dictionary<string, int>(StringComparer.Ordinal);
        private enum ValueKind { Number, String, Array, Null, StringArray }

        private static bool IsArrayKind(ValueKind kind)
        { return kind == ValueKind.Array || kind == ValueKind.StringArray; }

        private static bool IsNumericKind(ValueKind kind)
        { return kind == ValueKind.Number || kind == ValueKind.Null; }

        // Null has its own static kind, with a zero payload for numeric contexts.
        // Text conversion must retain the literal spelling used by NullValue.
        private void ConvertToText(ValueKind kind)
        {
            if (kind == ValueKind.Null) emitter.LoadString("null");
            else if (kind == ValueKind.Number) emitter.NumberToString();
            else if (kind != ValueKind.String)
                throw new CompilerException("Native: array-to-text conversion is not supported.", 0);
        }
        private readonly Dictionary<string, ValueKind> kinds = new Dictionary<string, ValueKind>(StringComparer.Ordinal);

        private HashSet<string> assigned = new HashSet<string>(StringComparer.Ordinal);
        private readonly Stack<X64Emitter.Label> breakTargets = new Stack<X64Emitter.Label>();
        private readonly Stack<X64Emitter.Label> continueTargets = new Stack<X64Emitter.Label>();
        private int controlDepth;
        private readonly Dictionary<string, FunctionDefineStatement> functions = new Dictionary<string, FunctionDefineStatement>(StringComparer.Ordinal);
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
            internal ValueKind? ReturnKind;
            internal X64Emitter.Label Entry = new X64Emitter.Label();
        }

        private NativeCompiler()
        {
            InitializeNumber("pi", Math.PI);
            InitializeNumber("e", Math.E);
            InitializeNumber("zero", 0);
        }

        private void InitializeNumber(string name, double value)
        {
            int slot = emitter.NewVariableSlot();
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

        private static byte[] CompileProject(string source, string baseDirectory, string sourceFile)
        {
            string root = Path.GetFullPath(string.IsNullOrEmpty(baseDirectory)
                ? AppDomain.CurrentDomain.BaseDirectory : baseDirectory);
            var tokens = new Lexer(source ?? string.Empty, sourceFile).Tokenize();
            Statement program = new STL.Parser.Parser(tokens, sourceFile).Parse();
            var compiler = new NativeCompiler();
            var expanded = new BlockStatement();
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(sourceFile) && sourceFile != "<main>")
                active.Add(Path.GetFullPath(Path.Combine(root, sourceFile)));
            compiler.ExpandImports(program, expanded, root, active, loaded, false);
            compiler.PrepareWindowImports();
            var foreignImports = compiler.EmitProgram(expanded);
            byte[] code = compiler.emitter.Finish();
            return PeWriter.Build(code, compiler.emitter.Frames, compiler.emitter.StringData, foreignImports,
                compiler.emitter.ForeignIatStart, compiler.emitter.ForeignIatSize, UsesWindowsSubsystem(source));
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
        // Restrict modules to public functions until global storage and per-file
        // access semantics are shared by both interpreter and native backend.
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
                    var definition = child as FunctionDefineStatement;
                    if (isModule && (definition == null || definition.NativeAccess != AccessModifier.Public))
                        throw new CompilerException("Native: imported STL modules may contain only imports and public functions.", 0);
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
                if (foreignFunctions.ContainsKey(name) || name == "extern" || name == "utf16Decode" || name == "parallelPair" || name == "parallelMap")
                    throw new CompilerException("Native: function conflicts with extern declaration: '" + name + "'.", 0);
                if (functions.ContainsKey(name))
                    throw new CompilerException("Native: duplicate function '" + name + "'.", 0);
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (string parameter in definition.NativeParameters)
                {
                    RejectRegister(parameter);
                    if (parameter == "pi" || parameter == "e" || parameter == "zero" || !names.Add(parameter))
                        throw new CompilerException("Native: invalid or duplicate parameter '" + parameter + "'.", 0);
                }
                functions.Add(name, definition);
            }
            InferSignatures(root);
            PrepareParallelImports();
            var foreignImports = emitter.PrepareForeignImports(foreignOrder);
            foreach (Statement child in root.NativeStatements)
                if (!(child is FunctionDefineStatement)) EmitStatement(child);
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
            emitter.EmitHeapRuntime();
            return foreignImports;
        }

        private void EmitFunction(FunctionInfo info)
        {
            // Each invocation owns its local variables and temporary slots.
            variables.Clear(); kinds.Clear(); assigned.Clear();
            controlDepth = 0;
            returnTarget = new X64Emitter.Label();
            activeReturnKind = info.ReturnKind.Value;
            emitter.Mark(info.Entry);
            // Only verified, numeric-only one-argument specializations can run
            // without registering a root frame. The worker never touches GC state.
            bool worker = info.ParameterKinds.Length == 1 && info.ParameterKinds[0] == ValueKind.Number &&
                parallelEntries.ContainsKey(info.Definition.NativeName);
            emitter.BeginFrame(!worker);
            var parameters = info.Definition.NativeParameters;
            for (int i = 0; i < parameters.Count; i++)
            {
                int slot = emitter.NewVariableSlot();
                variables.Add(parameters[i], slot);
                kinds.Add(parameters[i], info.ParameterKinds[i]);
                assigned.Add(parameters[i]);
                emitter.LoadArgument(i);
                emitter.StoreSlot(slot);
            }
            InitializeNumber("pi", Math.PI);
            InitializeNumber("e", Math.E);
            InitializeNumber("zero", 0);
            EmitStatement(info.Definition.NativeBody);
            emitter.LoadNumber(0); // Falling off the body returns zero.
            emitter.Mark(returnTarget);
            emitter.EndFrame(false);
            returnTarget = null;
        }

        // The native ABI already carries all supported values as raw 64-bit
        // words. Specialize each function by its argument types, rather than
        // introducing runtime type tags or a second parser.
        private static string Signature(string name, ValueKind[] parameters)
        {
            var key = new System.Text.StringBuilder(name).Append(':');
            foreach (ValueKind parameter in parameters) key.Append((int)parameter);
            return key.ToString();
        }

        private FunctionInfo GetSpecialization(FunctionDefineStatement definition, ValueKind[] parameters)
        {
            string key = Signature(definition.NativeName, parameters);
            FunctionInfo info;
            if (specializations.TryGetValue(key, out info)) return info;
            if (functionOrder.Count >= 256)
                throw new CompilerException("Native: function specialization limit (256) exceeded.", 0);
            info = new FunctionInfo { Definition = definition, ParameterKinds = parameters };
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
                foreach (Statement child in root.NativeStatements)
                    if (!(child is FunctionDefineStatement)) InferStatement(child, main, null);
                for (int i = 0; i < functionOrder.Count; i++)
                {
                    FunctionInfo info = functionOrder[i];
                    var locals = InitialKinds();
                    for (int j = 0; j < info.ParameterKinds.Length; j++)
                        locals.Add(info.Definition.NativeParameters[j], info.ParameterKinds[j]);
                    InferStatement(info.Definition.NativeBody, locals, info);
                    if (CanFallThrough(info.Definition.NativeBody))
                        MergeReturn(info, ValueKind.Number);
                }
            } while (inferenceChanged);
            foreach (FunctionInfo info in functionOrder)
                if (!info.ReturnKind.HasValue)
                    throw new CompilerException("Native: cannot infer return type of '" +
                        info.Definition.NativeName + "'; a recursive function needs a concrete base return.", 0);
            foreach (var worker in parallelEntries)
                if (specializations[Signature(worker.Key, new[] { ValueKind.Number })].ReturnKind != ValueKind.Number)
                    throw new CompilerException("Native parallelPair: worker must return a number.", 0);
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
            RejectRegister(parameter);
            var locals = InitialKinds();
            if (locals.ContainsKey(parameter))
                throw new CompilerException("STL parallel worker has an invalid parameter.", 0);
            locals.Add(parameter, ValueKind.Number);
            RequireWorkerBody(worker.NumericWorkerBody);
            var compiler = new NativeCompiler();
            var info = new FunctionInfo
            {
                Definition = new FunctionDefineStatement(name, new List<string> { parameter }, worker.NumericWorkerBody),
                ParameterKinds = new[] { ValueKind.Number }
            };
            compiler.InferStatement(worker.NumericWorkerBody, locals, info);
            if (CanFallThrough(worker.NumericWorkerBody)) compiler.MergeReturn(info, ValueKind.Number);
            if (info.ReturnKind != ValueKind.Number)
                throw new CompilerException("STL parallel worker must return a number.", 0);
            // Emission also catches unsupported operators, illegal break/continue
            // and loop-local reads which inference alone cannot reject.
            compiler.emitter.EndFrame(true);
            compiler.parallelEntries.Add(name, new X64Emitter.Label());
            compiler.EmitFunction(info);
        }

        private static void RequireWorkerExpression(Expression expression)
        {
            var literal = expression as ValueExpression;
            if (literal != null && literal.NativeValue is DoubleValue) return;
            var variable = expression as VariableExpression;
            if (variable != null) { RejectRegister(variable.NativeName); return; }
            var binary = expression as BinaryExpression;
            if (binary != null) { RequireWorkerExpression(binary.NativeLeft); RequireWorkerExpression(binary.NativeRight); return; }
            var comparison = expression as ConditionalExpression;
            if (comparison != null) { RequireWorkerExpression(comparison.NativeLeft); RequireWorkerExpression(comparison.NativeRight); return; }
            var unary = expression as UnaryExpression;
            if (unary != null) { RequireWorkerExpression(unary.NativeOperand); return; }
            throw new CompilerException("Native parallelPair: worker expressions must be numeric and contain no calls or references.", 0);
        }

        private static void RequireWorkerBody(Statement statement)
        {
            var block = statement as BlockStatement;
            if (block != null) { foreach (Statement child in block.NativeStatements) RequireWorkerBody(child); return; }
            var assignment = statement as AssigmentStatement;
            if (assignment != null)
            {
                RejectRegister(assignment.NativeVariable);
                RequireWorkerExpression(assignment.NativeExpression);
                return;
            }
            var returned = statement as ReturnStatement;
            if (returned != null) { RequireWorkerExpression(returned.NativeExpression); return; }
            var conditional = statement as IfStatement;
            if (conditional != null)
            {
                RequireWorkerExpression(conditional.NativeCondition); RequireWorkerBody(conditional.NativeThen);
                if (conditional.NativeElse != null) RequireWorkerBody(conditional.NativeElse);
                return;
            }
            var loop = statement as WhileStatement;
            if (loop != null) { RequireWorkerExpression(loop.NativeCondition); RequireWorkerBody(loop.NativeBody); return; }
            var post = statement as DoWhileStatement;
            if (post != null) { RequireWorkerExpression(post.NativeCondition); RequireWorkerBody(post.NativeBody); return; }
            var counted = statement as ForStatement;
            if (counted != null)
            {
                RequireWorkerBody(counted.NativeInitialization); RequireWorkerExpression(counted.NativeCondition);
                RequireWorkerBody(counted.NativeBody); RequireWorkerBody(counted.NativeIncrement); return;
            }
            if (statement is BreakStatement || statement is ContinueStatement) return;
            throw new CompilerException("Native parallelPair: worker must contain only local numeric computation and control flow.", 0);
        }

        private static ValueKind[] DialogParameterKinds()
        { return new[] { ValueKind.Number, ValueKind.Number, ValueKind.Number, ValueKind.Number }; }

        private void MergeReturn(FunctionInfo info, ValueKind? kind)
        {
            if (!kind.HasValue) return;
            if (info.ReturnKind.HasValue && info.ReturnKind.Value != kind.Value)
                throw new CompilerException("Native: inconsistent return types in '" +
                    info.Definition.NativeName + "' (including implicit zero).", 0);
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
                foreach (Statement child in block.NativeStatements) InferStatement(child, locals, function);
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
                locals[FieldKey(fieldAssignment.NativeStructureName, fieldAssignment.NativeFieldName)] =
                    InferExpression(fieldAssignment.NativeExpression, locals);
                return;
            }
            var assignment = statement as AssigmentStatement;
            if (assignment != null)
            {
                locals[assignment.NativeVariable] = InferExpression(assignment.NativeExpression, locals);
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
                MergeReturn(function, InferExpression(returned.NativeExpression, locals));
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
                locals.Clear();
                foreach (var pair in left)
                {
                    ValueKind? other;
                    if (right.TryGetValue(pair.Key, out other))
                        locals.Add(pair.Key, pair.Value == other ? pair.Value : null);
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
            if (expression is ExplicitTypeExpression)
                throw new CompilerException("Native: explicit sized types are currently supported only by the interpreter.", 0);
            var literal = expression as ValueExpression;
            if (literal != null)
            {
                if (literal.NativeValue is DoubleValue) return ValueKind.Number;
                if (literal.NativeValue is StringValue) return ValueKind.String;
                if (literal.NativeValue is NullValue) return ValueKind.Null;
                throw new CompilerException("Native: unsupported literal type " +
                    (literal.NativeValue == null ? "null reference" : literal.NativeValue.GetType().Name) + ".", 0);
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
                    throw new CompilerException("Native: variable '" + variable.NativeName + "' is not definitely assigned.", 0);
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
                return kind == ValueKind.String || kind == ValueKind.StringArray ? ValueKind.String : ValueKind.Number;
            }
            var binary = expression as BinaryExpression;
            if (binary != null)
            {
                ValueKind? left = InferExpression(binary.NativeLeft, locals);
                ValueKind? right = InferExpression(binary.NativeRight, locals);
                if (binary.NativeOperator != "+") return ValueKind.Number;
                if (left == ValueKind.String || right == ValueKind.String) return ValueKind.String;
                if (left.HasValue && right.HasValue) return ValueKind.Number;
                return null;
            }
            var comparison = expression as ConditionalExpression;
            if (comparison != null)
            {
                InferExpression(comparison.NativeLeft, locals);
                InferExpression(comparison.NativeRight, locals);
                return ValueKind.Number;
            }
            var unary = expression as UnaryExpression;
            if (unary != null)
            {
                InferExpression(unary.NativeOperand, locals);
                return ValueKind.Number;
            }
            var call = expression as FunctionalExpression;
            if (call != null)
            {
                var args = call.NativeArguments;
                var types = new ValueKind[args.Count];
                bool known = true;
                for (int i = 0; i < args.Count; i++)
                {
                    ValueKind? arg = InferExpression(args[i], locals);
                    if (arg.HasValue) types[i] = arg.Value;
                    else known = false;
                }
                FunctionDefineStatement definition;
                if (functions.TryGetValue(call.NativeName, out definition))
                {
                    if (args.Count != definition.NativeParameters.Count)
                        throw new CompilerException("Native: incorrect argument count for '" + call.NativeName + "'.", 0);
                    return known ? GetSpecialization(definition, types).ReturnKind : null;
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
                        if (known && types[i] != ForeignArgumentKind(foreign.Parameters[i]))
                            throw new CompilerException("Native: incorrect extern argument type for '" + call.NativeName + "'.", 0);
                    }
                    return ValueKind.Number;
                }
                if (IsKernel32Function(call.NativeName))
                {
                    if (!kernel32Imported)
                        throw new CompilerException("Native: import kernel32 dll before calling '" + call.NativeName + "'.", 0);
                    return ValueKind.Number;
                }
                switch (call.NativeName)
                {
                    case "newArray": case "newNDArray": case "newMatrix": case "arrGetArray": return ValueKind.Array;
                    case "stringToArray": return ValueKind.StringArray;
                    case "arrGetString": case "input": case "readf": case "utf16Decode": return ValueKind.String;
                    case "arrSet": return args.Count >= 3 && known ? (ValueKind?)types[args.Count - 1] : null;
                    case "len": case "arrGet": case "matrixGet": case "matrixRows": case "matrixCols":
                    case "gcCollect": case "gcLiveBytes":
                    case "sin": case "cos": case "tan": case "toNum":
                    case "existsFile": case "writef": case "appendText": case "copy": case "move": case "del":
                    case "band": case "bor": case "bxor": case "bnot": case "bshl": case "bshr": return ValueKind.Number;
                    case "matrixSet": return args.Count == 4 && known ? (ValueKind?)types[3] : null;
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
                // Evaluate every argument first (as the interpreter does), retaining
                // original references across any allocation in later arguments.
                for (int i = 0; i < arguments.Count; i++)
                {
                    ValueKind kind = EmitExpression(arguments[i]);
                    if (kind != ForeignArgumentKind(foreign.Parameters[i]))
                        throw new CompilerException("Native: incorrect extern argument type for '" + call.NativeName + "'.", 0);
                    originals[i] = emitter.NewSlot();
                    emitter.StoreSlot(originals[i]);
                }
                int bufferIndex = -1;
                for (int i = 0; i < arguments.Count; i++)
                {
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
                            foreign.MinimumBufferLength, foreign.BufferSizeMessage);
                    }
                    else
                    {
                        emitter.LoadSlot(originals[i]);
                        slots[i] = emitter.PrepareForeignArgument(foreign.Parameters[i], foreign.IsGdiHandleArgument(i));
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
                emitter.ForeignCall(foreign, slots, discardMessageResult);
                if (dialogBuffer >= 0) slots[0] = dialogBuffer;
                if (bufferIndex >= 0)
                {
                    int result = emitter.NewSlot(); emitter.StoreSlot(result);
                    emitter.CopyForeignBufferBack(originals[bufferIndex], slots[bufferIndex]);
                    emitter.LoadSlot(result);
                }
                return ValueKind.Number;
            }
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
            if (!specializations.TryGetValue(Signature(call.NativeName, types), out info) || !info.ReturnKind.HasValue)
                throw new CompilerException("Native: unresolved function specialization for '" + call.NativeName + "'.", 0);
            emitter.Call(info.Entry, first);
            return info.ReturnKind.Value;
        }

        private ValueKind EmitBuiltin(FunctionalExpression call, bool discardResult)
        {
            var args = call.NativeArguments;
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
                    if (conversionKind == ValueKind.String) emitter.StringToNumber();
                    else if (!IsNumericKind(conversionKind))
                        throw new CompilerException("Native: a number or numeric string is required.", 0);
                    if (call.NativeName != "toNum") emitter.MathUnary(call.NativeName);
                    return ValueKind.Number;
                case "utf16Decode":
                    if (args.Count != 2) throw BuiltinArity(call.NativeName, 2);
                    RequireArray(args[0]); int utf16Array = emitter.NewSlot(); emitter.StoreSlot(utf16Array);
                    RequireNumber(args[1]); emitter.DecodeUtf16(utf16Array);
                    return ValueKind.String;
                case "input":
                    if (args.Count != 0) throw BuiltinArity(call.NativeName, 0);
                    emitter.ReadLine();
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
                        case "readf": emitter.FileRead(path); return ValueKind.String;
                        case "existsFile": emitter.FileExists(path); break;
                        case "writef": emitter.FileWrite(path, -1, false); break;
                        case "appendText": emitter.FileWrite(path, other, true); break;
                        case "copy": case "move": emitter.FileTransfer(path, other, fileOperation == "copy"); break;
                        case "del": emitter.FileDelete(path); break;
                    }
                    return ValueKind.Number;
                case "band": case "bor": case "bxor": case "bshl": case "bshr":
                    if (args.Count != 2) throw BuiltinArity(call.NativeName, 2);
                    RequireNumber(args[0]); int bitLeft = emitter.NewSlot(); emitter.StoreSlot(bitLeft);
                    RequireNumber(args[1]);
                    string bitOperator = call.NativeName == "band" ? "&" : call.NativeName == "bor" ? "|" :
                        call.NativeName == "bxor" ? "^" : call.NativeName == "bshl" ? "<<" : ">>";
                    emitter.Bitwise(bitOperator, bitLeft); return ValueKind.Number;
                case "bnot":
                    if (args.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    RequireNumber(args[0]); emitter.BitwiseNot(); return ValueKind.Number;
                case "gcCollect":
                    if (args.Count != 0) throw BuiltinArity(call.NativeName, 0);
                    emitter.GcCollect();
                    return ValueKind.Number;
                case "gcLiveBytes":
                    if (args.Count != 0) throw BuiltinArity(call.NativeName, 0);
                    emitter.GcLiveBytes();
                    return ValueKind.Number;
                case "newArray":
                    if (args.Count == 1)
                    {
                        RequireNumber(args[0]);
                        emitter.NewArray();
                        return ValueKind.Array;
                    }
                    // STL newArray(a,b,...) creates an array of initial values.
                    // Evaluate arguments before allocating, as the interpreter does.
                    var slots = new List<int>();
                    var tags = new List<int>();
                    foreach (Expression arg in args)
                    {
                        tags.Add(ArrayTag(EmitExpression(arg)));
                        int slot = emitter.NewSlot();
                        emitter.StoreSlot(slot);
                        slots.Add(slot);
                    }
                    emitter.LoadNumber(args.Count);
                    emitter.NewArray();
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
                    return ValueKind.Array;
                case "stringToArray":
                    if (args.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    ConvertToText(EmitExpression(args[0]));
                    emitter.StringToArray();
                    return ValueKind.StringArray;
                case "len":
                    if (args.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    ValueKind lengthKind = EmitExpression(args[0]);
                    if (IsArrayKind(lengthKind)) emitter.ArrayLength();
                    else
                    {
                        ConvertToText(lengthKind);
                        emitter.StringLength();
                    }
                    return ValueKind.Number;
                case "newNDArray":
                    if (args.Count < 1 || args.Count > 8)
                        throw new CompilerException("Native: newNDArray expects 1..8 dimensions.", 0);
                    return EmitDimensions(args, false);
                case "newMatrix":
                    if (args.Count != 2 && args.Count != 3)
                        throw new CompilerException("Native: newMatrix expects 2 or 3 arguments.", 0);
                    return EmitDimensions(args, true);
                case "arrGet": case "arrGetString": case "arrGetArray": case "matrixGet":
                    if (args.Count < 2 || (call.NativeName == "matrixGet" && args.Count != 3))
                        throw new CompilerException("Native: array getter expects array and index(es).", 0);
                    ValueKind result = call.NativeName == "arrGetString" ? ValueKind.String :
                        call.NativeName == "arrGetArray" ? ValueKind.Array : ValueKind.Number;
                    EmitIndexedCall(args, false, result);
                    return result;
                case "arrSet": case "matrixSet":
                    if (args.Count < 3 || (call.NativeName == "matrixSet" && args.Count != 4))
                        throw new CompilerException("Native: array setter expects array, index(es), value.", 0);
                    return EmitIndexedCall(args, true, ValueKind.Number);
                case "matrixRows": case "matrixCols":
                    if (args.Count != 1) throw BuiltinArity(call.NativeName, 1);
                    RequireArray(args[0]);
                    if (call.NativeName == "matrixCols")
                    {
                        int matrix = emitter.NewSlot(); emitter.StoreSlot(matrix);
                        emitter.ArrayLength();
                        var empty = new X64Emitter.Label(); var end = new X64Emitter.Label();
                        emitter.JumpIfFalse(empty);
                        emitter.LoadNumber(0); emitter.ArrayGet(matrix, 3); emitter.ArrayLength();
                        emitter.Jump(end); emitter.Mark(empty); emitter.LoadNumber(0); emitter.Mark(end);
                    }
                    else emitter.ArrayLength();
                    return ValueKind.Number;
                default:
                    throw new CompilerException("Native: unknown or unsupported function '" + call.NativeName + "'.", 0);
            }
        }

        private static int ArrayTag(ValueKind kind)
        {
            if (kind == ValueKind.Null)
                throw new CompilerException("Native: null array elements are not supported yet.", 0);
            return kind == ValueKind.Number ? 1 : kind == ValueKind.String ? 2 : 3;
        }

        // Evaluate all call arguments before walking the array, matching the
        // interpreter's function-call evaluation order.
        private ValueKind EmitIndexedCall(IList<Expression> args, bool set, ValueKind result)
        {
            RequireArray(args[0]);
            int current = emitter.NewSlot(); emitter.StoreSlot(current);
            var indices = new List<int>();
            for (int i = 1; i < args.Count - (set ? 1 : 0); i++)
            {
                RequireNumber(args[i]);
                int index = emitter.NewSlot(); emitter.StoreSlot(index); indices.Add(index);
            }
            int value = -1;
            if (set)
            {
                result = EmitExpression(args[args.Count - 1]);
                value = emitter.NewSlot(); emitter.StoreSlot(value);
            }
            for (int i = 0; i < indices.Count - 1; i++)
            {
                emitter.LoadSlot(indices[i]); emitter.ArrayGet(current, 3); emitter.StoreSlot(current);
            }
            int last = indices[indices.Count - 1];
            if (set) emitter.ArraySet(current, last, value, ArrayTag(result));
            else { emitter.LoadSlot(last); emitter.ArrayGet(current, ArrayTag(result)); }
            return result;
        }

        private ValueKind EmitDimensions(IList<Expression> args, bool matrix)
        {
            int count = matrix ? 2 : args.Count;
            var sizes = new List<int>();
            for (int i = 0; i < count; i++)
            {
                RequireNumber(args[i]);
                int slot = emitter.NewSlot(); emitter.StoreSlot(slot); sizes.Add(slot);
            }
            int fill = -1, tag = 1;
            if (matrix)
            {
                if (args.Count == 3) tag = ArrayTag(EmitExpression(args[2]));
                else emitter.LoadNumber(0);
                fill = emitter.NewSlot(); emitter.StoreSlot(fill);
            }
            foreach (int slot in sizes) { emitter.LoadSlot(slot); emitter.CheckArraySize(); }
            EmitDimension(sizes, 0, fill, tag);
            return ValueKind.Array;
        }

        // Emits one runtime loop per dimension. Each level roots its parent
        // before allocating children, including across automatic collection.
        private void EmitDimension(IList<int> sizes, int depth, int fill, int fillTag)
        {
            emitter.LoadSlot(sizes[depth]); emitter.NewArray();
            bool leaf = depth == sizes.Count - 1;
            if (leaf && fill < 0) return;
            int parent = emitter.NewSlot(); emitter.StoreSlot(parent);
            int index = emitter.NewSlot(); emitter.LoadNumber(0); emitter.StoreSlot(index);
            var loop = new X64Emitter.Label(); var end = new X64Emitter.Label();
            emitter.Mark(loop);
            emitter.LoadSlot(parent); emitter.ArrayLength();
            emitter.Compare(ConditionalExpression.Operator.LT, index);
            emitter.JumpIfFalse(end);
            int first = emitter.SlotCount;
            int value = fill;
            if (!leaf)
            {
                EmitDimension(sizes, depth + 1, fill, fillTag);
                value = emitter.NewSlot(); emitter.StoreSlot(value);
            }
            emitter.ArraySet(parent, index, value, leaf ? fillTag : 3);
            emitter.ClearTemporariesSince(first);
            emitter.LoadNumber(1); emitter.Binary("+", index); emitter.StoreSlot(index);
            emitter.Jump(loop); emitter.Mark(end); emitter.LoadSlot(parent);
        }

        private static CompilerException BuiltinArity(string name, int count)
        {
            return new CompilerException("Native: '" + name + "' expects " + count + " argument(s).", 0);
        }

        private void LoadArrayVariable(string name)
        {
            RejectRegister(name);
            int offset;
            if (!assigned.Contains(name) || !variables.TryGetValue(name, out offset))
                throw new CompilerException("Native: variable '" + name + "' is not definitely assigned.", 0);
            if (!IsArrayKind(kinds[name]))
                throw new CompilerException("Native: '" + name + "' is not an array.", 0);
            emitter.LoadSlot(offset);
        }

        private void EmitArraySet(Expression index, Expression value)
        {
            // Save the reference before evaluating index/value; these may call functions.
            int arraySlot = emitter.NewSlot();
            emitter.StoreSlot(arraySlot);
            RequireNumber(index);
            int indexSlot = emitter.NewSlot();
            emitter.StoreSlot(indexSlot);
            ValueKind kind = EmitExpression(value);
            int valueSlot = emitter.NewSlot();
            emitter.StoreSlot(valueSlot);
            emitter.ArraySet(arraySlot, indexSlot, valueSlot, ArrayTag(kind));
        }

        private void EmitWrite(Expression expression, bool newline)
        {
            ValueKind kind = EmitExpression(expression);
            if (IsArrayKind(kind))
                throw new CompilerException("Native: direct array output is not supported; output an element or len(array).", 0);
            if (kind == ValueKind.Null) ConvertToText(kind);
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

        private void StoreNamedValue(string name, ValueKind kind)
        {
            if (controlDepth > 0 && variables.ContainsKey(name) && kinds[name] != kind)
                throw new CompilerException("Native MVP: variable or field '" + name + "' cannot change type inside control flow.", 0);
            kinds[name] = kind;
            int offset;
            if (!variables.TryGetValue(name, out offset))
            {
                offset = emitter.NewVariableSlot();
                variables.Add(name, offset);
            }
            emitter.StoreSlot(offset);
            assigned.Add(name);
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
                types.Add(EmitExpression(structure.NativeInitializers[field]));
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
                foreach (Statement child in block.NativeStatements) EmitStatement(child);
                return;
            }
            var returned = statement as ReturnStatement;
            if (returned != null)
            {
                if (returnTarget == null)
                    throw new CompilerException("Native: return outside a function.", 0);
                if (EmitExpression(returned.NativeExpression) != activeReturnKind)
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
                EmitArraySet(arrayAssignment.NativeIndex, arrayAssignment.NativeExpression);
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
                StoreNamedValue(key, EmitExpression(fieldAssignment.NativeExpression));
                return;
            }
            var assignment = statement as AssigmentStatement;
            if (assignment != null)
            {
                string name = assignment.NativeVariable;
                RejectRegister(name);
                StoreNamedValue(name, EmitExpression(assignment.NativeExpression));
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
                emitter.ClearTemporariesSince(0);
                emitter.Jump(statement is BreakStatement ? breakTargets.Peek() : continueTargets.Peek());
                return;
            }
            throw Unsupported(statement);
        }

        private HashSet<string> CopyAssigned()
        {
            return new HashSet<string>(assigned, StringComparer.Ordinal);
        }

        private void EmitIf(IfStatement conditional)
        {
            var otherwise = new X64Emitter.Label();
            var end = new X64Emitter.Label();
            int firstConditionSlot = emitter.SlotCount;
            RequireNumber(conditional.NativeCondition);
            emitter.ClearTemporariesSince(firstConditionSlot);
            emitter.JumpIfFalse(otherwise);
            var before = CopyAssigned();
            controlDepth++;
            EmitStatement(conditional.NativeThen);
            var thenAssigned = CopyAssigned();
            emitter.Jump(end);
            emitter.Mark(otherwise);
            assigned = before;
            if (conditional.NativeElse != null) EmitStatement(conditional.NativeElse);
            assigned.IntersectWith(thenAssigned);
            controlDepth--;
            emitter.Mark(end);
        }

        private void EmitLoop(Expression condition, Statement body, Statement increment, bool postTest)
        {
            var test = new X64Emitter.Label();
            var start = new X64Emitter.Label();
            var next = new X64Emitter.Label();
            var end = new X64Emitter.Label();
            var before = CopyAssigned();
            controlDepth++;
            breakTargets.Push(end);
            continueTargets.Push(next);
            if (!postTest)
            {
                emitter.Mark(test);
                int firstConditionSlot = emitter.SlotCount;
                RequireNumber(condition);
                emitter.ClearTemporariesSince(firstConditionSlot);
                emitter.JumpIfFalse(end);
            }
            emitter.Mark(start);
            EmitStatement(body);
            emitter.Mark(next);
            // A continue may bypass any assignment in the body. Only facts
            // known before the loop are guaranteed at its next/test point.
            assigned = CopySet(before);
            if (increment != null) EmitStatement(increment);
            if (postTest)
            {
                int firstConditionSlot = emitter.SlotCount;
                RequireNumber(condition);
                emitter.ClearTemporariesSince(firstConditionSlot);
                emitter.JumpIfFalse(end);
                emitter.Jump(start);
            }
            else emitter.Jump(test);
            emitter.Mark(end);
            continueTargets.Pop();
            breakTargets.Pop();
            controlDepth--;
            assigned = before;
        }

        private static HashSet<string> CopySet(HashSet<string> source)
        {
            return new HashSet<string>(source, StringComparer.Ordinal);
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
            RejectRegister(name);
            return assigned.Contains(name) && variables.TryGetValue(name, out slot) && kinds[name] == ValueKind.Number;
        }

        // XMM0 contains binary64 or the raw bits of a string/array pointer.
        private ValueKind EmitExpression(Expression expression)
        {
            if (expression is ExplicitTypeExpression)
                throw new CompilerException("Native: explicit sized types are currently supported only by the interpreter.", 0);
            double folded;
            if (TryFoldNumber(expression, out folded))
            {
                emitter.LoadNumber(folded);
                return ValueKind.Number;
            }
            var call = expression as FunctionalExpression;
            if (call != null)
            {
                return EmitCall(call);
            }
            var arrayAccess = expression as ArrayAccesExpression;
            if (arrayAccess != null)
            {
                string name = arrayAccess.NativeVariable;
                RejectRegister(name);
                int offset;
                if (!assigned.Contains(name) || !variables.TryGetValue(name, out offset))
                    throw new CompilerException("Native: variable '" + name + "' is not definitely assigned.", 0);
                ValueKind kind = kinds[name];
                if (IsNumericKind(kind))
                    throw new CompilerException("Native: numeric/null indexing is not supported.", 0);
                emitter.LoadSlot(offset);
                int arraySlot = emitter.NewSlot();
                emitter.StoreSlot(arraySlot);
                RequireNumber(arrayAccess.NativeIndex);
                if (kind == ValueKind.String)
                {
                    emitter.StringIndex(arraySlot);
                    return ValueKind.String;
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
                    emitter.LoadString(str.ToString());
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
                emitter.LoadSlot(slot);
                return kinds[key];
            }
            var variable = expression as VariableExpression;
            if (variable != null)
            {
                string name = variable.NativeName;
                RejectRegister(name);
                int offset;
                if (!assigned.Contains(name) || !variables.TryGetValue(name, out offset))
                    throw new CompilerException("Native MVP: variable '" + name + "' is not definitely assigned.", 0);
                emitter.LoadSlot(offset);
                return kinds[name];
            }
            var binary = expression as BinaryExpression;
            if (binary != null)
            {
                string operation = binary.NativeOperator;
                bool bitwise = operation == "&" || operation == "|" || operation == "^" || operation == "<<" || operation == ">>";
                if (!bitwise && operation != "+" && operation != "-" && operation != "*" && operation != "/")
                    throw new CompilerException("Native MVP: unsupported binary operator '" + operation + "'.", 0);
                ValueKind left = EmitExpression(binary.NativeLeft);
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
                if (IsNumericKind(left) && IsNumericKind(right))
                {
                    if (bitwise) emitter.Bitwise(operation, temporary);
                    else emitter.Binary(operation, temporary);
                    return ValueKind.Number;
                }
                if (operation != "+" || IsArrayKind(left) || IsArrayKind(right))
                    throw new CompilerException("Native: only concatenation (+) is supported for string arithmetic.", 0);
                int rightSlot = emitter.NewSlot();
                ConvertToText(right);
                emitter.StoreSlot(rightSlot);
                if (left != ValueKind.String)
                {
                    emitter.LoadSlot(temporary);
                    ConvertToText(left);
                    emitter.StoreSlot(temporary);
                }
                emitter.StringConcat(temporary, rightSlot);
                return ValueKind.String;
            }
            var comparison = expression as ConditionalExpression;
            if (comparison != null)
            {
                ValueKind left = EmitExpression(comparison.NativeLeft);
                int temporary = emitter.NewSlot();
                emitter.StoreSlot(temporary);
                ValueKind right = EmitExpression(comparison.NativeRight);
                if (IsNumericKind(left) && IsNumericKind(right))
                    emitter.Compare(comparison.NativeOperator, temporary);
                else if (left == ValueKind.String && !IsArrayKind(right) &&
                    comparison.NativeOperator != ConditionalExpression.Operator.And &&
                    comparison.NativeOperator != ConditionalExpression.Operator.Or)
                {
                    ConvertToText(right);
                    int rightSlot = emitter.NewSlot();
                    emitter.StoreSlot(rightSlot);
                    emitter.StringCompare(comparison.NativeOperator, temporary, rightSlot);
                }
                else throw new CompilerException("Native: unsupported operand types for comparison.", 0);
                return ValueKind.Number;
            }
            var unary = expression as UnaryExpression;
            if (unary != null && (unary.NativeOperator == '-' || unary.NativeOperator == '!' || unary.NativeOperator == '~'))
            {
                RequireNumber(unary.NativeOperand);
                if (unary.NativeOperator == '-') emitter.Negate();
                else if (unary.NativeOperator == '~') emitter.BitwiseNot();
                else emitter.LogicalNot();
                return ValueKind.Number;
            }
            throw Unsupported(expression);
        }

        private int EmitTextArgument(Expression expression, bool allowNumber)
        {
            ValueKind kind = EmitExpression(expression);
            if (IsNumericKind(kind) && allowNumber) ConvertToText(kind);
            else if (kind != ValueKind.String) throw new CompilerException("Native: file operation requires a string.", 0);
            int slot = emitter.NewSlot(); emitter.StoreSlot(slot); return slot;
        }

        private void RequireNumber(Expression expression)
        {
            if (!IsNumericKind(EmitExpression(expression)))
                throw new CompilerException("Native: a numeric expression is required.", 0);
        }

        private void RequireArray(Expression expression)
        {
            if (!IsArrayKind(EmitExpression(expression)))
                throw new CompilerException("Native: an array is required.", 0);
        }

        private static void RejectRegister(string name)
        {
            if (LowLevelRuntime.IsRegister(name))
                throw new CompilerException("Native MVP: simulated register '" + name + "' is not supported.", 0);
        }
        private static CompilerException Unsupported(object node)
        {
            return new CompilerException("Native MVP: unsupported node " + node.GetType().Name + ".", 0);
        }
    }
}

namespace STL.Compiler.Native
{
    internal enum ForeignKind { I32, U32, F64, Utf8, Utf16, NullPointer, Void, I64, U64, F32, Handle, OutBytes, InOutBytes, EnumCallback, DialogCallback, WindowClass, FileDialog }

    internal static class ForeignKinds
    {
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
             "sin cos tan newArray newNDArray newMatrix len dims shape stringToArray arrGet arrSet arrGetString arrGetArray " +
             "matrixGet matrixSet matrixRows matrixCols matrixAdd matrixSub matrixMul matrixTranspose readf writef move copy del " +
             "existsFile appendText input toNum getReg setReg mov regAdd regSub regAnd regOr regXor regShl regShr regNot ptr load store ld st " +
             "band bor bxor bnot bshl bshr addToArr gcCollect gcLiveBytes utf16Decode parallelPair parallelMap GetTickCount64 GetCurrentProcessId GetCurrentThreadId Sleep").Split(' '),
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
            if (alias.Length > 128 || !Letter(alias[0]) || Reserved.Contains(alias))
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
                Result = ParseKind(words[3], true), Parameters = new ForeignKind[args.Count - 4] };
            int bufferCount = 0;
            for (int i = 0; i < signature.Parameters.Length; i++)
            {
                signature.Parameters[i] = ParseKind(words[i + 4], false);
                if (signature.Parameters[i].IsBuffer()) bufferCount++;
            }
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
            for (int i = 0; i < Parameters.Length; i++) if (Parameters[i] != other.Parameters[i]) return false;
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
                if (args.Length != 2 || !(args[0] is ArrayValue) || !(args[1] is DoubleValue))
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
                    var cell = array.GetValue(i) as DoubleValue;
                    if (cell == null) throw new Exception("STL utf16Decode requires initialized numeric cells.");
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
                        if (mutableArray == null) throw new Exception("STL extern: expected a byte array.");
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
                                var item = mutableArray.GetValue(j) as DoubleValue;
                                if (item == null) throw new Exception("STL extern: byte buffer requires initialized numeric cells.");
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
                    var number = args[i] as DoubleValue;
                    if (number == null) throw new Exception("STL extern: expected a number.");
                    double n = number.ToDouble(), integer = Math.Truncate(n);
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

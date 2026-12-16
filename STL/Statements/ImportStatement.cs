using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using STL.LIb;
using STL.Parser;

namespace STL.Statements
{
    internal class ImportStatement : Statement
    {
        public static string BaseDirectory = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly HashSet<string> loadingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> loadedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void ResetModules()
        {
            loadingFiles.Clear();
            loadedFiles.Clear();
        }

        private readonly string typeOfFile;
        private readonly string directory;

        internal string NativeType { get { return typeOfFile; } }
        internal string NativeModule { get { return directory; } }

        public ImportStatement(string type, string dir)
        {
            directory = dir;
            typeOfFile = type;
        }

        private sealed class Kernel32Function : Function
        {
            private readonly string name;
            public Kernel32Function(string name) { this.name = name; }

            [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
            private static extern ulong GetTickCount64();
            [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
            private static extern uint GetCurrentProcessId();
            [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
            private static extern uint GetCurrentThreadId();
            [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
            private static extern void Sleep(uint milliseconds);

            public Value Execute(Value[] args)
            {
                int count = name == "Sleep" ? 1 : 0;
                if (args.Length != count) throw new Exception(name + " expects " + count + " argument(s).");
                switch (name)
                {
                    case "GetTickCount64": return new DoubleValue((double)GetTickCount64());
                    case "GetCurrentProcessId": return new DoubleValue((double)GetCurrentProcessId());
                    case "GetCurrentThreadId": return new DoubleValue((double)GetCurrentThreadId());
                    case "Sleep":
                        if (!(args[0] is DoubleValue)) throw new Exception("Sleep requires a number.");
                        double duration = Math.Truncate(args[0].ToDouble());
                        if (double.IsNaN(duration) || duration < 0 || duration > 60000)
                            throw new Exception("Sleep duration out of range (0..60000 ms).");
                        Sleep((uint)duration);
                        return new DoubleValue(0);
                    default: throw new Exception("Unsupported kernel32 function: " + name);
                }
            }
        }

        public void Execute()
        {
            if (typeOfFile == "stl")
            {
                ExecuteStlFile();
                return;
            }

            if (typeOfFile == "dll" && string.Equals(directory, "kernel32", StringComparison.OrdinalIgnoreCase))
            {
                // This explicitly supported native library is not a CLR assembly.
                foreach (string name in new[] { "GetTickCount64", "GetCurrentProcessId", "GetCurrentThreadId", "Sleep" })
                    Functions.Set(name, new Kernel32Function(name), AccessModifier.Public);
                return;
            }

            if (typeOfFile == "dll" || typeOfFile == "cs")
            {
                List<string> probeDirectories = BuildExternalLibraryProbeDirectories();
                string path = null;

                foreach (string probeDirectory in probeDirectories)
                {
                    string candidatePath = Path.Combine(probeDirectory, directory + "." + typeOfFile);
                    if (File.Exists(candidatePath))
                    {
                        path = candidatePath;
                        break;
                    }
                }

                if (typeOfFile == "dll" && path == null)
                {
                    foreach (string probeDirectory in probeDirectories)
                    {
                        path = TryResolveDllByExportedType(probeDirectory, directory);
                        if (path != null)
                            break;
                    }
                }

                if (!File.Exists(path))
                    throw new StlException(
                        StlErrorKind.Import,
                        "The imported library was not found.",
                        probeDirectories[0]);

                if (typeOfFile == "cs")
                {
                    throw new StlException(
                        StlErrorKind.Import,
                        "A .cs file is C# source code and cannot be loaded as a DLL. Compile it into a .dll and import that DLL instead.",
                        path);
                }
                
                try
                {
                    Assembly assembly = Assembly.LoadFrom(path);
                    Type type = assembly.GetType($"{directory}.{directory}", false)
                        ?? throw new StlException(StlErrorKind.Import, $"The DLL must contain the type {directory}.{directory}.", path);
                    /*MethodInfo method = type.GetMethod("HI", BindingFlags.Public | BindingFlags.Static);
                    if (method == null || method.GetParameters().Length != 0)
                        throw new StlException(StlErrorKind.Import, "The type STD.STD must contain a public static method HI() without parameters.", path);
                    
                    method.Invoke(null, null);
                    */
                    foreach (MethodInfo exportedMethod in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (exportedMethod.IsSpecialName) continue;
                        Functions.Set(exportedMethod.Name, new ReflectionFunction(exportedMethod));
                    }
                }
                catch (StlException)
                {
                    throw;
                }
                catch (FileNotFoundException exception)
                {
                    throw new StlException(
                        StlErrorKind.Import,
                        $"The DLL could not be imported because a dependency is missing: {exception.FileName ?? "unknown"}.",
                        path,
                        -1,
                        exception);
                }
                catch (Exception exception)
                {
                    throw new StlException(StlErrorKind.Import, "The DLL could not be imported.", path, -1, exception);
                }
            }
        }

        private static string TryResolveDllByExportedType(string externalLibraryDirectory, string importName)
        {
            if (!Directory.Exists(externalLibraryDirectory))
                return null;

            string expectedType = $"{importName}.{importName}";
            foreach (string candidatePath in Directory.GetFiles(externalLibraryDirectory, "*.dll"))
            {
                try
                {
                    Assembly candidateAssembly = Assembly.LoadFrom(candidatePath);
                    Type candidateType = candidateAssembly.GetType(expectedType, false);
                    if (candidateType != null)
                        return candidatePath;
                }
                catch
                {
                    // Ignore invalid or incompatible assemblies while probing.
                }
            }

            return null;
        }

        private static List<string> BuildExternalLibraryProbeDirectories()
        {
            string runtimeBase = AppDomain.CurrentDomain.BaseDirectory;
            string runtimeExternal = Path.Combine(runtimeBase, "ExternalLibrary");
            string siblingDebugExternal = Path.GetFullPath(Path.Combine(runtimeBase, "..", "Debug", "ExternalLibrary"));
            string siblingReleaseExternal = Path.GetFullPath(Path.Combine(runtimeBase, "..", "Release", "ExternalLibrary"));

            return new List<string>
            {
                runtimeExternal,
                siblingDebugExternal,
                siblingReleaseExternal
            }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        }

        private void ExecuteStlFile()
        {
            string fileName = directory.EndsWith(".stl", StringComparison.OrdinalIgnoreCase)
                ? directory
                : directory + ".stl";
            string path = Path.GetFullPath(Path.Combine(BaseDirectory, fileName));

            if (!File.Exists(path))
                throw new StlException(StlErrorKind.Import, "The imported STL file was not found.", path);

            if (loadedFiles.Contains(path)) return;

            if (!loadingFiles.Add(path))
                throw new StlException(StlErrorKind.Import, "Circular STL import detected.", path);

            try
            {
                string previousFile = AccessControl.CurrentFile;
                AccessControl.CurrentFile = path;
                string source = File.ReadAllText(path);
                try
                {
                    List<Token> tokens = new Lexer(source, path).Tokenize();
                    Statement statement = new Parser.Parser(tokens, path).Parse();
                    statement.Execute();
                    loadedFiles.Add(path);
                }
                finally
                {
                    AccessControl.CurrentFile = previousFile;
                }
            }
            finally
            {
                loadingFiles.Remove(path);
            }
        }
    }
}

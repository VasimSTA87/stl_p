using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;

namespace STL.LIb
{
    internal class Functions
    {
        private static readonly Dictionary<string, Function> builtins = new Dictionary<string, Function>()
        {
            {"sin", new SinFunction()},
            {"cos", new CosFunction()},
            {"tan", new TanFunction()},
            {"len", new Length()},
            {"$textView", new TextFunction("$textView")},
            {"$textEncode", new TextFunction("encode")},
            {"encode", new TextFunction("encode")},
            {"encoding", new TextFunction("encoding")},
            {"textBytes", new TextFunction("textBytes")},
            {"textLength", new TextFunction("textLength")},
            {"textChar", new TextFunction("textChar")},
            {"sizeof", new SizeOfFunction()},
            {"dims", new DimensionsFunction()},
            {"shape", new DimensionsFunction()},
            {"stringToArray", new StringToArray()},
            {"arrGet", new ArrayGetFunction()},
            {"arrGetString", new TypedArrayGetFunction(true)},
            {"arrGetArray", new TypedArrayGetFunction(false)},
            {"arrSet", new ArraySetFunction()},
            {"readf", new ReadFile()},
            {"writef", new WriteFile()},
            {"move", new Move()},
            {"copy", new Copy()},
            {"del", new Delete()},
            {"existsFile", new Exists()},
            {"appendText", new AppendText()},
            {"input", new InputConsole()},
            {"toNum", new ParseNum()},
            {"band", new BitAndFunction()},
            {"bor", new BitOrFunction()},
            {"bxor", new BitXorFunction()},
            {"bnot", new BitNotFunction()},
            {"bshl", new BitShlFunction()},
            {"bshr", new BitShrFunction()},
            {"ptrAlignDown", new PointerAlignFunction(false)},
            {"ptrAlignUp", new PointerAlignFunction(true)},
            
            {"addToArr", new AddToArray()},

        };

        private static Dictionary<string, Function> functions = new Dictionary<string, Function>(builtins);

        static Functions()
        {
            foreach (string name in PathFunction.Names.Split(' '))
            {
                var value = new PathFunction(name);
                builtins.Add(name, value);
                functions.Add(name, value);
            }
        }

        internal static void Reset()
        {
            PathFunction.ResetError();
            // Restore even built-ins replaced by a user function or imported DLL.
            functions = new Dictionary<string, Function>(builtins);
        }

        public static bool IsExists(string name)
        {
            return functions.ContainsKey(name);
            
        }

        public static Function Get(string name)
        {
            AccessControl.EnsureAccessible("function", name);
            if (!IsExists(name)) throw new Exception("0c80000 >> Function '" + name + "' does not exist.");
            return functions[name];
        }

        public static void Set(string name, Function function, AccessModifier accessModifier = AccessModifier.Public)
        {
            if (!IsExists(name))
                AccessControl.Declare("function", name, accessModifier);
            else
                AccessControl.EnsureAccessible("function", name);
            if (IsExists(name))
            {
               functions[name] = function;
                return;
            }
            functions.Add(name, function);
        }
    }

    internal sealed class ReflectionFunction : Function
    {
        private readonly MethodInfo method;

        public ReflectionFunction(MethodInfo method)
        {
            this.method = method;
        }

        public Value Execute(Value[] args)
        {
            ParameterInfo[] parameters = method.GetParameters();
            if (args.Length != parameters.Length)
                throw new Exception("The DLL method argument count is incorrect.");

            object[] converted = new object[args.Length];
            for (int i = 0; i < args.Length; i++)
                converted[i] = ConvertArgument(args[i], parameters[i].ParameterType);

            object result;
            try
            {
                result = method.Invoke(null, converted);
                EnsureGraphicsWindowVisible();
            }
            catch (TargetInvocationException invocationException)
            {
                if (!TryRecoverGraphicsWindowAndRetry(invocationException, converted, out result))
                    throw;
                EnsureGraphicsWindowVisible();
            }
            return ConvertResult(result, method.ReturnType);
        }

        private void EnsureGraphicsWindowVisible()
        {
            if (!string.Equals(method.Name, "Create", StringComparison.Ordinal))
                return;

            Type declaringType = method.DeclaringType;
            if (declaringType == null)
                return;

            string fullName = declaringType.FullName ?? string.Empty;
            bool isGraphicsType = string.Equals(fullName, "STL_Graphics.STL_Graphics", StringComparison.Ordinal)
                || string.Equals(fullName, "Game2D.Game2D", StringComparison.Ordinal);
            if (!isGraphicsType)
                return;

            try
            {
                FieldInfo windowField = declaringType.GetField("window", BindingFlags.NonPublic | BindingFlags.Static);
                object window = windowField?.GetValue(null);
                if (window == null)
                    return;

                Type windowType = window.GetType();
                PropertyInfo visibleProperty = windowType.GetProperty("Visible", BindingFlags.Public | BindingFlags.Instance);
                visibleProperty?.SetValue(window, true, null);

                PropertyInfo windowStateProperty = windowType.GetProperty("WindowState", BindingFlags.Public | BindingFlags.Instance);
                if (windowStateProperty != null)
                {
                    object normalState = Enum.ToObject(windowStateProperty.PropertyType, 0);
                    windowStateProperty.SetValue(window, normalState, null);
                }

                MethodInfo processEvents = windowType.GetMethod("ProcessEvents", BindingFlags.Public | BindingFlags.Instance);
                processEvents?.Invoke(window, null);
            }
            catch
            {
                // best-effort visibility fix
            }
        }

        private bool TryRecoverGraphicsWindowAndRetry(TargetInvocationException invocationException, object[] converted, out object result)
        {
            result = null;
            if (!string.Equals(method.Name, "Create", StringComparison.Ordinal))
                return false;

            Type declaringType = method.DeclaringType;
            if (declaringType == null)
                return false;

            string fullName = declaringType.FullName ?? string.Empty;
            bool isGraphicsType = string.Equals(fullName, "STL_Graphics.STL_Graphics", StringComparison.Ordinal)
                || string.Equals(fullName, "Game2D.Game2D", StringComparison.Ordinal);
            if (!isGraphicsType)
                return false;

            InvalidOperationException invalidOperation = invocationException.InnerException as InvalidOperationException;
            if (invalidOperation == null || invalidOperation.Message.IndexOf("already been created", StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            MethodInfo close = declaringType.GetMethod("Close", BindingFlags.Public | BindingFlags.Static);
            if (close == null || close.GetParameters().Length != 0)
                return false;

            close.Invoke(null, null);
            result = method.Invoke(null, converted);
            return true;
        }

        private static object ConvertArgument(Value value, Type targetType)
        {
            if (targetType == typeof(object)) return value.ToString();
            if (targetType == typeof(string)) return value.ToString();
            if (targetType == typeof(double)) return value.ToDouble();
            if (targetType == typeof(float)) return (float)value.ToDouble();
            if (targetType == typeof(decimal)) return (decimal)value.ToDouble();
            if (targetType == typeof(int)) return value.ToInt();
            if (targetType == typeof(long)) return value.ToLong();
            if (targetType == typeof(short)) return value.ToShort();
            if (targetType == typeof(byte)) return value.ToByte();
            if (targetType == typeof(bool)) return value.ToBool();

            throw new Exception("Unsupported DLL method parameter type: " + targetType.FullName);
        }

        private static Value ConvertResult(object result, Type returnType)
        {
            if (returnType == typeof(void) || result == null) return new NullValue();
            if (returnType == typeof(string) || returnType == typeof(char))
                return new StringValue(result.ToString());
            if (returnType == typeof(bool)) return new DoubleValue((bool)result);
            if (returnType == typeof(double) || returnType == typeof(float) || returnType == typeof(decimal))
                return new DoubleValue(Convert.ToDouble(result));
            if (returnType == typeof(byte) || returnType == typeof(short) ||
                returnType == typeof(int) || returnType == typeof(long))
                return new DoubleValue(Convert.ToDouble(result));

            throw new Exception("Unsupported DLL method return type: " + returnType.FullName);
        }
    }

    class SinFunction : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length != 1) throw new Exception("0c13000 >> one args expected");
            return new DoubleValue(Math.Sin(args[0].ToDouble()));
        }
    }

    class CosFunction : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length != 1) throw new Exception("0c13000 >> one args expected");
            return new DoubleValue(Math.Cos(args[0].ToDouble()));
        }
    }

    class TanFunction : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length != 1) throw new Exception("0c13000 >> one args expected");
            return new DoubleValue(Math.Tan(args[0].ToDouble()));
        }
    }

    static class ArrayMath
    {
        public static ArrayValue RequireArray(Value value, string argumentName)
        {
            if (value is ArrayValue array)
                return array;
            throw new Exception(argumentName + " must be an array.");
        }

        public static int[] ReadIndices(Value[] args, int startIndex, int count)
        {
            int[] indices = new int[count];
            for (int i = 0; i < count; i++)
                indices[i] = args[startIndex + i].ToInt();
            return indices;
        }

        public static int[] GetDimensions(ArrayValue array)
        {
            List<int> dimensions = new List<int>();
            ArrayValue current = array;
            while (current != null)
            {
                dimensions.Add(current.Length());
                if (current.Length() == 0)
                    break;

                Value next = current.GetValue(0);
                if (next is ArrayValue nested && !(next is StringValue))
                    current = nested;
                else
                    break;
            }
            return dimensions.ToArray();
        }

        public static ArrayValue DimensionsAsArray(ArrayValue array)
        {
            int[] dimensions = GetDimensions(array);
            Value[] values = new Value[dimensions.Length];
            for (int i = 0; i < dimensions.Length; i++)
                values[i] = new DoubleValue(dimensions[i]);
            return new ArrayValue(values);
        }

    }

    class Length : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length == 1)
            {
                if (args[0] is ArrayValue array)
                    return new DoubleValue(array.Length());
                return new DoubleValue(args[0].ToString().Length);
            }
            else
            {
                return new DoubleValue(args.Length);
            }
        }
    }

    // Language-level payload size, not the size of CLR wrapper objects.
    internal sealed class SizeOfFunction : Function
    {
        internal static ulong Size(Value value)
        {
            var number = value as SizedNumber;
            if (number != null) return (ulong)SizedTypes.ByteWidth(number.Kind);
            if (value is DoubleValue) return 8;
            var text = value as StringValue;
            if (text != null)
                return (ulong)text.Length();
            var array = value as ArrayValue;
            if (array != null)
            {
                ulong count = (ulong)array.Length();
                if (array.TypedRank == 0) return count * 16; // native legacy cell (payload + tag)
                if (array.TypedRank > 1)
                {
                    ulong bytes = 0;
                    for (int i = 0; i < array.Length(); i++)
                        bytes = checked(bytes + Size(array.GetValue(i)));
                    return bytes;
                }
                if (array.ElementKind == "uint1") return (count + 7) / 8;
                return checked(count * (ulong)SizedTypes.ByteWidth(array.ElementKind));
            }
            throw SizedTypes.Error("sizeof requires a numeric value, text, array or named structure.");
        }

        internal static Value Result(ulong bytes)
        {
            return new SizedNumber("uint64", (decimal)bytes);
        }

        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 1, "sizeof");
            return Result(Size(args[0]));
        }
    }

    internal sealed class TextFunction : Function
    {
        private readonly string name;
        internal TextFunction(string name) { this.name = name; }
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, name == "$textView" || name == "encode" || name == "textChar" ? 2 : 1, name);
            var text = args[0] as StringValue;
            switch (name)
            {
                case "$textView": return new StringValue(TextEncoding.ReadBytes(args[0]), TextEncoding.TargetId(args[1]));
                case "encoding":
                    if (text == null) TextEncoding.ReadBytes(args[0]);
                    return new SizedNumber("uint8", (decimal)(text == null ? 0 : text.EncodingId));
                case "textBytes": return TextEncoding.Untagged(TextEncoding.ReadBytes(args[0]));
                case "encode":
                    if (text == null) throw SizedTypes.Error("encode requires text with a source encoding.");
                    return new StringValue(text.ToString(), TextEncoding.TargetId(args[1]));
                case "textLength":
                    if (text == null) throw SizedTypes.Error("textLength requires text.");
                    return new DoubleValue(text.ToString().Length);
                case "textChar":
                    if (text == null) throw SizedTypes.Error("textChar requires text.");
                    string decoded = text.ToString();
                    if (!(args[1] is DoubleValue || args[1] is SizedNumber))
                        throw SizedTypes.Error("textChar requires a numeric index.");
                    int index = args[1].ToInt();
                    if (index < 0 || index >= decoded.Length || char.IsSurrogate(decoded[index]))
                        throw SizedTypes.Error("Text character index outside BMP character boundaries.");
                    return new StringValue(decoded[index]);
                default: throw new InvalidOperationException(name);
            }
        }
    }

    class DimensionsFunction : Function
    {
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 1, "dims");
            ArrayValue array = ArrayMath.RequireArray(args[0], "array");
            return ArrayMath.DimensionsAsArray(array);
        }
    }

    class ArrayGetFunction : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length < 2)
                throw new Exception("arrGet expects array and at least one index.");

            ArrayValue array = ArrayMath.RequireArray(args[0], "array");
            int[] indices = ArrayMath.ReadIndices(args, 1, args.Length - 1);
            return array.GetAt(indices);
        }
    }

    // Keep explicit typed reads compatible with the native compiler.
    internal sealed class TypedArrayGetFunction : Function
    {
        private readonly bool expectString;

        public TypedArrayGetFunction(bool expectString)
        {
            this.expectString = expectString;
        }

        public Value Execute(Value[] args)
        {
            string name = expectString ? "arrGetString" : "arrGetArray";
            if (args.Length < 2)
                throw new Exception(name + " expects array and at least one index.");

            ArrayValue array = ArrayMath.RequireArray(args[0], "array");
            int[] indices = ArrayMath.ReadIndices(args, 1, args.Length - 1);
            Value result = array.GetAt(indices);
            if (expectString ? !(result is StringValue) : !(result is ArrayValue) || result is StringValue)
                throw new Exception(name + ": expected " + (expectString ? "string" : "array") + " element.");

            // Return the original reference; do not copy nested arrays.
            return result;
        }
    }

    class ArraySetFunction : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length < 3)
                throw new Exception("arrSet expects array, index(es) and value.");

            ArrayValue array = ArrayMath.RequireArray(args[0], "array");
            int[] indices = ArrayMath.ReadIndices(args, 1, args.Length - 2);
            Value value = args[args.Length - 1];
            array.SetAt(indices, value);
            return array.GetAt(indices);
        }
    }

    class StringToArray : Function
    {
        public Value Execute(Value[] args)
        {
           // string a = args[0].ToString();
            return new ArrayValue(args[0].ToString());
        }
    }

    class ReadFile : Function
    {
        public Value Execute(Value[] args)
        {
            return new StringValue(File.ReadAllText(args[0].ToString()));
        }
    }

    class WriteFile : Function
    {
        public Value Execute(Value[] args)
        {
            using (File.Create(args[0].ToString())) { }
            return null;
        }
    }

    class Delete : Function
    {
        public Value Execute(Value[] args)
        {
            File.Delete(args[0].ToString());
            return null;
        }
    }

    // Same wide Win32 operations and error codes as the native backend.
    internal sealed class PathFunction : Function
    {
        internal const string Names = "existsPath existsDir pathKind pathAttributes pathHidden pathReadOnly pathReparse " +
            "createDir removeDir tryCopyFile tryMovePath tryDeleteFile fsError";
        private static readonly HashSet<string> names = new HashSet<string>(Names.Split(' '), StringComparer.Ordinal);
        private readonly string name;
        [ThreadStatic] private static int lastError;
        internal PathFunction(string operation) { name = operation; }
        internal static void ResetError() { lastError = 0; }
        internal static int Arity(string operation)
        {
            if (!names.Contains(operation)) return -1;
            if (operation == "fsError") return 0;
            return operation == "tryCopyFile" || operation == "tryMovePath" ? 2 : 1;
        }

        internal static int Mask(string operation)
        {
            switch (operation)
            {
                case "pathHidden": return 2;
                case "pathReadOnly": return 1;
                case "pathReparse": return 1024;
                case "existsDir": case "pathKind": return 16;
                default: return 0;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFileAttributesW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateDirectoryW(string path, IntPtr security);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool RemoveDirectoryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CopyFileW(string source, string target, bool failIfExists);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool MoveFileW(string source, string target);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool DeleteFileW(string path);

        public Value Execute(Value[] args)
        {
            if (args.Length != Arity(name)) throw new ArgumentException(name + ": incorrect argument count");
            foreach (Value arg in args)
                if (!(arg is StringValue)) throw new ArgumentException(name + ": expected a path string");
            if (name == "fsError") return new DoubleValue((uint)lastError);
            string path = args[0].ToString();
            bool ok;
            switch (name)
            {
                case "createDir": ok = CreateDirectoryW(path, IntPtr.Zero); break;
                case "removeDir": ok = RemoveDirectoryW(path); break;
                case "tryCopyFile": ok = CopyFileW(path, args[1].ToString(), true); break;
                case "tryMovePath": ok = MoveFileW(path, args[1].ToString()); break;
                case "tryDeleteFile": ok = DeleteFileW(path); break;
                default:
                    uint attributes = GetFileAttributesW(path);
                    lastError = attributes == uint.MaxValue ? Marshal.GetLastWin32Error() : 0;
                    if (attributes == uint.MaxValue) return new DoubleValue(0);
                    if (name == "pathAttributes") return new DoubleValue(attributes);
                    if (name == "existsPath") return new DoubleValue(1);
                    bool flag = (attributes & (uint)Mask(name)) != 0;
                    if (name == "pathKind") return new DoubleValue(flag ? 2 : 1);
                    return new DoubleValue(flag);
            }
            lastError = ok ? 0 : Marshal.GetLastWin32Error();
            return new DoubleValue(ok);
        }
    }

    class Exists : Function
    {
        public Value Execute(Value[] args)
        {
            return new DoubleValue(File.Exists(args[0].ToString()));
        }
    }

    class AppendText : Function
    {
        public Value Execute(Value[] args)
        {
            File.AppendAllText(args[0].ToString(), args[1].ToString());
            return null;
        }
    }

    class Copy : Function
    {
        public Value Execute(Value[] args)
        {
            File.Copy(args[0].ToString(), args[1].ToString());
            return null;
        }
    }

    class Move : Function
    {
        public Value Execute(Value[] args)
        {
            File.Move(args[0].ToString(), args[1].ToString());
            return null;
        }
    }

    class InputConsole : Function
    {
        public Value Execute(Value[] args)
        {
            return new StringValue(Console.In.ReadLine());
        }
    }

    class ParseNum : Function
    {
        public Value Execute(Value[] args)
        {
            return new DoubleValue(args[0].ToDouble());
        }
    }

    static class BuiltinArgs
    {
        public static void Require(Value[] args, int count, string functionName)
        {
            if (args.Length != count)
                throw new Exception(functionName + " expects " + count + " argument(s).");
        }

    }

    class BitAndFunction : Function
    {
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 2, "band");
            return SizedTypes.Bitwise("&", args[0], args[1]);
        }
    }

    class BitOrFunction : Function
    {
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 2, "bor");
            return SizedTypes.Bitwise("|", args[0], args[1]);
        }
    }

    class BitXorFunction : Function
    {
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 2, "bxor");
            return SizedTypes.Bitwise("^", args[0], args[1]);
        }
    }

    class BitNotFunction : Function
    {
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 1, "bnot");
            return SizedTypes.BitwiseNot(args[0]);
        }
    }

    class BitShlFunction : Function
    {
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 2, "bshl");
            return SizedTypes.Bitwise("<<", args[0], args[1]);
        }
    }

    class BitShrFunction : Function
    {
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 2, "bshr");
            return SizedTypes.Bitwise(">>", args[0], args[1]);
        }
    }

    class PointerAlignFunction : Function
    {
        private readonly bool up;
        public PointerAlignFunction(bool up) { this.up = up; }
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 2, up ? "ptrAlignUp" : "ptrAlignDown");
            return SizedTypes.PointerAlign(args[0], args[1], up);
        }
    }

    class AddToArray : Function
    {
        public Value Execute(Value[] args)
        {
            BuiltinArgs.Require(args, 2, "addToArr");
            ArrayValue array = ArrayMath.RequireArray(args[0], "array");
            return array.Append(args[1]);
        }
    }
}

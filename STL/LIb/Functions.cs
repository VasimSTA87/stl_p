using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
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
            {"newArray", new ArrayFunction()},
            {"newNDArray", new NewNdArrayFunction()},
            {"newMatrix", new NewMatrixFunction()},
            {"len", new Length()},
            {"dims", new DimensionsFunction()},
            {"shape", new DimensionsFunction()},
            {"stringToArray", new StringToArray()},
            {"arrGet", new ArrayGetFunction()},
            {"arrGetString", new TypedArrayGetFunction(true)},
            {"arrGetArray", new TypedArrayGetFunction(false)},
            {"arrSet", new ArraySetFunction()},
            {"matrixGet", new MatrixGetFunction()},
            {"matrixSet", new MatrixSetFunction()},
            {"matrixRows", new MatrixRowsFunction()},
            {"matrixCols", new MatrixColsFunction()},
            {"matrixAdd", new MatrixAddFunction()},
            {"matrixSub", new MatrixSubFunction()},
            {"matrixMul", new MatrixMulFunction()},
            {"matrixTranspose", new MatrixTransposeFunction()},
            {"readf", new ReadFile()},
            {"writef", new WriteFile()},
            {"move", new Move()},
            {"copy", new Copy()},
            {"del", new Delete()},
            {"existsFile", new Exists()},
            {"appendText", new AppendText()},
            {"input", new InputConsole()},
            {"toNum", new ParseNum()},
            {"getReg", new GetRegisterFunction()},
            {"setReg", new SetRegisterFunction()},
            {"mov", new MovRegisterFunction()},
            {"regAdd", new RegAddFunction()},
            {"regSub", new RegSubFunction()},
            {"regAnd", new RegAndFunction()},
            {"regOr", new RegOrFunction()},
            {"regXor", new RegXorFunction()},
            {"regShl", new RegShlFunction()},
            {"regShr", new RegShrFunction()},
            {"regNot", new RegNotFunction()},
            {"ptr", new PointerFunction()},
            {"load", new LoadFunction()},
            {"store", new StoreFunction()},
            {"ld", new LoadRegisterFromMemoryFunction()},
            {"st", new StoreRegisterToMemoryFunction()},
            {"band", new BitAndFunction()},
            {"bor", new BitOrFunction()},
            {"bxor", new BitXorFunction()},
            {"bnot", new BitNotFunction()},
            {"bshl", new BitShlFunction()},
            {"bshr", new BitShrFunction()},
            
            {"addToArr", new AddToArray()},

        };

        private static Dictionary<string, Function> functions = new Dictionary<string, Function>(builtins);

        internal static void Reset()
        {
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

    class ArrayFunction : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length == 1)
                return new ArrayValue(args[0].ToInt());
            
            return new ArrayValue(args);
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
                if (next is ArrayValue nested)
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

        public static double[,] ToMatrix(ArrayValue matrix)
        {
            int[] shape = GetDimensions(matrix);
            if (shape.Length != 2)
                throw new Exception("Matrix must have exactly 2 dimensions.");

            int rows = shape[0];
            int cols = shape[1];
            double[,] result = new double[rows, cols];

            for (int r = 0; r < rows; r++)
            {
                ArrayValue row = RequireArray(matrix.GetValue(r), "matrix row");
                if (row.Length() != cols)
                    throw new Exception("Matrix rows must have equal length.");

                for (int c = 0; c < cols; c++)
                    result[r, c] = row.GetValue(c).ToDouble();
            }

            return result;
        }

        public static ArrayValue FromMatrix(double[,] matrix)
        {
            int rows = matrix.GetLength(0);
            int cols = matrix.GetLength(1);
            ArrayValue result = ArrayValue.CreateDimensions(new[] { rows, cols });
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                    result.SetAt(new[] { r, c }, new DoubleValue(matrix[r, c]));
            }
            return result;
        }
    }

    class NewNdArrayFunction : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length == 0)
                throw new Exception("newNDArray expects at least one dimension.");

            int[] dimensions = new int[args.Length];
            for (int i = 0; i < args.Length; i++)
                dimensions[i] = args[i].ToInt();

            return ArrayValue.CreateDimensions(dimensions);
        }
    }

    class NewMatrixFunction : Function
    {
        public Value Execute(Value[] args)
        {
            if (args.Length != 2 && args.Length != 3)
                throw new Exception("newMatrix expects 2 or 3 arguments.");

            int rows = args[0].ToInt();
            int cols = args[1].ToInt();
            Value fill = args.Length == 3 ? args[2] : (Value)new DoubleValue(0);

            ArrayValue matrix = ArrayValue.CreateDimensions(new[] { rows, cols });
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    matrix.SetAt(new[] { r, c }, fill);

            return matrix;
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

    class DimensionsFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "dims");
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
            if (expectString ? !(result is StringValue) : !(result is ArrayValue))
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

    class MatrixGetFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 3, "matrixGet");
            ArrayValue matrix = ArrayMath.RequireArray(args[0], "matrix");
            return matrix.GetAt(new[] { args[1].ToInt(), args[2].ToInt() });
        }
    }

    class MatrixSetFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 4, "matrixSet");
            ArrayValue matrix = ArrayMath.RequireArray(args[0], "matrix");
            matrix.SetAt(new[] { args[1].ToInt(), args[2].ToInt() }, args[3]);
            return args[3];
        }
    }

    class MatrixRowsFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "matrixRows");
            ArrayValue matrix = ArrayMath.RequireArray(args[0], "matrix");
            int[] shape = ArrayMath.GetDimensions(matrix);
            if (shape.Length != 2)
                throw new Exception("matrixRows expects a 2D matrix.");
            return new DoubleValue(shape[0]);
        }
    }

    class MatrixColsFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "matrixCols");
            ArrayValue matrix = ArrayMath.RequireArray(args[0], "matrix");
            int[] shape = ArrayMath.GetDimensions(matrix);
            if (shape.Length != 2)
                throw new Exception("matrixCols expects a 2D matrix.");
            return new DoubleValue(shape[1]);
        }
    }

    class MatrixAddFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "matrixAdd");
            double[,] left = ArrayMath.ToMatrix(ArrayMath.RequireArray(args[0], "left"));
            double[,] right = ArrayMath.ToMatrix(ArrayMath.RequireArray(args[1], "right"));

            int rows = left.GetLength(0);
            int cols = left.GetLength(1);
            if (right.GetLength(0) != rows || right.GetLength(1) != cols)
                throw new Exception("matrixAdd requires equal matrix dimensions.");

            double[,] result = new double[rows, cols];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    result[r, c] = left[r, c] + right[r, c];

            return ArrayMath.FromMatrix(result);
        }
    }

    class MatrixSubFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "matrixSub");
            double[,] left = ArrayMath.ToMatrix(ArrayMath.RequireArray(args[0], "left"));
            double[,] right = ArrayMath.ToMatrix(ArrayMath.RequireArray(args[1], "right"));

            int rows = left.GetLength(0);
            int cols = left.GetLength(1);
            if (right.GetLength(0) != rows || right.GetLength(1) != cols)
                throw new Exception("matrixSub requires equal matrix dimensions.");

            double[,] result = new double[rows, cols];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    result[r, c] = left[r, c] - right[r, c];

            return ArrayMath.FromMatrix(result);
        }
    }

    class MatrixMulFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "matrixMul");
            double[,] left = ArrayMath.ToMatrix(ArrayMath.RequireArray(args[0], "left"));
            double[,] right = ArrayMath.ToMatrix(ArrayMath.RequireArray(args[1], "right"));

            int leftRows = left.GetLength(0);
            int leftCols = left.GetLength(1);
            int rightRows = right.GetLength(0);
            int rightCols = right.GetLength(1);

            if (leftCols != rightRows)
                throw new Exception("matrixMul requires left.cols == right.rows.");

            double[,] result = new double[leftRows, rightCols];
            for (int r = 0; r < leftRows; r++)
            {
                for (int c = 0; c < rightCols; c++)
                {
                    double sum = 0;
                    for (int k = 0; k < leftCols; k++)
                        sum += left[r, k] * right[k, c];
                    result[r, c] = sum;
                }
            }

            return ArrayMath.FromMatrix(result);
        }
    }

    class MatrixTransposeFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "matrixTranspose");
            double[,] source = ArrayMath.ToMatrix(ArrayMath.RequireArray(args[0], "matrix"));
            int rows = source.GetLength(0);
            int cols = source.GetLength(1);
            double[,] result = new double[cols, rows];

            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    result[c, r] = source[r, c];

            return ArrayMath.FromMatrix(result);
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

    static class LowLevelArgs
    {
        public static void Require(Value[] args, int count, string functionName)
        {
            if (args.Length != count)
                throw new Exception(functionName + " expects " + count + " argument(s).");
        }

        public static string RegisterName(Value value)
        {
            return value.ToString();
        }
    }

    class GetRegisterFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "getReg");
            return new DoubleValue(LowLevelRuntime.GetRegister(LowLevelArgs.RegisterName(args[0])));
        }
    }

    class SetRegisterFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "setReg");
            int value = LowLevelRuntime.SetRegister(LowLevelArgs.RegisterName(args[0]), args[1].ToInt());
            return new DoubleValue(value);
        }
    }

    class MovRegisterFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "mov");
            int value = LowLevelRuntime.SetRegister(LowLevelArgs.RegisterName(args[0]), args[1].ToInt());
            return new DoubleValue(value);
        }
    }

    class RegAddFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "regAdd");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = LowLevelRuntime.GetRegister(register) + args[1].ToInt();
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class RegSubFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "regSub");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = LowLevelRuntime.GetRegister(register) - args[1].ToInt();
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class RegAndFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "regAnd");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = LowLevelRuntime.GetRegister(register) & args[1].ToInt();
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class RegOrFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "regOr");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = LowLevelRuntime.GetRegister(register) | args[1].ToInt();
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class RegXorFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "regXor");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = LowLevelRuntime.GetRegister(register) ^ args[1].ToInt();
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class RegShlFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "regShl");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = LowLevelRuntime.GetRegister(register) << args[1].ToInt();
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class RegShrFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "regShr");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = LowLevelRuntime.GetRegister(register) >> args[1].ToInt();
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class RegNotFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "regNot");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = ~LowLevelRuntime.GetRegister(register);
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class PointerFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "ptr");
            return new DoubleValue(LowLevelRuntime.Pointer(args[0].ToInt()));
        }
    }

    class LoadFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "load");
            return new DoubleValue(LowLevelRuntime.Load(args[0].ToInt()));
        }
    }

    class StoreFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "store");
            int value = LowLevelRuntime.Store(args[0].ToInt(), args[1].ToInt());
            return new DoubleValue(value);
        }
    }

    class LoadRegisterFromMemoryFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "ld");
            string register = LowLevelArgs.RegisterName(args[0]);
            int value = LowLevelRuntime.Load(args[1].ToInt());
            LowLevelRuntime.SetRegister(register, value);
            return new DoubleValue(value);
        }
    }

    class StoreRegisterToMemoryFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "st");
            int value = LowLevelRuntime.Store(args[0].ToInt(), args[1].ToInt());
            return new DoubleValue(value);
        }
    }

    class BitAndFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "band");
            return new DoubleValue(args[0].ToInt() & args[1].ToInt());
        }
    }

    class BitOrFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "bor");
            return new DoubleValue(args[0].ToInt() | args[1].ToInt());
        }
    }

    class BitXorFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "bxor");
            return new DoubleValue(args[0].ToInt() ^ args[1].ToInt());
        }
    }

    class BitNotFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 1, "bnot");
            return new DoubleValue(~args[0].ToInt());
        }
    }

    class BitShlFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "bshl");
            return new DoubleValue(args[0].ToInt() << args[1].ToInt());
        }
    }

    class BitShrFunction : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "bshr");
            return new DoubleValue(args[0].ToInt() >> args[1].ToInt());
        }
    }

    class AddToArray : Function
    {
        public Value Execute(Value[] args)
        {
            LowLevelArgs.Require(args, 2, "addToArr");
            ArrayValue array = ArrayMath.RequireArray(args[0], "array");
            return array.Append(args[1]);
        }
    }
}

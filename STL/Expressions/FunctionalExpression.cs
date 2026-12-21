using STL.Expressions;
using STL.LIb;
using STL.Parser;
using System.Collections.Generic;

namespace STL.Expressions
{
    internal class FunctionalExpression : Expression
    {
        private readonly string name;
        private readonly List<Expression> arguments;

        internal string NativeName { get { return name; } }
        internal IList<Expression> NativeArguments { get { return arguments.AsReadOnly(); } }

        public FunctionalExpression(string name, List<Expression> arguments)
        {
            this.name = name;
            this.arguments = arguments;
        }

        public FunctionalExpression(string name)
        {
            this.name = name;
            arguments = new List<Expression>();
        }

        public void AddArguments(Expression arg)
        {
            arguments.Add(arg);
        }

        public Value Eval()
        {
            if (STL.Compiler.Native.NativeCompiler.IsMachineIntrinsic(name))
                throw new StlException(StlErrorKind.Runtime, "'" + name + "' requires the STL Native x64 compiler; no interpreter emulation is available.");
            Value[] values = new Value[arguments.Count];
            int size = arguments.Count;
            for (int i = 0; i < size; i++)
            {
                values[i] = arguments[i].Eval();
            }
            Value foreignValue;
            if (STL.Compiler.Native.ForeignInterpreter.TryInvoke(name, values, out foreignValue, this)) return foreignValue;
            LambdaValue lambda = Variables.FindLambda(name);
            if (lambda != null) return lambda.Execute(values);
            Function function = Functions.Get(name);
            if (function is ArrayFunction && size > 1 && arguments[0] is ExplicitTypeExpression)
                return ArrayValue.FromTypedInitializers(values);
            if (((function is NewNdArrayFunction && size > 1) || (function is NewMatrixFunction && size == 3)) &&
                arguments[size - 1] is ExplicitTypeExpression)
                return ArrayValue.CreateTypedDimensions(values, size - 1);
            if (function is MatrixSetFunction && size == 4 && values[0] is ArrayValue typedMatrix && typedMatrix.TypedRank > 0)
            {
                if (typedMatrix.TypedRank != 2) throw SizedTypes.Error("matrixSet requires rank two.");
                var indices = new[] { values[1].ToInt(), values[2].ToInt() };
                typedMatrix.SetAt(indices, values[3]);
                return typedMatrix.GetAt(indices);
            }
            if ((function is MatrixGetFunction || function is MatrixRowsFunction || function is MatrixColsFunction) &&
                size > 0 && values[0] is ArrayValue matrix && matrix.TypedRank > 0 && matrix.TypedRank != 2)
                throw SizedTypes.Error("Matrix access requires rank two.");
            if (function is UserDefineFunction userDefineFunction)
            {
                if (size != userDefineFunction.GetArgsCount())
                    throw new StlException(StlErrorKind.Runtime, "The function argument count is incorrect.");

                Variables.Push();
                try
                {
                    for (int i = 0; i < size; i++)
                        Variables.BindParameter(userDefineFunction.GetArgName(i), values[i]);
                    return userDefineFunction.Execute(values);
                }
                finally
                {
                    Variables.Pop();
                }
            }
            return function.Execute(values);
        }
    }
}

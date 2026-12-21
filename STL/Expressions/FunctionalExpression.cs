using STL.Expressions;
using STL.LIb;
using STL.Parser;
using System.Collections.Generic;

namespace STL.Expressions
{
    internal class FunctionalExpression : Expression
    {
        // Only the parser can produce this internal name.
        internal const string ArrayLiteral = "$arrayLiteral";
        internal string LiteralElementType { get; set; }
        internal int LiteralRank { get; set; }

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
            if (name == ArrayLiteral)
            {
                if (LiteralRank > 0)
                    return ArrayValue.FromLiteral(values, LiteralElementType, LiteralRank);
                return new ArrayValue(values);
            }
            Value foreignValue;
            if (STL.Compiler.Native.ForeignInterpreter.TryInvoke(name, values, out foreignValue, this)) return foreignValue;
            LambdaValue lambda = Variables.FindLambda(name);
            if (lambda != null) return lambda.Execute(values);
            Function function = Functions.Get(name);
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

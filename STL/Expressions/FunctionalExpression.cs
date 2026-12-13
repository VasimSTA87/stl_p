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
            Value[] values = new Value[arguments.Count];
            int size = arguments.Count;
            for (int i = 0; i < size; i++)
            {
                values[i] = arguments[i].Eval();
            }
            Function function = Functions.Get(name);
            if (function is UserDefineFunction userDefineFunction)
            {
                if (size != userDefineFunction.GetArgsCount())
                    throw new StlException(StlErrorKind.Runtime, "The function argument count is incorrect.");

                Variables.Push();
                try
                {
                    for (int i = 0; i < size; i++)
                        Variables.Set(userDefineFunction.GetArgName(i), values[i]);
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

using STL.Expressions;
using System;

namespace STL.Statements
{
    internal class WriteLineStatement : Statement
    {
        private readonly Expression expression;

        internal Expression NativeExpression { get { return expression; } }

        public WriteLineStatement(Expression expression)
        {
            this.expression = expression;
        }
        public void Execute()
        {
            //Editor.Editor.Print(expression.Eval().ToString() + "\n");
            Console.WriteLine(expression.Eval().ToString());
        }
    }
}

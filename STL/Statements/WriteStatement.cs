using STL.Expressions;
using System;

namespace STL.Statements
{
    internal class WriteStatement : Statement
    {
        private readonly Expression expression;

        internal Expression NativeExpression { get { return expression; } }

        public WriteStatement(Expression expression)
        {
            this.expression = expression;
        }
        public void Execute()
        {
            //STLIO.Console.Print(expression.Eval().ToString());
            Console.Write(expression.Eval().ToString());
        }
    }
}

using STL.Expressions;
using STL.LIb;
using System;

namespace STL.Statements
{
    internal class ReturnStatement : Exception, Statement
    {
        private readonly Expression expression;
        private Value result;

        internal Expression NativeExpression { get { return expression; } }

        public ReturnStatement(Expression expression)
        {
            this.expression = expression;
        }

        public Value GetResult()
        {
            return result; 
        }
        public void Execute()
        {
            result = expression.Eval();
            throw this;
        }
    }
}

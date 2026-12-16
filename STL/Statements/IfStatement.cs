using STL.Expressions;

namespace STL.Statements
{
    internal class IfStatement : Statement
    {
        private readonly Expression expression;
        private readonly Statement ifStatement, elseStatement;

        internal Expression NativeCondition { get { return expression; } }
        internal Statement NativeThen { get { return ifStatement; } }
        internal Statement NativeElse { get { return elseStatement; } }

        public IfStatement(Expression expression, Statement ifStatement, Statement elseStatement)
        {
            this.expression = expression;
            this.ifStatement = ifStatement;
            this.elseStatement = elseStatement;
        }

        public void Execute()
        {

            if (expression.Eval().ToDouble() != 0)
            {
                ifStatement.Execute();
            } else
            {
                elseStatement?.Execute();
            }
        }
    }
}

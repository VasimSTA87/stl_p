using STL.Expressions;

namespace STL.Statements
{
    internal class WhileStatement : Statement
    {
        private readonly Expression condition;
        private readonly Statement statement;

        internal Expression NativeCondition { get { return condition; } }
        internal Statement NativeBody { get { return statement; } }

        public WhileStatement(Expression condition, Statement statement)
        {
            this.condition = condition;
            this.statement = statement;
        }

        public void Execute()
        {
            while (condition.Eval().ToBool())
            {
                try
                {
                    statement.Execute();
                }
                catch (BreakStatement)
                {
                    break;
                }
                catch (ContinueStatement)
                {
                    // continue;
                }
            }
        }
    }
}

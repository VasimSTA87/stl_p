using STL.Expressions;

namespace STL.Statements
{
    internal class DoWhileStatement : Statement
    {
        private readonly Expression condition;
        private readonly Statement statement;

        internal Expression NativeCondition { get { return condition; } }
        internal Statement NativeBody { get { return statement; } }

        public DoWhileStatement(Expression condition, Statement statement)
        {
            this.condition = condition;
            this.statement = statement;
        }

        public void Execute()
        {
            do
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
            while (condition.Eval().ToBool());
        }
    }
}

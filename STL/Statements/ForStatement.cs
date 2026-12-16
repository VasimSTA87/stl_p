using STL.Expressions;

namespace STL.Statements
{
    internal class ForStatement : Statement
    {
        private readonly Statement initialization;
        private readonly Expression termination;
        private readonly Statement increment;
        private readonly Statement statement;

        internal Statement NativeInitialization { get { return initialization; } }
        internal Expression NativeCondition { get { return termination; } }
        internal Statement NativeIncrement { get { return increment; } }
        internal Statement NativeBody { get { return statement; } }

        public ForStatement(Statement initialization, Expression termination, Statement increment, Statement statement)
        {
            this.initialization = initialization;
            this.termination = termination;
            this.increment = increment;
            this.statement = statement;
        }

        public void Execute()
        {
            for (initialization.Execute(); termination.Eval().ToBool(); increment.Execute())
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

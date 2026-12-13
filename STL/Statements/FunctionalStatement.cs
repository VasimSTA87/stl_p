using STL.Expressions;

namespace STL.Statements
{
    internal class FunctionalStatement : Statement
    {
        private readonly Expression function;

        public FunctionalStatement(Expression function)
        {
            this.function = function;
        }

        public void Execute()
        {
            function.Eval();
        }
    }
}

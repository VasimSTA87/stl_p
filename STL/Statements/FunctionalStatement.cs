using STL.Expressions;

namespace STL.Statements
{
    internal class FunctionalStatement : Statement
    {
        private readonly Expression function;

        internal Expression NativeFunction { get { return function; } }

        public FunctionalStatement(Expression function)
        {
            this.function = function;
        }

        public void Execute()
        {
            var call = function as FunctionalExpression;
            if (call != null && call.NativeName == "extern")
            {
                STL.Compiler.Native.ForeignInterpreter.Declare(call);
                return;
            }
            function.Eval();
        }
    }
}

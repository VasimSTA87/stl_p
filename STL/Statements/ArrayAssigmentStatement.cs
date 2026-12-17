using STL.Expressions;
using STL.LIb;

namespace STL.Statements
{
    internal class ArrayAssigmentStatement : Statement
    {
        private readonly string variable;
        private readonly Expression index;
        internal string NativeVariable { get { return variable; } }
        internal Expression NativeIndex { get { return index; } }
        private readonly Expression expression;
        internal Expression NativeExpression { get { return expression; } }

        public ArrayAssigmentStatement(string variable, Expression index, Expression expression)
        {
            this.variable = variable;
            this.index = index;
            this.expression = expression;
        }

        public void Execute()
        {
            Value var = Variables.Get(variable);
            
            if (var is ArrayValue array)
            {
                array.Set(index.Eval().ToInt(), expression.Eval());
            }
            else
            {
                throw new System.Exception();
            }
        }
    }
}

using STL.Expressions;
using STL.LIb;

namespace STL.Statements
{
    internal class ArrayAssigmentStatement : Statement
    {
        private readonly string variable;
        private readonly Expression index;
        private readonly Statement index2;
        private readonly Expression expression;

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

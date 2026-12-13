using STL.Expressions;
using STL.LIb;

namespace STL.Statements
{
    internal class StructValueAssigmentStatement : Statement
    {
        private readonly string structName;
        private readonly string valuesName;
        private readonly Expression expression;

        public StructValueAssigmentStatement(string structName, string valuesName, Expression expression)
        {
            this.structName = structName;
            this.valuesName = valuesName;
            this.expression = expression;
        }

        public void Execute()
        {
            Structures.SetValue(structName, valuesName, expression.Eval());
        }
    }
}

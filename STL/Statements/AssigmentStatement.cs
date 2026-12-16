using STL.Expressions;
using STL.LIb;

namespace STL.Statements
{
    internal class AssigmentStatement : Statement
    {
        private readonly string variable;
        private readonly Expression expression;
        private readonly AccessModifier accessModifier;

        internal string NativeVariable { get { return variable; } }
        internal Expression NativeExpression { get { return expression; } }

        public AssigmentStatement(string variable, Expression expression, AccessModifier accessModifier = AccessModifier.Private)
        {
            this.variable = variable;
            this.expression = expression;
            this.accessModifier = accessModifier;
        }

        public void Execute()
        {
            Value result = expression.Eval();
            if (!Variables.InNumericWorker && !Variables.IsExists(variable))
                AccessControl.Declare("variable", variable, accessModifier);
            Variables.Set(variable, result, SizedTypes.AllowsTypeChange(expression));
        }
    }
}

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
        internal AccessModifier NativeAccess { get { return accessModifier; } }

        public AssigmentStatement(string variable, Expression expression, AccessModifier accessModifier = AccessModifier.Private)
        {
            this.variable = variable;
            this.expression = expression;
            this.accessModifier = accessModifier;
        }

        public void Execute()
        {
            Value result = expression.Eval();
            // Declare access only when Set creates a global binding.
            // Otherwise its previous private default overwrites public exports.
            Variables.Set(variable, result, SizedTypes.AllowsTypeChange(expression), accessModifier);
        }
    }
}

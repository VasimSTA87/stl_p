using STL.LIb;

namespace STL.Expressions
{
    internal class VariableExpression : Expression
    {
        private readonly string name;

        internal string NativeName { get { return name; } }

        public VariableExpression(string name)
        {
            this.name = name;
        }

        public Value Eval()
        {
            return Variables.Get(name);
        }
    }
}

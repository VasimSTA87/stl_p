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
            if (Variables.IsExists(name) || Variables.InNumericWorker || !Functions.IsExists(name))
                return Variables.Get(name);
            var named = Functions.Get(name) as UserDefineFunction;
            if (named != null) return named.AsLambda();
            return Variables.Get(name);
        }
    }
}

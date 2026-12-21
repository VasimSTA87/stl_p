using System.Collections.Generic;
using STL.LIb;
using STL.Statements;

namespace STL.Expressions
{
    internal sealed class LambdaExpression : Expression
    {
        private readonly List<string> parameters;
        internal IList<string> Parameters { get { return parameters.AsReadOnly(); } }
        internal Statement Body { get; private set; }

        internal LambdaExpression(List<string> parameters, Statement body)
        {
            this.parameters = new List<string>(parameters);
            Body = body;
        }

        public Value Eval()
        {
            return new LambdaValue(parameters, Body,
                Variables.CaptureLambdaScopes(), AccessControl.CurrentFile);
        }
    }
}

using STL.LIb;
using System.Collections.Generic;

namespace STL.Statements
{
    internal class FunctionDefineStatement : Statement
    {
        private readonly string name;
        private readonly List<string> argNames;
        private readonly Statement body;
        private readonly AccessModifier accessModifier;

        public FunctionDefineStatement(string name, List<string> argNames, Statement body, AccessModifier accessModifier = AccessModifier.Private)
        {
            this.name = name;
            this.argNames = argNames;
            this.body = body;
            this.accessModifier = accessModifier;
        }

        public void Execute()
        {
            Functions.Set(name, new UserDefineFunction(argNames, body), accessModifier);
        }
    }
}

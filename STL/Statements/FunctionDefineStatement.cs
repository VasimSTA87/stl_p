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

        internal string NativeName { get { return name; } }
        internal IList<string> NativeParameters { get { return argNames.AsReadOnly(); } }
        internal Statement NativeBody { get { return body; } }
        internal AccessModifier NativeAccess { get { return accessModifier; } }

        public FunctionDefineStatement(string name, List<string> argNames, Statement body, AccessModifier accessModifier = AccessModifier.Private)
        {
            this.name = name;
            this.argNames = argNames;
            this.body = body;
            this.accessModifier = accessModifier;
        }

        public void Execute()
        {
            if (name == "extern" || STL.Compiler.Native.ForeignInterpreter.HasAlias(name))
                throw new System.Exception("STL extern: function conflicts with extern alias '" + name + "'.");
            Functions.Set(name, new UserDefineFunction(argNames, body), accessModifier);
        }
    }
}

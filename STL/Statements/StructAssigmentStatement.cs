using STL.Expressions;
using STL.LIb;
using System.Collections.Generic;

namespace STL.Statements
{
    internal class StructAssigmentStatement : Statement
    {
        private readonly string structName;
        private readonly List<string> names;
        private readonly Dictionary<string, Expression> expressions;
        private readonly AccessModifier accessModifier;
        internal string NativeName { get { return structName; } }
        internal IList<string> NativeFields { get { return names; } }
        internal IDictionary<string, Expression> NativeInitializers { get { return expressions; } }

        public StructAssigmentStatement(string structName, List<string> names, Dictionary<string, Expression> valueses, AccessModifier accessModifier = AccessModifier.Private)
        {
            this.structName = structName;
            this.names = names;
            expressions = valueses;
            this.accessModifier = accessModifier;
        }

        public void Execute()
        {
            Dictionary<string, Value> values = new Dictionary<string, Value>();
            for (int i = 0; i < names.Count; i++)
                values.Add(names[i], expressions[names[i]].Eval());
            Structures.SetStructure(structName, values, accessModifier);
        }
    }
}

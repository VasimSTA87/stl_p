using System.Collections.Generic;
using STL.Parser;

namespace STL.Statements
{
    internal class BlockStatement : Statement
    {
        private List<Statement> statements;

        internal IReadOnlyList<Statement> NativeStatements { get { return statements.AsReadOnly(); } }

        public BlockStatement()
        {
            statements = new List<Statement>();
        }

        public void Add(Statement statement)
        {
            statements.Add(statement);
        }

        public void Execute()
        {
            Dictionary<string, int> labels = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < statements.Count; i++)
            {
                AsmLabeledStatement labeled = statements[i] as AsmLabeledStatement;
                if (labeled != null && !labels.ContainsKey(labeled.LabelName))
                    labels.Add(labeled.LabelName, i);
            }

            for (int i = 0; i < statements.Count; i++)
            {
                try
                {
                    statements[i].Execute();
                }
                catch (AsmJumpException jump)
                {
                    int target;
                    if (!labels.TryGetValue(jump.LabelName, out target))
                        throw new StlException(StlErrorKind.Runtime, "Unknown label '" + jump.LabelName + "'.");
                    i = target - 1;
                }
            }
        }
    }
}

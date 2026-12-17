using System.Collections.Generic;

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
            foreach (Statement statement in statements)
                statement.Execute();
        }
    }
}

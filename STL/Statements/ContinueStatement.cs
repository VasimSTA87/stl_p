using System;

namespace STL.Statements
{
    internal class ContinueStatement : Exception, Statement
    {
        public void Execute()
        {
            throw this;
        }
    }
}

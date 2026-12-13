using System;

namespace STL.Statements
{
    internal class BreakStatement : Exception, Statement
    {
        public void Execute()
        {
            throw this;
        }
    }
}

using System;

namespace STL.Compiler
{
    internal sealed class CompilerException : Exception
    {
        public int Line { get; private set; }

        public CompilerException(string message, int line)
            : base(message)
        {
            Line = line;
        }
    }
}

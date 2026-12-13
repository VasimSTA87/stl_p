using System;

namespace STL.Parser
{
    public enum StlErrorKind
    {
        Lexical,
        Syntax,
        Runtime,
        File,
        Import,
        Access
    }

    public sealed class StlException : Exception
    {
        public StlErrorKind Kind { get; private set; }
        public string SourceFile { get; private set; }
        public int Position { get; private set; }

        public StlException(StlErrorKind kind, string message, string sourceFile = null, int position = -1, Exception innerException = null)
            : base(message, innerException)
        {
            Kind = kind;
            SourceFile = sourceFile;
            Position = position;
        }

        public override string ToString()
        {
            string location = string.IsNullOrEmpty(SourceFile) ? string.Empty : " [" + SourceFile + "]";
            string offset = Position < 0 ? string.Empty : " at position " + Position;
            return Kind + " error" + location + offset + ": " + Message;
        }
    }

    public class Token
    {
        private TokenType type;
        private string text;

        public Token()
        {
        }

        public Token(TokenType type, string text)
        {
            this.type = type;
            this.text = text;
        }

        public Token(TokenType type)
        {
            this.type = type;
            text = "";
        }
        public TokenType GetTokenType() { return type; }
        public string GetText() { return text; }
        public void SetTokenType(TokenType type) { this.type = type; }
        public void SetText(string text) { this.text = text; }
    }
}

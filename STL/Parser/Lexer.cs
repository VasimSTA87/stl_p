using System;
using System.Collections.Generic;
using System.Text;

namespace STL.Parser
{
    internal class Lexer
    {
        private static readonly string operatorChars = "$%+-*/()=<>!&|^~{},[]`.:?;";

        private static Dictionary<string, TokenType> operators;
        private readonly string input;
        private readonly string sourceFile;
        private readonly List<Token> tokens = new List<Token>();
        private int pos;
        private readonly int length = 0;

        public Lexer(string input, string sourceFile = null)
        {
            this.input = input;
            this.sourceFile = sourceFile;
            length = input.Length;

            operators = new Dictionary<string, TokenType>()
            {
                { ":", TokenType.Colon },
                {"$", TokenType.Dollar}, {"%", TokenType.Percent},
                {"<<<", TokenType.RotateLeft}, {">>>", TokenType.RotateRight},
                { "+", TokenType.Plus },
                {"++", TokenType.PlusPlus },
                {"+=", TokenType.PlusEQ },
                {"-", TokenType.Minus},
                {"--", TokenType.MinusMinus},
                {"-=", TokenType.MinusEQ},
                {"*", TokenType.Star },
                {"*=", TokenType.StarEQ },
                {"/", TokenType.Slash },
                {"/=", TokenType.SlashEQ },
                {"(", TokenType.LParen },
                {")", TokenType.RParen },
                {"{", TokenType.LBrace },
                {"}", TokenType.RBrace },
                {"[", TokenType.LBracket },
                {"]", TokenType.RBracket },
                {"=", TokenType.EQ },
                {"=>", TokenType.Arrow },
                {"<", TokenType.LT },
                {">", TokenType.GT },
                {",", TokenType.Comma },
                {"?", TokenType.Question },
                {";", TokenType.Semicolon },
                {"`", TokenType.Point },
                {".", TokenType.Point },

                {"!", TokenType.EXCL },
                {"&", TokenType.AMP },
                {"|", TokenType.BAR },
                {"^", TokenType.CARET },
                {"~", TokenType.TILDE },

                {"==", TokenType.EQEQ },
                {"!=", TokenType.EXCLEQ },
                {"<=", TokenType.LTEQ },
                {">=", TokenType.GTEQ },
                {"<<", TokenType.LTLT },
                {">>", TokenType.GTGT },

                {"&&", TokenType.AMPAMP },
                {"||", TokenType.BARBAR },
                {"&=", TokenType.AMPEQ },
                {"|=", TokenType.BAREQ },
                {"^=", TokenType.CARETEQ },
                {"<<=", TokenType.LTLTEQ },
                {">>=", TokenType.GTGTEQ }
            };
        }

        public List<Token> Tokenize()
        {
            while (pos < length)
            {
                char current = Peek(0);
                if (char.IsDigit(current))
                { 
                    TokenizeNumber(); 
                }
                else if (operatorChars.IndexOf(current) != -1)
                { 
                    TokenizeOperator(); 
                }
                else if (current == '#')
                {
                    Next();
                    TokenizeHEXNumber();
                }
                else if (char.IsLetter(current))
                {
                    TokenizeWord();
                }
                else if (current == '\"')
                {
                    TokenizeText();
                }
                else
                {
                    if (!char.IsWhiteSpace(current))
                        throw new StlException(StlErrorKind.Lexical,
                            "Unexpected character '" + current + "'.", null, pos);
                    Next();
                }
            }
            
            return tokens;
        }
        private void TokenizeText()
        {
            Next(); // skip >"<
            StringBuilder buffer = new StringBuilder();
            while (true)
            {
                char current = Peek(0);
                if (current == '\0')
                    throw new StlException(StlErrorKind.Lexical, "Unterminated string literal.", null, pos);

                if (current == '\"')
                    break;

                if (current =='\\')
                {
                    Next();
                    char escaped = Peek(0);
                    if (escaped == '\0')
                        throw new StlException(StlErrorKind.Lexical, "Unterminated string literal.", null, pos);

                    switch (escaped) 
                    {
                        case '"': buffer.Append('"'); Next(); continue;
                        case 'n': buffer.Append('\n'); Next(); continue;
                        case 't': buffer.Append('\t'); Next(); continue;
                        default: buffer.Append('\\'); buffer.Append(escaped); Next(); continue;
                    }
                }

                buffer.Append(current);
                Next();
            }
            Next(); // skip >"<
            AddToken(TokenType.Text, buffer.ToString());
        }

        private void TokenizeWord()
        {
            StringBuilder buffer = new StringBuilder();
            char current = Peek(0);

            while (char.IsLetterOrDigit(current) || current == '_')
            {
                buffer.Append(current);
                current = Next();
            }
            switch (buffer.ToString())
            {
                case "write": AddToken(TokenType.Write); break;
                case "writeln": AddToken(TokenType.Writeln); break;
                case "if": AddToken(TokenType.If); break;
                case "else": AddToken(TokenType.Else); break;
                case "while": AddToken(TokenType.While); break;
                case "for": AddToken(TokenType.For); break;
                case "foreach": AddToken(TokenType.ForEach); break;
                case "do": AddToken(TokenType.Do); break;
                case "break": AddToken(TokenType.Break); break;
                case "continue": AddToken(TokenType.Continue); break;
                case "function": AddToken(TokenType.Function); break;
                case "return": AddToken(TokenType.Return); break;
                case "import": AddToken(TokenType.Import); break;
                case "struct": AddToken(TokenType.Struct); break;
                case "enum": AddToken(TokenType.Enum); break;
                case "public": AddToken(TokenType.Public); break;
                case "private": AddToken(TokenType.Private); break;
                case "null": AddToken(TokenType.Null); break;
                case "true": AddToken(TokenType.True); break;
                case "false": AddToken(TokenType.False); break;
                default:
                    AddToken(TokenType.Word, buffer.ToString());
                    break;
            }
            
        }

        private void TokenizeOperator()
        {
            char current = Peek(0);

            if (current == '/')
            {
                if (Peek(1) == '/')
                {
                    Next();
                    Next();
                    TokenizeComment();
                    return;
                }
                else if (Peek(1) == '*')
                {
                    Next();
                    Next();
                    TokenizeMultilineComment();
                    return;
                }
            }
            

            StringBuilder buffer = new StringBuilder();

            while (true)
            {
                string text = buffer.ToString();
                if (!operators.ContainsKey(text + current) && buffer.Length != 0)
                {
                    AddToken(operators[text]);
                    return;
                }
                buffer.Append(current);
                current = Next();

            }
        }

        private void TokenizeMultilineComment()
        {
            char current = Peek(0);
            while (true)
            {
                if (current == '\0')
                    throw new StlException(StlErrorKind.Lexical, "Unterminated multiline comment.", null, pos);
                if (current == '*' && Peek(1) == '/')
                    break;
                current = Next();
            }
            Next();
            Next();
        }

        private void TokenizeComment()
        {
            char current = Peek(0);
            while ("\r\n\0".IndexOf(current) == -1)
            {
                current = Next();
            }
        }

        private void TokenizeNumber()
        {
            StringBuilder buffer = new StringBuilder();
            char current = Peek(0);
            bool hasDecimalSeparator = false;

            while (true)
            {
                if (char.IsDigit(current))
                {
                    buffer.Append(current);
                    current = Next();
                    continue;
                }

                if (current == '.' && !hasDecimalSeparator)
                {
                    hasDecimalSeparator = true;
                    buffer.Append(current);
                    current = Next();
                    continue;
                }

                if (current == ',')
                    throw new StlException(
                        StlErrorKind.Lexical,
                        "Invalid numeric literal: use '.' as decimal separator.",
                        sourceFile,
                        pos);

                break;
            }
            AddToken(TokenType.Number, buffer.ToString());
        }

        private void TokenizeHEXNumber()
        {
            StringBuilder buffer = new StringBuilder();
            char current = Peek(0);

            while (char.IsDigit(current) || (current >= 'a' && current <= 'f') || (current >= 'A' && current <= 'F'))
            {
                buffer.Append(current);
                current = Next();
            }

            if (buffer.Length == 0)
                throw new StlException(StlErrorKind.Lexical, "A hexadecimal number must contain at least one digit.", sourceFile, pos);

            AddToken(TokenType.HEX, buffer.ToString());
        }

        private char Next()
        {
            pos++;
            return Peek(0);
        }

        private char Peek(int relativePosition)
        {
            int position = pos + relativePosition;
            if ((uint)position >= (uint)length) return '\0';

            return input[position];
        }

        private void AddToken(TokenType type)
        {
            tokens.Add(new Token(type));
        }

        private void AddToken(TokenType type, string text)
        {
            tokens.Add(new Token(type, text));
        }
    }
}

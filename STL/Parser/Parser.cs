using STL.Expressions;
using STL.LIb;
using STL.Statements;
using System;
using System.Collections.Generic;

namespace STL.Parser
{
    internal class Parser
    {
        private readonly List<Token> tokens;
        private int pos;
        private readonly int size;
        private readonly string sourceFile;

        private readonly Token EOF = new Token(TokenType.EOF);

        public Parser(List<Token> tokens, string sourceFile = null)
        {
            this.tokens = tokens;
            this.sourceFile = sourceFile;
            size = tokens.Count;
        }

        public Statement Parse()
        {
            try
            {
                BlockStatement statements = new BlockStatement();
                while (!Check(TokenType.EOF))
                    statements.Add(StatementOrBlock());
                return statements;
            }
            catch (Exception exception)
            {
                if (exception is StlException stlException)
                    throw WithSource(stlException);
                throw new StlException(StlErrorKind.Syntax,
                    "Parsing failed: " + exception.Message +
                    " | Token: " + Get(0).GetTokenType() +
                    " | Text: " + Get(0).GetText(),
                        sourceFile, pos, exception);
            }
        }

        private StlException WithSource(StlException exception)
        {
            return string.IsNullOrEmpty(exception.SourceFile)
                ? new StlException(exception.Kind, exception.Message, sourceFile, exception.Position, exception)
                : exception;
        }

        private Statement Block()
        {
            BlockStatement blockStatement = new BlockStatement();
            Consume(TokenType.LBrace);
            while (!Check(TokenType.RBrace) && !Check(TokenType.EOF))
            {
                blockStatement.Add(Statement());
            }
            Consume(TokenType.RBrace);
            return blockStatement;
        }

        private Statement StatementOrBlock()
        {
            TokenType tokenType = Get(0).GetTokenType();
            if (tokenType == TokenType.LBrace) return Block();
            return Statement();
        }
        
        private Statement Statement()
        {
            if (Match(TokenType.Public))
                return AccessStatement(AccessModifier.Public);
            if (Match(TokenType.Private))
                return AccessStatement(AccessModifier.Private);
            if (Match(TokenType.Write))
                return new WriteStatement(Expression());
            if (Match(TokenType.Writeln))
                return new WriteLineStatement(Expression());
            if (Match(TokenType.If))
                return IfElse();
            if (Match(TokenType.While))
                return WhileStatement();
            if (Match(TokenType.Do))
                return DoWhileStatement();
            if (Match(TokenType.For))
                return ForStatement();
            if (Match(TokenType.ForEach))
                return ForEachStatement();
            if (Match(TokenType.Break))
                return new BreakStatement();
            if (Match(TokenType.Continue))
                return new ContinueStatement();
            if (Match(TokenType.Function))
                return FunctionalDefineStatement();
            if (Match(TokenType.Return))
                return new ReturnStatement(Expression());
            if (Match(TokenType.Import))
                return ImportStatement();
            if (Match(TokenType.Struct) ||
                (LookMatch(0, TokenType.Word) && Get(0).GetText() == "struct" && Consume(TokenType.Word) != null))
                return StructStatement();
            if (Match(TokenType.Enum))
                return EnumStatement();
            Statement asmStatement = TryAsmStatement();
            if (asmStatement != null)
                return asmStatement;
            if (LookMatch(0, TokenType.Word))
            {
                if (LookMatch(1, TokenType.Point) &&
                    LookMatch(2, TokenType.Word) && LookMatch(3, TokenType.EQ))
                {
                    string structureName = Consume(TokenType.Word).GetText();
                    Consume(TokenType.Point);
                    string valueName = Consume(TokenType.Word).GetText();
                    Consume(TokenType.EQ);
                    return new StructValueAssigmentStatement(structureName, valueName, Expression());
                }
                if (LookMatch(1, TokenType.LParen))
                {
                    return new FunctionalStatement(FunctionalExpression());
                }
            }
            return AssigmentStatement();
        }
        
        private Statement AccessStatement(AccessModifier accessModifier)
        {
            if (Match(TokenType.Function))
                return FunctionalDefineStatement(accessModifier);
            if (Match(TokenType.Struct))
                return StructStatement(accessModifier);
            if (Match(TokenType.Enum))
                return EnumStatement(accessModifier);
            if (LookMatch(0, TokenType.Word) && LookMatch(1, TokenType.EQ))
            {
                string variable = Consume(TokenType.Word).GetText();
                Consume(TokenType.EQ);
                return new AssigmentStatement(variable, Expression(), accessModifier);
            }
            throw new Exception("Модификатор доступа должен применяться к переменной, функции или структуре");
        }

        private Statement AssigmentStatement()
        {
            Token current = Get(0); // var name

            if (LookMatch(0, TokenType.PlusPlus) && LookMatch(1, TokenType.Word))
            {
                Consume(TokenType.PlusPlus);
                string variable = Consume(TokenType.Word).GetText();
                return BuildCompoundAssigment(variable, '+', One());
            }
            if (LookMatch(0, TokenType.MinusMinus) && LookMatch(1, TokenType.Word))
            {
                Consume(TokenType.MinusMinus);
                string variable = Consume(TokenType.Word).GetText();
                return BuildCompoundAssigment(variable, '-', One());
            }

            if (LookMatch(0, TokenType.Word))
            {
                string variable = Consume(TokenType.Word).GetText();

                if (Match(TokenType.EQ))
                    return new AssigmentStatement(variable, Expression());
                if (Match(TokenType.PlusEQ))
                    return BuildCompoundAssigment(variable, '+', Expression());
                if (Match(TokenType.MinusEQ))
                    return BuildCompoundAssigment(variable, '-', Expression());
                if (Match(TokenType.StarEQ))
                    return BuildCompoundAssigment(variable, '*', Expression());
                if (Match(TokenType.SlashEQ))
                    return BuildCompoundAssigment(variable, '/', Expression());
                if (Match(TokenType.AMPEQ))
                    return BuildCompoundAssigment(variable, "&", Expression());
                if (Match(TokenType.BAREQ))
                    return BuildCompoundAssigment(variable, "|", Expression());
                if (Match(TokenType.CARETEQ))
                    return BuildCompoundAssigment(variable, "^", Expression());
                if (Match(TokenType.LTLTEQ))
                    return BuildCompoundAssigment(variable, "<<", Expression());
                if (Match(TokenType.GTGTEQ))
                    return BuildCompoundAssigment(variable, ">>", Expression());
                if (Match(TokenType.PlusPlus))
                    return BuildCompoundAssigment(variable, '+', One());
                if (Match(TokenType.MinusMinus))
                    return BuildCompoundAssigment(variable, '-', One());

                if (Match(TokenType.LBracket))
                {
                    Expression index = Expression();
                    Consume(TokenType.RBracket);

                    if (Match(TokenType.EQ))
                        return new ArrayAssigmentStatement(variable, index, Expression());
                    if (Match(TokenType.PlusEQ))
                        return BuildArrayCompoundAssigment(variable, index, '+', Expression());
                    if (Match(TokenType.MinusEQ))
                        return BuildArrayCompoundAssigment(variable, index, '-', Expression());
                    if (Match(TokenType.StarEQ))
                        return BuildArrayCompoundAssigment(variable, index, '*', Expression());
                    if (Match(TokenType.SlashEQ))
                        return BuildArrayCompoundAssigment(variable, index, '/', Expression());
                    if (Match(TokenType.AMPEQ))
                        return BuildArrayCompoundAssigment(variable, index, "&", Expression());
                    if (Match(TokenType.BAREQ))
                        return BuildArrayCompoundAssigment(variable, index, "|", Expression());
                    if (Match(TokenType.CARETEQ))
                        return BuildArrayCompoundAssigment(variable, index, "^", Expression());
                    if (Match(TokenType.LTLTEQ))
                        return BuildArrayCompoundAssigment(variable, index, "<<", Expression());
                    if (Match(TokenType.GTGTEQ))
                        return BuildArrayCompoundAssigment(variable, index, ">>", Expression());
                    if (Match(TokenType.PlusPlus))
                        return BuildArrayCompoundAssigment(variable, index, '+', One());
                    if (Match(TokenType.MinusMinus))
                        return BuildArrayCompoundAssigment(variable, index, '-', One());

                    throw new StlException(StlErrorKind.Syntax,
                        "Expected assignment operator after array element.",
                        null, pos);
                }
            }

            throw new Exception($"0p30000{current.GetTokenType()} {current.GetText()} {pos}");
        }

        private Statement BuildCompoundAssigment(string variable, char operation, Expression value)
        {
            return BuildCompoundAssigment(variable, operation.ToString(), value);
        }

        private Statement BuildCompoundAssigment(string variable, string operation, Expression value)
        {
            return new AssigmentStatement(variable,
                new BinaryExpression(operation, new VariableExpression(variable), value));
        }

        private Statement BuildArrayCompoundAssigment(string variable, Expression index, char operation, Expression value)
        {
            return BuildArrayCompoundAssigment(variable, index, operation.ToString(), value);
        }

        private Statement BuildArrayCompoundAssigment(string variable, Expression index, string operation, Expression value)
        {
            return new ArrayAssigmentStatement(variable, index,
                new BinaryExpression(operation, new ArrayAccesExpression(variable, index), value));
        }

        private Expression One()
        {
            return new ValueExpression(new DoubleValue(1));
        }

        private Statement IfElse()
        {
            Expression conditional = Expression();
            Statement ifStatement = StatementOrBlock();
            Statement elseStatement = null;

            if (Match(TokenType.Else))
                elseStatement = StatementOrBlock();

            return new IfStatement(conditional, ifStatement, elseStatement);
        }

        private Statement WhileStatement()
        {
            Expression conditional = Expression();
            Statement whileStatement = StatementOrBlock();
            return new WhileStatement(conditional, whileStatement);
        }

        private Statement DoWhileStatement()
        {
            Statement whileStatement = StatementOrBlock();
            Consume(TokenType.While);
            Expression conditional = Expression();
            return new DoWhileStatement(conditional, whileStatement);
        }

        private Statement ForStatement()
        {
            Statement initialization = AssigmentStatement();
            Expression termination = Expression();
            Statement increment = AssigmentStatement();
            Statement statement = StatementOrBlock();
            return new ForStatement(initialization, termination, increment, statement);
        }

        private Statement ForEachStatement()
        {
            string variable = Consume(TokenType.Word).GetText();
            Expression collection = Expression();
            Expression step = null;
            if (!IsForEachBodyStart())
                step = Expression();
            Statement statement = StatementOrBlock();
            return new ForEachStatement(variable, collection, step, statement);
        }

        private bool IsForEachBodyStart()
        {
            TokenType next = Get(0).GetTokenType();
            switch (next)
            {
                case TokenType.LBrace:
                case TokenType.Public:
                case TokenType.Private:
                case TokenType.Write:
                case TokenType.Writeln:
                case TokenType.If:
                case TokenType.While:
                case TokenType.Do:
                case TokenType.For:
                case TokenType.ForEach:
                case TokenType.Break:
                case TokenType.Continue:
                case TokenType.Function:
                case TokenType.Return:
                case TokenType.Import:
                case TokenType.Struct:
                case TokenType.PlusPlus:
                case TokenType.MinusMinus:
                    return true;
                case TokenType.Word:
                    TokenType afterWord = Get(1).GetTokenType();
                    if (afterWord == TokenType.LParen ||
                        afterWord == TokenType.LBracket ||
                        afterWord == TokenType.Point ||
                        afterWord == TokenType.Colon ||
                        afterWord == TokenType.EQ ||
                        afterWord == TokenType.PlusEQ ||
                        afterWord == TokenType.MinusEQ ||
                        afterWord == TokenType.StarEQ ||
                        afterWord == TokenType.SlashEQ ||
                        afterWord == TokenType.AMPEQ ||
                        afterWord == TokenType.BAREQ ||
                        afterWord == TokenType.CARETEQ ||
                        afterWord == TokenType.LTLTEQ ||
                        afterWord == TokenType.GTGTEQ ||
                        afterWord == TokenType.PlusPlus ||
                        afterWord == TokenType.MinusMinus)
                        return true;

                    string word = Get(0).GetText().ToUpperInvariant();
                    switch (word)
                    {
                        case "JMP":
                        case "JZ":
                        case "JE":
                        case "JNZ":
                        case "JNE":
                        case "JG":
                        case "JL":
                        case "JGE":
                        case "JLE":
                        case "MOV":
                        case "ADD":
                        case "SUB":
                        case "AND":
                        case "OR":
                        case "XOR":
                        case "SHL":
                        case "SHR":
                        case "CMP":
                        case "NOT":
                            return true;
                    }
                    return false;
                default:
                    return false;
            }
        }

        private Statement ImportStatement()
        {
            string first = Consume(TokenType.Word).GetText();
            string second = Consume(TokenType.Word).GetText();
            // Accept the historical type-first syntax and the name-first
            // syntax used by the bundled Game2D examples.
            if (first == "stl" || first == "dll" || first == "cs")
                return new ImportStatement(first, second);
            if (second == "stl" || second == "dll" || second == "cs")
                return new ImportStatement(second, first);
            throw new StlException(StlErrorKind.Import, "Expected import type stl, dll or cs.", sourceFile);
        }

        private Statement StructStatement(AccessModifier accessModifier = AccessModifier.Private)
        {
            string structureName = Consume(TokenType.Word).GetText();
            Consume(TokenType.LBrace);

            List<string> names = new List<string>();
            Dictionary<string, Expression> values = new Dictionary<string, Expression>();
            while (!Match(TokenType.RBrace))
            {
                string valueName = Consume(TokenType.Word).GetText();
                Consume(TokenType.EQ);
                names.Add(valueName);
                values.Add(valueName, Expression());
            }

            return new StructAssigmentStatement(structureName, names, values, accessModifier);
        }

        private Statement EnumStatement(AccessModifier accessModifier = AccessModifier.Private)
        {
            string enumName = Consume(TokenType.Word).GetText();
            Consume(TokenType.LBrace);

            List<string> names = new List<string>();
            Dictionary<string, Expression> values = new Dictionary<string, Expression>();
            int nextValue = 0;

            while (!Match(TokenType.RBrace))
            {
                if (Match(TokenType.Comma))
                    continue;

                string memberName = Consume(TokenType.Word).GetText();
                Expression memberValue;
                if (Match(TokenType.EQ))
                {
                    memberValue = Expression();
                    if (memberValue is ValueExpression valueExpression)
                    {
                        nextValue = valueExpression.Eval().ToInt() + 1;
                    }
                    else
                    {
                        nextValue++;
                    }
                }
                else
                {
                    memberValue = new ValueExpression(new DoubleValue(nextValue));
                    nextValue++;
                }

                names.Add(memberName);
                values.Add(memberName, memberValue);
                Match(TokenType.Comma);
            }

            return new StructAssigmentStatement(enumName, names, values, accessModifier);
        }

        private Statement TryAsmStatement()
        {
            if (!LookMatch(0, TokenType.Word))
                return null;

            if (LookMatch(1, TokenType.Colon))
            {
                string labelName = Consume(TokenType.Word).GetText();
                Consume(TokenType.Colon);
                return new AsmLabelStatement(labelName);
            }

            string instruction = Get(0).GetText().ToUpperInvariant();

            switch (instruction)
            {
                case "JMP":
                    Consume(TokenType.Word);
                    return new AsmJumpStatement(Consume(TokenType.Word).GetText(), AsmJumpCondition.Always);
                case "JE":
                    Consume(TokenType.Word);
                    return new AsmJumpStatement(Consume(TokenType.Word).GetText(), AsmJumpCondition.Equal);
                case "JNE":
                    Consume(TokenType.Word);
                    return new AsmJumpStatement(Consume(TokenType.Word).GetText(), AsmJumpCondition.NotEqual);
                case "JG":
                    Consume(TokenType.Word);
                    return new AsmJumpStatement(Consume(TokenType.Word).GetText(), AsmJumpCondition.Greater);
                case "JL":
                    Consume(TokenType.Word);
                    return new AsmJumpStatement(Consume(TokenType.Word).GetText(), AsmJumpCondition.Less);
                case "JGE":
                    Consume(TokenType.Word);
                    return new AsmJumpStatement(Consume(TokenType.Word).GetText(), AsmJumpCondition.GreaterOrEqual);
                case "JLE":
                    Consume(TokenType.Word);
                    return new AsmJumpStatement(Consume(TokenType.Word).GetText(), AsmJumpCondition.LessOrEqual);
                case "MOV":
                case "ADD":
                case "SUB":
                case "AND":
                case "OR":
                case "XOR":
                case "SHL":
                case "SHR":
                case "CMP":
                    Consume(TokenType.Word);
                    return new AsmInstructionStatement(ParseAsmInstructionKind(instruction), ParseAsmOperand(), ParseAsmOperand());
                case "NOT":
                    Consume(TokenType.Word);
                    return new AsmInstructionStatement(AsmInstructionKind.Not, ParseAsmOperand(), null);
                default:
                    return null;
            }
        }

        private AsmInstructionKind ParseAsmInstructionKind(string instruction)
        {
            switch (instruction)
            {
                case "MOV": return AsmInstructionKind.Mov;
                case "ADD": return AsmInstructionKind.Add;
                case "SUB": return AsmInstructionKind.Sub;
                case "AND": return AsmInstructionKind.And;
                case "OR": return AsmInstructionKind.Or;
                case "XOR": return AsmInstructionKind.Xor;
                case "SHL": return AsmInstructionKind.Shl;
                case "SHR": return AsmInstructionKind.Shr;
                case "CMP": return AsmInstructionKind.Cmp;
                default:
                    throw new StlException(StlErrorKind.Syntax, "Unknown asm instruction '" + instruction + "'.", null, pos);
            }
        }

        private AsmOperand ParseAsmOperand()
        {
            if (Match(TokenType.LBracket))
            {
                AsmAddress address;
                if (LookMatch(0, TokenType.Word))
                    address = new AsmVariableAddress(Consume(TokenType.Word).GetText());
                else
                    address = new AsmImmediateAddress(ParseAsmIntegerLiteral());

                Consume(TokenType.RBracket);
                return new AsmMemoryOperand(address);
            }

            if (LookMatch(0, TokenType.Number) || LookMatch(0, TokenType.HEX) || LookMatch(0, TokenType.Minus))
                return new AsmImmediateOperand(ParseAsmIntegerLiteral());

            if (LookMatch(0, TokenType.Word))
                return new AsmVariableOperand(Consume(TokenType.Word).GetText());

            throw new StlException(StlErrorKind.Syntax, "Expected asm operand.", null, pos);
        }

        private int ParseAsmIntegerLiteral()
        {
            bool negative = Match(TokenType.Minus);
            int value;

            if (LookMatch(0, TokenType.Number))
            {
                string text = Consume(TokenType.Number).GetText();
                value = System.Convert.ToInt32(double.Parse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (LookMatch(0, TokenType.HEX))
            {
                value = Convert.ToInt32(Consume(TokenType.HEX).GetText(), 16);
            }
            else
            {
                throw new StlException(StlErrorKind.Syntax, "Expected integer literal.", null, pos);
            }

            return negative ? -value : value;
        }

        private FunctionDefineStatement FunctionalDefineStatement(AccessModifier accessModifier = AccessModifier.Private)
        {
            string name = Consume(TokenType.Word).GetText();
            Consume(TokenType.LParen);
            List<string> argNames = new List<string>();
            while (!Match(TokenType.RParen))
            {
                argNames.Add(Consume(TokenType.Word).GetText());
            }
            Statement body = StatementOrBlock();
            return new FunctionDefineStatement(name, argNames, body, accessModifier);
        }

        private Expression FunctionalExpression()
        {
            string name = Consume(TokenType.Word).GetText();
            Consume(TokenType.LParen);
            FunctionalExpression function = new FunctionalExpression(name);
            while (!Check(TokenType.RParen))
            {
                if (Match(TokenType.Comma))
                    continue;
                function.AddArguments(Expression());
                Match(TokenType.Comma);
            }
            Consume(TokenType.RParen);
            return function;
        }

        private Expression Element()
        {
            string variable = Consume(TokenType.Word).GetText();
            Consume(TokenType.LBracket);
            Expression index = Expression();
            Consume(TokenType.RBracket);
            return new ArrayAccesExpression(variable, index);
        }

        private Expression Expression()
        {
            return LogicalOR();
        }

        private Expression LogicalOR()
        {
            Expression result = LogicalAND(); ;

            while (true)
            {
                if (Match(TokenType.BARBAR))
                {
                    result = new ConditionalExpression(Expressions.ConditionalExpression.Operator.Or, result, LogicalAND());
                    continue;
                }
                break;
            }
            
            return result;
        }

        private Expression LogicalAND()
        {
            Expression result = BitwiseOR();

            while (true)
            {
                if (Match(TokenType.AMPAMP))
                {
                    result = new ConditionalExpression(Expressions.ConditionalExpression.Operator.And, result, BitwiseOR());
                    continue;
                }
                break;
            }
            return result;
        }

        private Expression BitwiseOR()
        {
            Expression result = BitwiseXOR();

            while (Match(TokenType.BAR))
            {
                result = new BinaryExpression("|", result, BitwiseXOR());
            }

            return result;
        }

        private Expression BitwiseXOR()
        {
            Expression result = BitwiseAND();

            while (Match(TokenType.CARET))
            {
                result = new BinaryExpression("^", result, BitwiseAND());
            }

            return result;
        }

        private Expression BitwiseAND()
        {
            Expression result = Equality();

            while (Match(TokenType.AMP))
            {
                result = new BinaryExpression("&", result, Equality());
            }

            return result;
        }

        private Expression Equality()
        {
            Expression result = ConditionalExpression();

            while (Match(TokenType.EQEQ))
            {
                result = new ConditionalExpression(Expressions.ConditionalExpression.Operator.Equals, result, ConditionalExpression());
            }
            while (Match(TokenType.EXCLEQ))
            {
                result = new ConditionalExpression(Expressions.ConditionalExpression.Operator.NotEquals, result, ConditionalExpression());
            }

            return result;
        }

        private Expression ConditionalExpression()
        {
            Expression result = Shift();

            while (true)
            {
                if (Match(TokenType.LT))
                {
                    result = new ConditionalExpression(Expressions.ConditionalExpression.Operator.LT, result, Shift());
                    continue;
                }
                if (Match(TokenType.LTEQ))
                {
                    result = new ConditionalExpression(Expressions.ConditionalExpression.Operator.LTEQ, result, Shift());
                    continue;
                }
                if (Match(TokenType.GT))
                {
                    result = new ConditionalExpression(Expressions.ConditionalExpression.Operator.GT, result, Shift());
                    continue;
                }
                if (Match(TokenType.GTEQ))
                {
                    result = new ConditionalExpression(Expressions.ConditionalExpression.Operator.GTEQ, result, Shift());
                    continue;
                }
                break;
            }
            return result;
        }

        private Expression Shift()
        {
            Expression result = Additive();
            while (true)
            {
                if (Match(TokenType.LTLT))
                {
                    result = new BinaryExpression("<<", result, Additive());
                    continue;
                }
                if (Match(TokenType.GTGT))
                {
                    result = new BinaryExpression(">>", result, Additive());
                    continue;
                }
                break;
            }
            return result;
        }

        private Expression Additive()
        {
            Expression result = Multiplicate();
            while (true)
            {
                if (Match(TokenType.Plus))
                {
                    result = new BinaryExpression('+', result, Multiplicate());
                    continue;
                }
                if (Match(TokenType.Minus))
                {
                    result = new BinaryExpression('-', result, Multiplicate());
                    continue;
                }
                break;
            }
            return result;
        }

        private Expression Multiplicate()
        {
            Expression result = Unary();
            while (true)
            {
                if (Match(TokenType.Star))
                {
                    result = new BinaryExpression('*', result, Unary());
                    continue;
                }
                if (Match(TokenType.Slash))
                {
                    result = new BinaryExpression('/', result, Unary());
                    continue;
                }
                break;
            }
            return result;
        }

        private Expression Unary()
        {
            if (LookMatch(0, TokenType.Word) && SizedTypes.IsTypeName(Get(0).GetText()))
            {
                string type = Consume(TokenType.Word).GetText();
                // Parse a typed literal directly, before conversion to double.
                // This preserves all digits of int64/uint64, including MinValue.
                bool negative = LookMatch(0, TokenType.Minus) &&
                    (LookMatch(1, TokenType.Number) || LookMatch(1, TokenType.HEX));
                if (negative) Consume(TokenType.Minus);
                if (LookMatch(0, TokenType.Number))
                    return new ExplicitTypeExpression(type, Consume(TokenType.Number).GetText(), false, negative);
                if (LookMatch(0, TokenType.HEX))
                    return new ExplicitTypeExpression(type, Consume(TokenType.HEX).GetText(), true, negative);
                return new ExplicitTypeExpression(type, Unary());
            }
            if (Match(TokenType.Minus))
            {
                return new UnaryExpression('-', Unary());
            }
            if (Match(TokenType.EXCL))
            {
                return new UnaryExpression('!', Unary());
            }
            if (Match(TokenType.TILDE))
            {
                return new UnaryExpression('~', Unary());
            }
            return Primary();
        }
        
        private Expression Primary()
        {
            Token current = Get(0);
            
            if (Match(TokenType.Number))
            {
                return new ValueExpression(new DoubleValue(double.Parse(current.GetText(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)));
            }
            else if (Match(TokenType.HEX))
            {
                return new ValueExpression(new DoubleValue(Convert.ToInt32(current.GetText(), 16)));
            }
            else if (LookMatch(0, TokenType.Word) && LookMatch(1, TokenType.LParen))
            {
                return FunctionalExpression();
            }
            else if (Match(TokenType.LParen))
            {
                Expression expression = Expression();
                Match(TokenType.RParen);
                return expression;
            }
            else if (LookMatch(0, TokenType.Word) && LookMatch(1, TokenType.LBracket))
            {
                return Element();
            }
            else if (LookMatch(0, TokenType.Word) && LookMatch(1, TokenType.Point) && LookMatch(2, TokenType.Word))
            {
                string structureName = current.GetText();
                Consume(TokenType.Word);
                Consume(TokenType.Point);
                string valueName = Consume(TokenType.Word).GetText();
                return new StructureExpression(structureName, valueName);
            }
            else if (Match(TokenType.Text))
            {
                return new ValueExpression(new StringValue(current.GetText()));
            }
            else if (Match(TokenType.Null))
            {
                return new ValueExpression(new NullValue());

            }
            else if (Match(TokenType.True))
            {
                return new ValueExpression(true);
            }
            else if (Match(TokenType.False))
            {
                return new ValueExpression(false);
            }
            else if (Match(TokenType.Word))
            {
                return new VariableExpression(current.GetText());
            }
            throw new StlException(StlErrorKind.Syntax,
                "Unexpected token " + Get(0).GetTokenType() + " '" + current.GetText() + "'.",
                null, pos);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool Match(TokenType type)
        {
            if (!Check(type)) return false;
            pos++;
            return true;
        }

        private bool Check(TokenType type)
        {
            return Get(0).GetTokenType() == type;
        }

        private bool LookMatch(int pos, TokenType type)
        {
            return Get(pos).GetTokenType() == type;
        }

        private Token Get(int relativePosition)
        {
            int position = pos + relativePosition;
            if ((uint)position >= (uint)size) return EOF;

            return tokens[position];
        }
        
        private Token Consume(TokenType type)
        {
            Token current = Get(0);
            TokenType currentType = current.GetTokenType();
            if (type != currentType)
            {
                throw new StlException(StlErrorKind.Syntax,
                    "Expected " + type + ", but found " + currentType + " '" + current.GetText() + "'.",
                    null, pos);
            }
            pos++;
            return current;
        }
    }
}
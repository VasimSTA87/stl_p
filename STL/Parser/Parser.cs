using STL.Expressions;
using STL.LIb;
using STL.Statements;
using System;
using System.Collections.Generic;

namespace STL.Parser
{
    internal partial class Parser
    {
        private readonly List<Token> tokens;
        private int pos;
        private readonly int size;
        private readonly string sourceFile;
        private bool recognizeLambda = true;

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
                {
                    if (Match(TokenType.Semicolon)) continue;
                    statements.Add(StatementOrBlock());
                }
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
                if (Match(TokenType.Semicolon)) continue;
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
            Statement machineStatement = CpuStatement();
            if (machineStatement != null) return machineStatement;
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
            if (MachineBlockStart()) return new FunctionalStatement(MachineZeroBlock());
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

        // Contextual keyword: existing variables/functions named "to" remain valid.
        private bool IsToConversionStatement()
        {
            return LookMatch(0, TokenType.Word) && Get(0).GetText() == "to" &&
                LookMatch(1, TokenType.Word);
        }

        private Statement ToConversionStatement()
        {
            Consume(TokenType.Word); // to
            string target = Consume(TokenType.Word).GetText();
            byte encoding = TextEncoding.Id(target);
            if (!SizedTypes.IsTypeName(target) && encoding == 0)
                throw new StlException(StlErrorKind.Syntax,
                    "Expected a numeric type or text encoding after 'to', got '" + target + "'.", sourceFile, pos);
            string variable = Consume(TokenType.Word).GetText();
            if (Check(TokenType.LBracket) || Check(TokenType.Point) || Check(TokenType.LParen))
                throw new StlException(StlErrorKind.Syntax,
                    "'to' expects an existing named variable, not an element, field or call.", sourceFile, pos);
            var source = new VariableExpression(variable);
            // Use the same explicit assignment path as 'a = int16 a'.
            // The RHS is evaluated before replacing the existing variable.
            if (encoding == 0)
                return new AssigmentStatement(variable, new ExplicitTypeExpression(target, source));

            // Internal name: a user function named encode cannot override the operator.
            var conversion = new FunctionalExpression("$textEncode");
            conversion.AddArguments(source);
            conversion.AddArguments(new ValueExpression(new DoubleValue(encoding)));
            return new AssigmentStatement(variable, conversion);
        }

        private Statement AssigmentStatement()
        {
            if (IsToConversionStatement()) return ToConversionStatement();
            if (Check(TokenType.Colon)) return DirectRegisterStatement();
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
                    var indices = ParseIndices();

                    if (Match(TokenType.EQ))
                        return BuildElementWrite(variable, indices, Expression());
                    if (Match(TokenType.PlusEQ))
                        return BuildArrayCompoundAssigment(variable, indices, '+', Expression());
                    if (Match(TokenType.MinusEQ))
                        return BuildArrayCompoundAssigment(variable, indices, '-', Expression());
                    if (Match(TokenType.StarEQ))
                        return BuildArrayCompoundAssigment(variable, indices, '*', Expression());
                    if (Match(TokenType.SlashEQ))
                        return BuildArrayCompoundAssigment(variable, indices, '/', Expression());
                    if (Match(TokenType.AMPEQ))
                        return BuildArrayCompoundAssigment(variable, indices, "&", Expression());
                    if (Match(TokenType.BAREQ))
                        return BuildArrayCompoundAssigment(variable, indices, "|", Expression());
                    if (Match(TokenType.CARETEQ))
                        return BuildArrayCompoundAssigment(variable, indices, "^", Expression());
                    if (Match(TokenType.LTLTEQ))
                        return BuildArrayCompoundAssigment(variable, indices, "<<", Expression());
                    if (Match(TokenType.GTGTEQ))
                        return BuildArrayCompoundAssigment(variable, indices, ">>", Expression());
                    if (Match(TokenType.PlusPlus))
                        return BuildArrayCompoundAssigment(variable, indices, '+', One());
                    if (Match(TokenType.MinusMinus))
                        return BuildArrayCompoundAssigment(variable, indices, '-', One());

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

        private List<Expression> ParseIndices()
        {
            var indices = new List<Expression>();
            do
            {
                if (Check(TokenType.EOF) || Check(TokenType.RBracket) || Check(TokenType.Comma))
                    throw new StlException(StlErrorKind.Syntax,
                        "Expected an array index. Separate indices with spaces.", sourceFile, pos);
                indices.Add(NestedExpression());
            } while (!Match(TokenType.RBracket));
            return indices;
        }

        // Keep single-index access (including strings) on the original path.
        // Both backends already implement multi-index calls and their bounds checks.
        private static FunctionalExpression IndexedCall(string name, string variable, List<Expression> indices)
        {
            var call = new FunctionalExpression(name);
            call.AddArguments(new VariableExpression(variable));
            foreach (var index in indices) call.AddArguments(index);
            return call;
        }

        private static Expression BuildElementRead(string variable, List<Expression> indices)
        {
            if (indices.Count == 1) return new ArrayAccesExpression(variable, indices[0]);
            return IndexedCall("arrGet", variable, indices);
        }

        private static Statement BuildElementWrite(string variable, List<Expression> indices, Expression value)
        {
            if (indices.Count == 1) return new ArrayAssigmentStatement(variable, indices[0], value);
            var call = IndexedCall("arrSet", variable, indices);
            call.AddArguments(value);
            return new FunctionalStatement(call);
        }

        private Statement BuildArrayCompoundAssigment(string variable, List<Expression> indices, char operation, Expression value)
        {
            return BuildArrayCompoundAssigment(variable, indices, operation.ToString(), value);
        }

        private Statement BuildArrayCompoundAssigment(string variable, List<Expression> indices, string operation, Expression value)
        {
            return BuildElementWrite(variable, indices,
                new BinaryExpression(operation, BuildElementRead(variable, indices), value));
        }

        private Expression One()
        {
            return new ValueExpression(new DoubleValue(1));
        }

        // The initializer's assignment distinguishes a value-producing
        // loop from an ordinary expression: i = start condition update value.
        private Expression ParseArrayComprehension()
        {
            string variable = Consume(TokenType.Word).GetText();
            Consume(TokenType.EQ);
            Expression initial = Expression();
            Expression condition = Expression();
            var increment = AssigmentStatement() as AssigmentStatement;
            if (increment == null || increment.NativeVariable != variable)
                throw new StlException(StlErrorKind.Syntax,
                    "Array comprehension update must assign its loop variable '" + variable + "'.", sourceFile, pos);
            Expression selector = Expression();
            return new ArrayComprehensionExpression(variable, initial, condition, increment, selector);
        }

        // At the outer level of an if condition or for update, => marks
        // the body. Within explicit delimiters, actual lambdas remain valid.
        private T ParseWithLambdaRecognition<T>(bool enabled, Func<T> parse)
        {
            bool previous = recognizeLambda;
            recognizeLambda = enabled;
            try { return parse(); }
            finally { recognizeLambda = previous; }
        }

        private Expression NestedExpression()
        {
            return ParseWithLambdaRecognition<Expression>(true, Expression);
        }

        private Statement ControlBody()
        {
            Match(TokenType.Arrow);
            return StatementOrBlock();
        }

        private Statement IfElse()
        {
            Expression conditional = ParseWithLambdaRecognition<Expression>(false, Expression);
            Statement ifStatement = ControlBody();
            Statement elseStatement = null;

            if (Match(TokenType.Else))
                elseStatement = ControlBody();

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
            Statement increment = ParseWithLambdaRecognition<Statement>(false, AssigmentStatement);
            Statement statement = ControlBody();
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
            if (IsToConversionStatement()) return true;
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

        private string DirectRegisterName()
        {
            Consume(TokenType.Colon);
            return ":" + Consume(TokenType.Word).GetText();
        }

        private Statement DirectRegisterStatement()
        {
            string name = DirectRegisterName();
            if (VectorName(name)) return VectorStatement(name);
            string op;
            if (Match(TokenType.EQ)) op = "=";
            else if (Match(TokenType.Plus) || Match(TokenType.PlusEQ)) op = "+";
            else if (Match(TokenType.Minus) || Match(TokenType.MinusEQ)) op = "-";
            else if (Match(TokenType.Star) || Match(TokenType.StarEQ)) op = "*";
            else if (Match(TokenType.AMP) || Match(TokenType.AMPEQ)) op = "&";
            else if (Match(TokenType.BAR) || Match(TokenType.BAREQ)) op = "|";
            else if (Match(TokenType.CARET) || Match(TokenType.CARETEQ)) op = "^";
            else if (Match(TokenType.Slash)) op = "div";
            else if (Match(TokenType.Percent)) op = "mod";
            else if (Match(TokenType.LTLT)) op = "shl";
            else if (Match(TokenType.GTGT)) op = "shr";
            else if (Match(TokenType.RotateLeft)) op = "rol";
            else if (Match(TokenType.RotateRight)) op = "ror";
            else if (Check(TokenType.Word) && CpuOperator(Get(0).GetText()))
                op = Consume(TokenType.Word).GetText();
            else if (Match(TokenType.PlusPlus)) op = "inc";
            else if (Match(TokenType.MinusMinus)) op = "dec";
            else if (Check(TokenType.Word) && (Get(0).GetText() == "inc" || Get(0).GetText() == "dec" ||
                     Get(0).GetText() == "not" || Get(0).GetText() == "neg"))
                op = Consume(TokenType.Word).GetText();
            else throw new StlException(StlErrorKind.Syntax, "Expected a register assignment or operation after " + name, sourceFile, pos);
            var call = new FunctionalExpression(name + "/" + op);
            if (CpuBinary(op))
            {
                int reg;
                int width = STL.Compiler.Native.X64Emitter.CpuWidth(name, out reg);
                byte[] bytes;
                if (op == "=" && TryReadByteTextLiteral(out bytes))
                    call.AddArguments(PackRegisterText(name, width, bytes));
                else if (Check(TokenType.LBracket) && width > 0) call.AddArguments(ReadAddress("uint" + width));
                else call.AddArguments(Expression());
            }
            return new FunctionalStatement(call);
        }

        private bool MachineBlockStart()
        {
            return Check(TokenType.Word) && Get(0).GetText() == "asm64" && LookMatch(1, TokenType.LBrace);
        }

        private Expression MachineZeroBlock()
        {
            Consume(TokenType.Word);
            return MachineBlock(new ValueExpression(new DoubleValue(0)));
        }

        private Expression MachineBlock(Expression input)
        {
            var call = new FunctionalExpression("asm64");
            call.AddArguments(input);
            Consume(TokenType.LBrace);
            while (!Match(TokenType.RBrace))
            {
                if (Check(TokenType.EOF) || call.NativeArguments.Count > 256)
                    throw new StlException(StlErrorKind.Syntax, "Unclosed asm64 block or more than 256 instructions.", sourceFile, pos);
                string instruction;
                if (Match(TokenType.Colon))
                {
                    string dest = ":" + Consume(TokenType.Word).GetText();
                    string op;
                    if (Match(TokenType.EQ)) op = "=";
                    else if (Match(TokenType.Plus)) op = "+";
                    else if (Match(TokenType.Minus)) op = "-";
                    else if (Match(TokenType.Star)) op = "*";
                    else if (Match(TokenType.AMP)) op = "&";
                    else if (Match(TokenType.BAR)) op = "|";
                    else if (Match(TokenType.CARET)) op = "^";
                    else if (Match(TokenType.LTLT)) op = "<<";
                    else if (Match(TokenType.GTGT)) op = ">>";
                    else op = Consume(TokenType.Word).GetText();
                    instruction = dest + " " + op;
                    if (op != "neg" && op != "not" && op != "inc" && op != "dec" && op != "bswap")
                    {
                        string rhs;
                        if (Match(TokenType.Colon)) rhs = ":" + Consume(TokenType.Word).GetText();
                        else if (Check(TokenType.HEX)) rhs = "#" + Consume(TokenType.HEX).GetText();
                        else if (Check(TokenType.Word)) rhs = Consume(TokenType.Word).GetText();
                        else
                        {
                            string sign = Match(TokenType.Minus) ? "-" : "";
                            rhs = sign + Consume(TokenType.Number).GetText();
                        }
                        instruction += " " + rhs;
                    }
                }
                else
                {
                    string word = Consume(TokenType.Word).GetText();
                    if (word == "label" || STL.Compiler.Native.X64Emitter.MachineBranchCode(word) >= 0)
                        instruction = word + " " + Consume(TokenType.Word).GetText();
                    else if (Match(TokenType.Colon)) instruction = "label " + word;
                    else throw new StlException(StlErrorKind.Syntax, "Expected a register, label or branch in asm64.", sourceFile, pos);
                }
                call.AddArguments(new ValueExpression(new StringValue(instruction)));
            }
            if (call.NativeArguments.Count == 1)
                throw new StlException(StlErrorKind.Syntax, "Empty asm64 block.", sourceFile, pos);
            return call;
        }

        // Only evaluate operators on already reduced numeric literals. Never run
        // an arbitrary subtree, a register read or a user function while parsing.
        private static Value ConstantNumber(Expression node, int depth)
        {
            if (depth >= 256) throw new InvalidOperationException("Expression is too deep.");
            Value result;
            if (node is ValueExpression literal && literal.NativeValue is DoubleValue)
                result = literal.Eval();
            else if (node is ExplicitTypeExpression cast)
                result = cast.NativeHasLiteral ? cast.Eval() :
                    SizedTypes.ConvertValue(cast.TypeName, ConstantNumber(cast.NativeOperand, depth + 1), true);
            else if (node is UnaryExpression unary)
                result = new UnaryExpression(unary.NativeOperator,
                    new ValueExpression(ConstantNumber(unary.NativeOperand, depth + 1))).Eval();
            else if (node is BinaryExpression binary)
                result = new BinaryExpression(binary.NativeOperator,
                    new ValueExpression(ConstantNumber(binary.NativeLeft, depth + 1)),
                    new ValueExpression(ConstantNumber(binary.NativeRight, depth + 1))).Eval();
            else if (node is ConditionalExpression comparison)
                result = new ConditionalExpression(comparison.NativeOperator,
                    new ValueExpression(ConstantNumber(comparison.NativeLeft, depth + 1)),
                    new ValueExpression(ConstantNumber(comparison.NativeRight, depth + 1))).Eval();
            else
                throw new InvalidOperationException("Expected a constant numeric expression.");

            if (result is DoubleValue number)
            {
                double value = number.ToDouble();
                if (double.IsNaN(value) || double.IsInfinity(value))
                    throw new ArithmeticException("Non-finite result (division by zero or overflow).");
            }
            return result;
        }

        private Expression FunctionalExpression()
        {
            string name = Consume(TokenType.Word).GetText();
            Consume(TokenType.LParen);
            if (name == "comptime")
            {
                int start = pos - 2;
                if (Check(TokenType.RParen))
                    throw new StlException(StlErrorKind.Syntax, "comptime expects one expression.", sourceFile, start);
                Expression argument = Expression();
                if (!Match(TokenType.RParen))
                    throw new StlException(StlErrorKind.Syntax, "comptime expects one expression followed by ')'.", sourceFile, start);
                try
                {
                    Value result = ConstantNumber(argument, 0);
                    var sized = result as SizedNumber;
                    if (sized != null) return new ExplicitTypeExpression(sized);
                    return new ValueExpression(result);
                }
                catch (Exception error) when (error is StlException || error is ArithmeticException ||
                                              error is FormatException || error is InvalidOperationException)
                {
                    throw new StlException(StlErrorKind.Syntax, "comptime: " + error.Message, sourceFile, start, error);
                }
            }
            FunctionalExpression function = new FunctionalExpression(name);
            while (!Check(TokenType.RParen))
            {
                if (Match(TokenType.Comma))
                    continue;
                function.AddArguments(NestedExpression());
                Match(TokenType.Comma);
            }
            Consume(TokenType.RParen);
            if (name == "asm64" && function.NativeArguments.Count == 1 && Check(TokenType.LBrace))
                return MachineBlock(function.NativeArguments[0]);
            return function;
        }

        private Expression Element()
        {
            string variable = Consume(TokenType.Word).GetText();
            Consume(TokenType.LBracket);
            return BuildElementRead(variable, ParseIndices());
        }

        private Expression Expression()
        {
            // Ternary selection has lower precedence than || and is
            // right-associative. The semicolon separates its two results.
            Expression condition = LogicalOR();
            if (!Match(TokenType.Question)) return condition;
            Expression whenTrue = Expression();
            Consume(TokenType.Semicolon);
            Expression whenFalse = Expression();
            return new TernaryExpression(condition, whenTrue, whenFalse);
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

        // A quoted byte literal is encoded once while parsing. Bare uint8[]
        // is still an empty array; uint8[address] is still a memory read.
        private bool TryReadByteTextLiteral(out byte[] bytes)
        {
            bytes = null;
            if (!LookMatch(0, TokenType.Word) || Get(0).GetText() != "uint8" ||
                !LookMatch(1, TokenType.LBracket) || !LookMatch(2, TokenType.RBracket))
                return false;
            byte encoding = 2; // UTF-8
            int literal = 3;
            if (LookMatch(literal, TokenType.Word))
            {
                encoding = TextEncoding.Id(Get(literal).GetText());
                if (encoding == 0) return false;
                literal++;
            }
            if (!LookMatch(literal, TokenType.Text)) return false;
            pos += literal;
            string text = Consume(TokenType.Text).GetText();
            try { bytes = TextEncoding.Encode(text, encoding); }
            catch (Exception ex) when (ex is System.Text.EncoderFallbackException || ex is StlException)
            {
                throw new StlException(StlErrorKind.Syntax, "Invalid encoded byte literal: " + ex.Message, sourceFile, pos, ex);
            }
            return true;
        }

        private static ExplicitTypeExpression UnsignedLiteral(int width, ulong value)
        {
            return new ExplicitTypeExpression("uint" + width,
                value.ToString(System.Globalization.CultureInfo.InvariantCulture), false, false);
        }

        private int RegisterByteCapacity(string name, int width)
        {
            if (width != 8 && width != 16 && width != 32 && width != 64)
                throw new StlException(StlErrorKind.Syntax, "Byte interpretation requires an 8, 16, 32 or 64-bit general-purpose register: " + name, sourceFile, pos);
            return width / 8;
        }

        private Expression PackRegisterText(string name, int width, byte[] bytes)
        {
            int capacity = RegisterByteCapacity(name, width);
            if (bytes.Length > capacity)
                throw new StlException(StlErrorKind.Syntax, name + " fits " + capacity +
                    " bytes; the encoded literal contains " + bytes.Length + " bytes.", sourceFile, pos);
            ulong packed = 0;
            for (int i = 0; i < bytes.Length; i++)
                packed |= (ulong)bytes[i] << (8 * i);
            // No text object, pointer, encoding tag or length is stored in the register.
            return UnsignedLiteral(width, packed);
        }

        private static FunctionalExpression NewRawByteLiteral()
        {
            return new FunctionalExpression(Expressions.FunctionalExpression.ArrayLiteral)
            {
                LiteralElementType = "uint8",
                LiteralRank = 1
            };
        }

        private Expression RegisterByteView(string name)
        {
            int reg;
            int width = STL.Compiler.Native.X64Emitter.CpuWidth(name, out reg);
            int capacity = RegisterByteCapacity(name, width);
            var result = NewRawByteLiteral();
            // Read every byte in the selected register width, including zeros.
            for (int i = 0; i < capacity; i++)
            {
                Expression value = new ExplicitTypeExpression("uint64", new FunctionalExpression(name));
                if (i != 0)
                    value = new BinaryExpression(">>", value, UnsignedLiteral(64, (ulong)(8 * i)));
                value = new BinaryExpression("&", value, UnsignedLiteral(64, 255));
                result.AddArguments(new ExplicitTypeExpression("uint8", value));
            }
            return result;
        }

        // Newlines are not tokens. Preserve a bare uint8[] followed by a
        // direct-register statement instead of consuming the next statement.
        private bool RegisterViewAfterEmptyArray()
        {
            if (!LookMatch(0, TokenType.Colon) || !LookMatch(1, TokenType.Word))
                return false;
            if (VectorName(":" + Get(1).GetText())) return false;
            switch (Get(2).GetTokenType())
            {
                case TokenType.EQ:
                case TokenType.Plus: case TokenType.PlusEQ: case TokenType.PlusPlus:
                case TokenType.Minus: case TokenType.MinusEQ: case TokenType.MinusMinus:
                case TokenType.Star: case TokenType.StarEQ:
                case TokenType.AMP: case TokenType.AMPEQ:
                case TokenType.BAR: case TokenType.BAREQ:
                case TokenType.CARET: case TokenType.CARETEQ:
                case TokenType.Slash: case TokenType.Percent:
                case TokenType.LTLT: case TokenType.GTGT:
                case TokenType.RotateLeft: case TokenType.RotateRight:
                    return false;
                case TokenType.Word:
                    string op = Get(2).GetText();
                    return !CpuOperator(op) && op != "inc" && op != "dec" &&
                        op != "not" && op != "neg";
                default:
                    return true;
            }
        }

        private Expression Unary()
        {
            if (recognizeLambda && IsLambdaStart()) return ParseLambda();
            if (LookMatch(0, TokenType.Word) && TextEncoding.Id(Get(0).GetText()) != 0)
            {
                byte encoding = TextEncoding.Id(Consume(TokenType.Word).GetText());
                if (Check(TokenType.Text))
                    return new ValueExpression(new StringValue(Consume(TokenType.Text).GetText(), encoding));
                // Prefix interprets existing bytes, not transcodes them.
                var view = new FunctionalExpression("$textView");
                // Register width selects the byte count, not a trailing argument.
                Expression operand = Unary();
                var register = operand as FunctionalExpression;
                if (register != null && register.NativeName.StartsWith(":", StringComparison.Ordinal) &&
                    register.NativeArguments.Count == 0)
                    operand = RegisterByteView(register.NativeName);
                view.AddArguments(operand);
                view.AddArguments(new ValueExpression(new DoubleValue(encoding)));
                return view;
            }
            byte[] rawBytes;
            if (TryReadByteTextLiteral(out rawBytes))
            {
                var raw = NewRawByteLiteral();
                foreach (byte b in rawBytes) raw.AddArguments(UnsignedLiteral(8, b));
                return raw;
            }
            if (LookMatch(0, TokenType.Word) && SizedTypes.IsTypeName(Get(0).GetText()))
            {
                string type = Consume(TokenType.Word).GetText();
                // Empty brackets create a fresh typed numeric array.
                // Nonempty brackets keep their existing typed memory-read meaning.
                if (LookMatch(0, TokenType.LBracket) && LookMatch(1, TokenType.RBracket))
                {
                    Consume(TokenType.LBracket);
                    Consume(TokenType.RBracket);
                    // Untagged view of all bytes in the selected register.
                    if (type == "uint8" && RegisterViewAfterEmptyArray())
                        return RegisterByteView(DirectRegisterName());
                    return new FunctionalExpression(Expressions.FunctionalExpression.ArrayLiteral)
                    {
                        LiteralElementType = type,
                        LiteralRank = 1
                    };
                }
                // Parse a typed literal directly, before conversion to double.
                // This preserves all digits of int64/uint64, including MinValue.
                if (Check(TokenType.LBracket) && !LookMatch(1, TokenType.RBracket) && SizedTypes.IsInteger(type) && type != "uint1")
                    return ReadAddress(type);
                bool negative = LookMatch(0, TokenType.Minus) &&
                    (LookMatch(1, TokenType.Number) || LookMatch(1, TokenType.HEX));
                if (negative) Consume(TokenType.Minus);
                if (LookMatch(0, TokenType.Number))
                    return new ExplicitTypeExpression(type, Consume(TokenType.Number).GetText(), false, negative);
                if (LookMatch(0, TokenType.HEX))
                    return new ExplicitTypeExpression(type, Consume(TokenType.HEX).GetText(), true, negative);
                return new ExplicitTypeExpression(type, Unary());
            }
            if (Check(TokenType.LBracket)) return ReadAddress("");
            if (Match(TokenType.AMP))
            {
                if (Check(TokenType.LBracket)) return MemoryAddress();
                if (Check(TokenType.Word) && SizedTypes.IsInteger(Get(0).GetText()))
                {
                    string type = Consume(TokenType.Word).GetText();
                    if (type == "uint1") throw CpuError("Bit pointers are not byte addressable.");
                    return CpuCall("cast/" + type, Unary());
                }
                return CpuCall("address", Unary());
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
        
        // A parenthesized word list is a lambda only when followed by =>.
        // Ordinary grouping and space-separated function arguments are unchanged.
        private bool IsLambdaStart()
        {
            if (LookMatch(0, TokenType.Word) && LookMatch(1, TokenType.Arrow))
                return true;
            if (!Check(TokenType.LParen)) return false;
            int offset = 1;
            while (LookMatch(offset, TokenType.Word)) offset++;
            return LookMatch(offset, TokenType.RParen) && LookMatch(offset + 1, TokenType.Arrow);
        }

        private Expression ParseLambda()
        {
            var parameters = new List<string>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            bool parenthesized = Match(TokenType.LParen);
            while (!parenthesized || !Check(TokenType.RParen))
            {
                string name = Consume(TokenType.Word).GetText();
                if (SizedTypes.IsTypeName(name) || !names.Add(name))
                    throw new StlException(StlErrorKind.Syntax,
                        "Invalid or duplicate lambda parameter '" + name + "'.", sourceFile, pos);
                parameters.Add(name);
                if (!parenthesized) break;
            }
            if (parenthesized) Consume(TokenType.RParen);
            Consume(TokenType.Arrow);
            Statement body = Check(TokenType.LBrace) ? Block() : new ReturnStatement(Expression());
            return new LambdaExpression(parameters, body);
        }

        // Semicolons group cells into rows. Nested literals need no separator.
        // Unary keeps negative cells distinct. Group binary expressions with ().
        private Expression ArrayLiteral(string inheritedType = null)
        {
            string kind = inheritedType;
            var rows = new List<Expression>();
            var cells = new List<Expression>();
            int width = 0;
            while (!Match(TokenType.RBrace))
            {
                if (Check(TokenType.EOF))
                    throw new StlException(StlErrorKind.Syntax, "Expected '}' after array.", sourceFile, pos);
                if (!Match(TokenType.Semicolon))
                {
                    Expression cell;
                    if (Match(TokenType.LBrace))
                        cell = ArrayLiteral(kind);
                    else if ((kind == "int64" || kind == "uint64") &&
                        (Check(TokenType.Number) || Check(TokenType.HEX) ||
                        (Check(TokenType.Minus) && (LookMatch(1, TokenType.Number) || LookMatch(1, TokenType.HEX)))))
                    {
                        // Avoid rounding subsequent 64-bit literals through double.
                        bool negative = Match(TokenType.Minus);
                        bool hex = Check(TokenType.HEX);
                        cell = new ExplicitTypeExpression(kind,
                            Consume(hex ? TokenType.HEX : TokenType.Number).GetText(), hex, negative);
                    }
                    else cell = Unary();
                    if (kind == null && rows.Count == 0 && cells.Count == 0)
                    {
                        var prefix = cell as ExplicitTypeExpression;
                        var child = cell as FunctionalExpression;
                        if (prefix != null) kind = prefix.TypeName;
                        else if (child != null) kind = child.LiteralElementType;
                    }
                    cells.Add(cell);
                    continue;
                }
                if (cells.Count == 0)
                    throw new StlException(StlErrorKind.Syntax, "Empty array row.", sourceFile, pos);
                if (width != 0 && cells.Count != width)
                    throw new StlException(StlErrorKind.Syntax,
                        "Array row " + (rows.Count + 1) + " has " + cells.Count +
                        " columns, expected " + width + ".", sourceFile, pos);
                width = cells.Count;
                rows.Add(new FunctionalExpression(Expressions.FunctionalExpression.ArrayLiteral, cells));
                cells = new List<Expression>();
            }
            if (rows.Count != 0 && cells.Count != 0)
                throw new StlException(StlErrorKind.Syntax, "Expected ';' after final row.", sourceFile, pos);
            var literal = new FunctionalExpression(Expressions.FunctionalExpression.ArrayLiteral,
                rows.Count == 0 ? cells : rows);
            if (kind != null && inheritedType == null)
                BindTypedLiteral(literal, kind, new List<int>(), 0);
            else if (kind != null)
                literal.LiteralElementType = kind;
            return literal;
        }

        // Traverse the syntax tree only. No initializer is evaluated here.
        private void BindTypedLiteral(FunctionalExpression node, string kind, List<int> shape, int depth)
        {
            var items = node.NativeArguments;
            if (depth >= 8 || items.Count == 0)
                throw new StlException(StlErrorKind.Syntax,
                    "Typed arrays require 1..8 nonempty dimensions.", sourceFile, pos);
            bool first = depth == shape.Count;
            if (first) shape.Add(items.Count);
            else if (shape[depth] != items.Count)
                throw new StlException(StlErrorKind.Syntax,
                    "Typed array dimensions must match.", sourceFile, pos);

            for (int i = 0; i < items.Count; i++)
            {
                var child = items[i] as FunctionalExpression;
                bool nested = child != null && child.NativeName == Expressions.FunctionalExpression.ArrayLiteral;
                if (!(first && i == 0) && nested != (depth + 1 < shape.Count))
                    throw new StlException(StlErrorKind.Syntax,
                        "Typed array elements must have the same rank.", sourceFile, pos);
                if (nested) BindTypedLiteral(child, kind, shape, depth + 1);
            }
            node.LiteralElementType = kind;
            node.LiteralRank = shape.Count - depth;
        }

        private Expression Primary()
        {
            if (Match(TokenType.LBrace)) return ParseWithLambdaRecognition<Expression>(true, () => ArrayLiteral());
            if (LookMatch(0, TokenType.Word) && LookMatch(1, TokenType.EQ))
                return ParseArrayComprehension();
            if (Check(TokenType.Colon)) return new FunctionalExpression(DirectRegisterName());
            if (MachineBlockStart()) return MachineZeroBlock();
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
                Expression expression = NestedExpression();
                Consume(TokenType.RParen);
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
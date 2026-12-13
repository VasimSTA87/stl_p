using System;
using System.Collections.Generic;

namespace STL.Compiler
{
    internal sealed class ProgramNode
    {
        public IList<StatementNode> Statements { get; private set; }

        public ProgramNode(IList<StatementNode> statements)
        {
            Statements = statements;
        }
    }

    internal sealed class StringAssignmentNode : StatementNode
    {
        public string Name { get; private set; }
        public ExpressionNode Expression { get; private set; }

        public StringAssignmentNode(string name, ExpressionNode expression)
        {
            Name = name;
            Expression = expression;
        }
    }

    internal sealed class ForNode : StatementNode
    {
        public StatementNode Initializer { get; private set; }
        public ExpressionNode Condition { get; private set; }
        public StatementNode Increment { get; private set; }
        public IList<StatementNode> Statements { get; private set; }

        public ForNode(StatementNode initializer, ExpressionNode condition, StatementNode increment, IList<StatementNode> statements)
        {
            Initializer = initializer;
            Condition = condition;
            Increment = increment;
            Statements = statements;
        }
    }

    internal sealed class DoWhileNode : StatementNode
    {
        public ExpressionNode Condition { get; private set; }
        public IList<StatementNode> Statements { get; private set; }

        public DoWhileNode(ExpressionNode condition, IList<StatementNode> statements)
        {
            Condition = condition;
            Statements = statements;
        }
    }

    internal sealed class BreakNode : StatementNode
    {
    }

    internal sealed class ContinueNode : StatementNode
    {
    }

    internal sealed class ArraySetNode : StatementNode
    {
        public string Name { get; private set; }
        public ExpressionNode Index { get; private set; }
        public ExpressionNode Value { get; private set; }

        public ArraySetNode(string name, ExpressionNode index, ExpressionNode value)
        {
            Name = name;
            Index = index;
            Value = value;
        }
    }

    internal sealed class StringNode : ExpressionNode
    {
        public string Value { get; private set; }

        public StringNode(string value)
        {
            Value = value;
        }
    }

    internal sealed class ArrayGetNode : ExpressionNode
    {
        public string Name { get; private set; }
        public ExpressionNode Index { get; private set; }

        public ArrayGetNode(string name, ExpressionNode index)
        {
            Name = name;
            Index = index;
        }
    }

    internal sealed class FunctionNode : StatementNode
    {
        public string Name { get; private set; }
        public IList<string> Parameters { get; private set; }
        public IList<bool> ArrayParameters { get; private set; }
        public bool ReturnsArray { get; private set; }
        public bool ReturnsString { get; private set; }
        public IList<StatementNode> Statements { get; private set; }

        public FunctionNode(string name, IList<string> parameters, IList<StatementNode> statements)
            : this(name, parameters, CreateScalarParameterTypes(parameters), false, false, statements)
        {
        }

        public FunctionNode(string name, IList<string> parameters, IList<bool> arrayParameters, IList<StatementNode> statements)
            : this(name, parameters, arrayParameters, false, false, statements)
        {
        }

        public FunctionNode(string name, IList<string> parameters, IList<bool> arrayParameters, bool returnsArray, bool returnsString, IList<StatementNode> statements)
        {
            Name = name;
            Parameters = parameters;
            ArrayParameters = arrayParameters;
            ReturnsArray = returnsArray;
            ReturnsString = returnsString;
            Statements = statements;
        }

        private static IList<bool> CreateScalarParameterTypes(IList<string> parameters)
        {
            List<bool> result = new List<bool>();
            for (int i = 0; i < parameters.Count; i++) result.Add(false);
            return result;
        }
    }

    internal sealed class ReturnNode : StatementNode
    {
        public ExpressionNode Expression { get; private set; }

        public ReturnNode(ExpressionNode expression)
        {
            Expression = expression;
        }
    }

    internal sealed class WhileNode : StatementNode
    {
        public ExpressionNode Condition { get; private set; }
        public IList<StatementNode> Statements { get; private set; }

        public WhileNode(ExpressionNode condition, IList<StatementNode> statements)
        {
            Condition = condition;
            Statements = statements;
        }
    }

    internal sealed class CallNode : ExpressionNode
    {
        public string Name { get; private set; }
        public IList<ExpressionNode> Arguments { get; private set; }

        public CallNode(string name, IList<ExpressionNode> arguments)
        {
            Name = name;
            Arguments = arguments;
        }
    }

    internal sealed class IfNode : StatementNode
    {
        public ExpressionNode Condition { get; private set; }
        public IList<StatementNode> ThenStatements { get; private set; }
        public IList<StatementNode> ElseStatements { get; private set; }

        public IfNode(ExpressionNode condition, IList<StatementNode> thenStatements, IList<StatementNode> elseStatements)
        {
            Condition = condition;
            ThenStatements = thenStatements;
            ElseStatements = elseStatements;
        }
    }

    internal sealed class LogicalNode : ExpressionNode
    {
        public string Operator { get; private set; }
        public ExpressionNode Left { get; private set; }
        public ExpressionNode Right { get; private set; }

        public LogicalNode(string operatorSymbol, ExpressionNode left, ExpressionNode right)
        {
            Operator = operatorSymbol;
            Left = left;
            Right = right;
        }
    }

    internal abstract class StatementNode
    {
    }

    internal sealed class AssignmentNode : StatementNode
    {
        public string Name { get; private set; }
        public ExpressionNode Expression { get; private set; }

        public AssignmentNode(string name, ExpressionNode expression)
        {
            Name = name;
            Expression = expression;
        }
    }

    internal sealed class ComparisonNode : ExpressionNode
    {
        public string Operator { get; private set; }
        public ExpressionNode Left { get; private set; }
        public ExpressionNode Right { get; private set; }

        public ComparisonNode(string operatorSymbol, ExpressionNode left, ExpressionNode right)
        {
            Operator = operatorSymbol;
            Left = left;
            Right = right;
        }
    }

    internal sealed class WriteNode : StatementNode
    {
        public ExpressionNode Expression { get; private set; }
        public bool NewLine { get; private set; }

        public WriteNode(ExpressionNode expression, bool newLine)
        {
            Expression = expression;
            NewLine = newLine;
        }
    }

    internal abstract class ExpressionNode
    {
    }

    internal sealed class NumberNode : ExpressionNode
    {
        public double Value { get; private set; }

        public NumberNode(double value)
        {
            Value = value;
        }
    }

    internal sealed class VariableNode : ExpressionNode
    {
        public string Name { get; private set; }

        public VariableNode(string name)
        {
            Name = name;
        }
    }

    internal sealed class UnaryNode : ExpressionNode
    {
        public char Operator { get; private set; }
        public ExpressionNode Operand { get; private set; }

        public UnaryNode(char operatorSymbol, ExpressionNode operand)
        {
            Operator = operatorSymbol;
            Operand = operand;
        }
    }

    internal sealed class BinaryNode : ExpressionNode
    {
        public char Operator { get; private set; }
        public ExpressionNode Left { get; private set; }
        public ExpressionNode Right { get; private set; }

        public BinaryNode(char operatorSymbol, ExpressionNode left, ExpressionNode right)
        {
            Operator = operatorSymbol;
            Left = left;
            Right = right;
        }
    }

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

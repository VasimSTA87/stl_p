using STL.LIb;

namespace STL.Expressions
{
    internal class UnaryExpression : Expression
    {
        private readonly char operation;
        private readonly Expression operand;

        internal char NativeOperator { get { return operation; } }
        internal Expression NativeOperand { get { return operand; } }

        public UnaryExpression(char operation, Expression operand)
        {
            this.operation = operation;
            this.operand = operand;
        }

        public Value Eval()
        {
            Value value = operand.Eval();
            if (operation == '-')
            {
                var number = value as SizedNumber;
                return number != null ? SizedTypes.Negate(number) : new DoubleValue(-value.ToDouble());
            }
            if (operation == '!')
            {
                return SizedTypes.Boolean(!value.ToBool());
            }
            if (operation == '~')
            {
                if (value is SizedNumber) throw SizedTypes.Error("Typed bitwise operations are not implemented yet.");
                return new DoubleValue(~value.ToInt());
            }
            return value;
        }
    }
}

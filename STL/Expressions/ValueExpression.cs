using STL.LIb;

namespace STL.Expressions
{
    internal class ValueExpression : Expression
    {
        private readonly Value value;

        public ValueExpression(DoubleValue value)
        {
            this.value = value;
        }

        public ValueExpression(StringValue value)
        {
            this.value = value;
        }

        public ValueExpression(Value value)
        {
            this.value = value;
        }

        public Value Eval()
        {
            return value;
        }
    }
}

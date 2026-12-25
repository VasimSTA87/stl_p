using STL.LIb;

namespace STL.Expressions
{
    internal class ValueExpression : Expression
    {
        private readonly Value value;
        private readonly bool? booleanLiteral;

        public ValueExpression(bool value)
        {
            booleanLiteral = value;
            this.value = new DoubleValue(value);
        }

        internal Value NativeValue { get { return value; } }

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
            var text = value as StringValue;
            if (text != null) return new StringValue(text.Bytes, text.EncodingId);
            return booleanLiteral.HasValue ? SizedTypes.Boolean(booleanLiteral.Value) : value;
        }
    }
}

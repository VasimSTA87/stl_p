using STL.LIb;
using System;
using System.Text;

namespace STL.Expressions
{
    internal class BinaryExpression : Expression
    {
        private readonly Expression expr1;
        private readonly Expression expr2;
        private readonly string operration;

        internal Expression NativeLeft { get { return expr1; } }
        internal Expression NativeRight { get { return expr2; } }
        internal string NativeOperator { get { return operration; } }

        public BinaryExpression(char operration, Expression expr1, Expression expr2)
            : this(operration.ToString(), expr1, expr2)
        {
        }

        public BinaryExpression(string operration, Expression expr1, Expression expr2)
        {
            this.operration = operration;
            this.expr1 = expr1;
            this.expr2 = expr2;
        }
        public Value Eval()
        {
            Value v1 = expr1.Eval();
            Value v2 = expr2.Eval();
            double result;

            if (v1 is StringValue || v1 is ArrayValue || v2 is StringValue || v2 is ArrayValue)
            {
                string s1 = v1.ToString();

                switch (operration)
                {
                    case "*":
                        int interations = v2.ToInt();
                        StringBuilder buffer = new StringBuilder();
                        for (int i = 0; i < interations; i++)
                        {
                            buffer.Append(s1);
                        }
                        return new StringValue(buffer.ToString());
                    case "+":
                        return new StringValue(s1 + v2.ToString());
                    default:
                        throw new Exception("0c00000");
                }
            }

            Value typedResult;
            if (SizedTypes.TryArithmetic(operration, v1, v2, out typedResult)) return typedResult;

            if (operration == "&" || operration == "|" || operration == "^" ||
                operration == "<<" || operration == ">>")
            {
                int aInt = v1.ToInt();
                int bInt = v2.ToInt();

                switch (operration)
                {
                    case "&": return new DoubleValue(aInt & bInt);
                    case "|": return new DoubleValue(aInt | bInt);
                    case "^": return new DoubleValue(aInt ^ bInt);
                    case "<<": return new DoubleValue(aInt << bInt);
                    case ">>": return new DoubleValue(aInt >> bInt);
                }
            }

            double a = v1.ToDouble();
            double b = v2.ToDouble();

            switch (operration)
            {
                case "+": result = a + b; break;
                case "-": result = a - b; break;
                case "*": result = a * b; break;
                case "/": result = a / b; break;
                default: return Variables.Get("zero");
            }
            return new DoubleValue(result);
        }

        public override string ToString() 
        {
            return "";
        }
    }
}

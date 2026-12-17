using STL.LIb;
using System;

namespace STL.Expressions
{
    internal class ConditionalExpression : Expression
    {
        public enum Operator
        {
            Plus,
            Minus,
            Multiply,
            Divide,
            Equals,
            NotEquals,

            LT,
            GT,
            LTEQ,
            GTEQ,
            And,
            Or,
        };
        private readonly Expression expr1;
        private readonly Expression expr2;
        private readonly Operator operration;

        internal Expression NativeLeft { get { return expr1; } }
        internal Expression NativeRight { get { return expr2; } }
        internal Operator NativeOperator { get { return operration; } }

        public ConditionalExpression(Operator operration, Expression expr1, Expression expr2)
        {
            this.operration = operration;
            this.expr1 = expr1;
            this.expr2 = expr2;
        }
        public Value Eval()
        {
            Value v1 = expr1.Eval();
            Value v2 = expr2.Eval();

            Value typedResult;
            if (SizedTypes.TryCompare(operration.ToString(), v1, v2, out typedResult)) return typedResult;

            bool result;
            double num1,num2;

            if (v1 is StringValue)
            {
                num1 = v1.ToString().CompareTo(v2.ToString());
                num2 = 0;
            }
            else
            {
                num1 = v1.ToDouble();
                num2 = v2.ToDouble();
            }

            switch (operration)
            {
                case Operator.Equals: result = num1 == num2; break;
                case Operator.NotEquals: result = num1 != num2; break;
                case Operator.LT: result = num1 < num2; break;
                case Operator.LTEQ: result = num1 <= num2; break;
                case Operator.GT: result = num1 > num2; break;
                case Operator.GTEQ: result = num1 >= num2; break;
                case Operator.And: result = (num1 != 0) && (num2 != 0); break;
                case Operator.Or: result = (num1 != 0) || (num2 != 0); break;
                default: throw new Exception("0c55000");
            }
            return SizedTypes.Boolean(result);
        }
        public override string ToString() 
        {
            return "34";
        }
    }
}

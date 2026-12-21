using STL.LIb;
using STL.Parser;

namespace STL.Expressions
{
    // A value-producing choice, not a statement or a callable lambda.
    internal sealed class TernaryExpression : Expression
    {
        internal Expression Condition { get; private set; }
        internal Expression WhenTrue { get; private set; }
        internal Expression WhenFalse { get; private set; }

        internal TernaryExpression(Expression condition, Expression whenTrue, Expression whenFalse)
        {
            Condition = condition;
            WhenTrue = whenTrue;
            WhenFalse = whenFalse;
        }

        public Value Eval()
        {
            Value condition = Condition.Eval();
            if (!(condition is DoubleValue) && !(condition is SizedNumber) && !(condition is NullValue))
                throw new StlException(StlErrorKind.Runtime, "Ternary condition must be numeric.");
            // Use STL's truth conversion: explicitly sized values must be 0
            // or 1, while legacy numbers use zero/nonzero. Never evaluate
            // the unselected result, including calls and side effects.
            return condition.ToBool() ? WhenTrue.Eval() : WhenFalse.Eval();
        }
    }
}

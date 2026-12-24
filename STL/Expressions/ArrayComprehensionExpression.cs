using System.Collections.Generic;
using STL.LIb;
using STL.Parser;
using STL.Statements;

namespace STL.Expressions
{
    internal sealed class ArrayComprehensionExpression : Expression
    {
        internal string Variable { get; private set; }
        internal Expression Initial { get; private set; }
        internal Expression Condition { get; private set; }
        internal AssigmentStatement Increment { get; private set; }
        internal Expression Selector { get; private set; }

        internal ArrayComprehensionExpression(string variable, Expression initial,
            Expression condition, AssigmentStatement increment, Expression selector)
        {
            Variable = variable;
            Initial = initial;
            Condition = condition;
            Increment = increment;
            Selector = selector;
        }

        private static bool IsNumber(Value value)
        {
            return value is DoubleValue || value is SizedNumber;
        }

        public Value Eval()
        {
            if (Variables.InNumericWorker)
                throw new StlException(StlErrorKind.Runtime, "Array comprehensions are not supported in numeric workers.");
            Value initial = Initial.Eval();
            if (!IsNumber(initial))
                throw new StlException(StlErrorKind.Runtime, "Array comprehension requires a numeric loop variable.");

            var values = new List<Value>();
            Variables.Push();
            try
            {
                // Bind a private loop variable even if its name already exists.
                Variables.BindParameter(Variable, initial);
                while (true)
                {
                    Value condition = Condition.Eval();
                    if (!IsNumber(condition) && !(condition is NullValue))
                        throw new StlException(StlErrorKind.Runtime, "Array comprehension condition must be numeric.");
                    if (!condition.ToBool()) break;
                    if (values.Count == 10000000)
                        throw new StlException(StlErrorKind.Runtime, "Array comprehension exceeds 10000000 elements.");
                    values.Add(Selector.Eval());
                    Increment.Execute();
                    if (!IsNumber(Variables.Get(Variable)))
                        throw new StlException(StlErrorKind.Runtime, "Array comprehension update requires a numeric loop variable.");
                }
            }
            finally { Variables.Pop(); }

            Value[] result = values.ToArray();
            // Keep an exact sized numeric element type when all produced
            // values agree. Other results use a normal array of STL values.
            if (result.Length > 0 && result[0] is SizedNumber first)
            {
                bool compatible = true;
                foreach (Value value in result)
                {
                    var sized = value as SizedNumber;
                    if (sized == null || sized.Kind != first.Kind) { compatible = false; break; }
                }
                if (compatible) return ArrayValue.FromTypedInitializers(result);
            }
            if (result.Length > 0 && result[0] is ArrayValue row && row.TypedRank > 0)
            {
                foreach (Value item in result)
                {
                    var child = item as ArrayValue;
                    if (child == null || child.ElementKind != row.ElementKind || child.TypedRank != row.TypedRank)
                        return new ArrayValue(result);
                }
                return ArrayValue.FromLiteral(result, row.ElementKind, row.TypedRank + 1);
            }
            return new ArrayValue(result);
        }
    }
}

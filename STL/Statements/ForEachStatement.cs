using STL.Expressions;
using STL.LIb;
using STL.Parser;

namespace STL.Statements
{
    internal class ForEachStatement : Statement
    {
        private readonly string variable;
        private readonly Expression collection;
        private readonly Expression stepExpression;
        private readonly Statement statement;

        public ForEachStatement(string variable, Expression collection, Expression stepExpression, Statement statement)
        {
            this.variable = variable;
            this.collection = collection;
            this.stepExpression = stepExpression;
            this.statement = statement;
        }

        public void Execute()
        {
            Value collectionValue = collection.Eval();
            ArrayValue array = collectionValue is ArrayValue arr ? arr : collectionValue.ToArray();
            if (array == null)
                throw new StlException(StlErrorKind.Runtime, "foreach target cannot be null.");

            int length = array.Length();
            int step = stepExpression != null ? stepExpression.Eval().ToInt() : 1;
            if (step == 0)
                throw new StlException(StlErrorKind.Runtime, "foreach step cannot be 0.");

            if (step > 0)
            {
                for (int i = 0; i < length; i += step)
                {
                    Variables.Set(variable, new DoubleValue(i));
                    try
                    {
                        statement.Execute();
                    }
                    catch (BreakStatement)
                    {
                        break;
                    }
                    catch (ContinueStatement)
                    {
                    }
                }
            }
            else
            {
                for (int i = length - 1; i >= 0; i += step)
                {
                    Variables.Set(variable, new DoubleValue(i));
                    try
                    {
                        statement.Execute();
                    }
                    catch (BreakStatement)
                    {
                        break;
                    }
                    catch (ContinueStatement)
                    {
                    }
                }
            }
        }
    }
}

using STL.LIb;
using System;

namespace STL.Expressions
{
    internal class ArrayAccesExpression : Expression
    {
        private readonly string variable;
        private readonly Expression index;
        internal string NativeVariable { get { return variable; } }
        internal Expression NativeIndex { get { return index; } }

        public ArrayAccesExpression(string variable, Expression index)
        {
            this.variable = variable;
            this.index = index;
        }

        public Value Eval()
        {
            Value var = Variables.Get(variable);
            if (var is ArrayValue array)
            {
                array = var.ToArray();
                //Console.WriteLine("index" + index.Eval().ToInt() + " length" + array.Length());
                return array.GetValue(index.Eval().ToInt());
            }
            else
            {
                //try
                //{
                //array = var as ArrayValue;
                array = var.ToArray();
                return array.GetValue(index.Eval().ToInt());
                //}
                //catch(Exception ex)
                //{
                //    throw ex;
                //}/
            }
        }
    }
}

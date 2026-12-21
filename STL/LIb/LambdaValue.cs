using System.Collections.Generic;
using STL.Parser;
using STL.Statements;

namespace STL.LIb
{
    // A first-class callable. Captured variables share their original lexical
    // frame; arguments and newly created locals belong to each invocation.
    internal sealed class LambdaValue : Value, Function
    {
        private readonly List<string> parameters;
        private readonly Statement body;
        private readonly Dictionary<string, Value>[] captured;
        private readonly string sourceFile;

        internal LambdaValue(List<string> parameters, Statement body,
            Dictionary<string, Value>[] captured, string sourceFile)
        {
            this.parameters = new List<string>(parameters);
            this.body = body;
            this.captured = captured;
            this.sourceFile = sourceFile;
        }

        public Value Execute(Value[] args)
        {
            if (args.Length != parameters.Count)
                throw new StlException(StlErrorKind.Runtime,
                    "Lambda expects " + parameters.Count + " argument(s), received " + args.Length + ".");
            return Variables.RunLambda(captured, sourceFile, () =>
            {
                for (int i = 0; i < args.Length; i++)
                    Variables.BindParameter(parameters[i], args[i]);
                try
                {
                    body.Execute();
                    return new DoubleValue(0);
                }
                catch (ReturnStatement returned) { return returned.GetResult(); }
                catch (BreakStatement)
                {
                    throw new StlException(StlErrorKind.Runtime, "break cannot leave a lambda.");
                }
                catch (ContinueStatement)
                {
                    throw new StlException(StlErrorKind.Runtime, "continue cannot leave a lambda.");
                }
            });
        }

        private static StlException ConversionError()
        {
            return new StlException(StlErrorKind.Runtime, "A lambda is a callable value, not a number, boolean, array or structure.");
        }

        public bool ToBool() { throw ConversionError(); }
        public byte ToByte() { throw ConversionError(); }
        public short ToShort() { throw ConversionError(); }
        public int ToInt() { throw ConversionError(); }
        public long ToLong() { throw ConversionError(); }
        public double ToDouble() { throw ConversionError(); }
        public ArrayValue ToArray() { throw ConversionError(); }
        public StructValue ToStruct() { throw ConversionError(); }
        public override string ToString() { return "<lambda>"; }
    }
}

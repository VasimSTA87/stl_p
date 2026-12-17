using STL.Statements;
using System.Collections.Generic;

namespace STL.LIb
{
    internal class UserDefineFunction : Function
    {
        private List<string> argNames;
        private readonly Statement body;

        public UserDefineFunction(List<string> argNames, Statement body)
        {
            this.argNames = argNames;
            this.body = body;
        }

        public int GetArgsCount()
        {
            return argNames.Count;
        }

        public string GetArgName(int index)
        {
            if (index < 0 || index >= GetArgsCount()) return "";
            return argNames[index];
        }
        internal Statement NumericWorkerBody { get { return body; } }

        internal DoubleValue ExecuteNumericWorker(DoubleValue input)
        {
            var result = Variables.RunNumericWorker(GetArgName(0), input,
                () => Execute(new Value[] { input })) as DoubleValue;
            if (result == null) throw new System.Exception("STL parallel worker must return a number.");
            return result;
        }

        public Value Execute(Value[] args)
        {
            try
            {
                body.Execute();

                return new DoubleValue(0);
            }
            catch (ReturnStatement rt)
            {
                return rt.GetResult();
            }
        }
    }
}

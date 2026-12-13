using STL.LIb;
namespace STL.Expressions
{
    internal class StructureExpression : Expression
    {
        private readonly string structureName;
        private readonly string valueName;

        public StructureExpression(string name, string variable)
        {
            structureName = name;
            valueName = variable;
        }

        public Value Eval()
        {
            return Structures.GetValue(structureName, valueName);
        }
    }
}

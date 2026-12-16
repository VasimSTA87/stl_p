using STL.Parser;
using System;
using System.Collections.Generic;

namespace STL.LIb
{
    internal class Structures
    {
        private static Dictionary<string, Dictionary<string, Value>> structures = new Dictionary<string, Dictionary<string, Value>>();

        public static void Reset()
        {
            structures.Clear();
        }

        public static bool IsExistsStructure(string name)
        {
            return structures.ContainsKey(name);
        }

        public static bool IsExistsValue(string structName, string valueName)
        {
            return structures.ContainsKey(structName) && structures[structName].ContainsKey(valueName);
        }

        public static Value GetValue(string structName, string valueName)
        {
            if (!IsExistsStructure(structName)) throw new Exception("0c80000 >> variable dont exists " + valueName);
            return structures[structName][valueName];
        }

        public static Dictionary<string, Value> GetStructure(string structName)
        {
            AccessControl.EnsureAccessible("structure", structName);
            if (!IsExistsStructure(structName))
                throw new StlException(StlErrorKind.Runtime, "Structure '" + structName + "' does not exist.");
            return structures[structName];
        }

        public static void SetValue(string structName, string valueName, Value value, bool explicitTypeChange = false)
        {
            AccessControl.EnsureAccessible("structure", structName);
            if (IsExistsValue(structName, valueName))
            {
                structures[structName][valueName] = SizedTypes.Assign(structName + "." + valueName,
                    structures[structName][valueName], value, explicitTypeChange);
                return;
            }
            if (!IsExistsStructure(structName))
                throw new StlException(StlErrorKind.Runtime, "Structure '" + structName + "' does not exist.");
            structures[structName].Add(valueName, value);
        }

        public static void SetStructure(string structName, Dictionary<string, Value> values, AccessModifier accessModifier = AccessModifier.Private)
        {
            if (IsExistsStructure(structName))
            {
                AccessControl.EnsureAccessible("structure", structName);
                throw new StlException(StlErrorKind.Runtime, "Structure '" + structName + "' is already defined.");
            }
            AccessControl.Declare("structure", structName, accessModifier);
            structures.Add(structName, values);
        }
    }
}

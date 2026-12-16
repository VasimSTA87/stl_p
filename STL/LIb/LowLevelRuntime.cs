using System;
using System.Collections.Generic;

namespace STL.LIb
{
    internal static class LowLevelRuntime
    {
        private static readonly Dictionary<string, int> registers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "AX", 0 },
            { "BX", 0 },
            { "CX", 0 },
            { "DX", 0 }
        };

        private static readonly Dictionary<int, int> memory = new Dictionary<int, int>();

        public static bool ZeroFlag { get; private set; }
        public static bool GreaterFlag { get; private set; }
        public static bool LessFlag { get; private set; }

        internal static void Reset()
        {
            registers["AX"] = registers["BX"] = registers["CX"] = registers["DX"] = 0;
            memory.Clear();
            ZeroFlag = GreaterFlag = LessFlag = false;
        }

        public static bool IsRegister(string name)
        {
            return !string.IsNullOrEmpty(name) && registers.ContainsKey(name);
        }

        public static int GetRegister(string name)
        {
            if (!IsRegister(name))
                throw new Exception("Unknown register '" + name + "'.");
            return registers[name];
        }

        public static int SetRegister(string name, int value)
        {
            if (!IsRegister(name))
                throw new Exception("Unknown register '" + name + "'.");
            registers[name] = value;
            return value;
        }

        public static int Load(int address)
        {
            int value;
            return memory.TryGetValue(address, out value) ? value : 0;
        }

        public static int Store(int address, int value)
        {
            memory[address] = value;
            return value;
        }

        public static int Pointer(int address)
        {
            return address;
        }

        public static void SetCompareFlags(int left, int right)
        {
            ZeroFlag = left == right;
            GreaterFlag = left > right;
            LessFlag = left < right;
        }
    }
}

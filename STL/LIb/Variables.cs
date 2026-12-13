using System.Collections.Generic;
using System;
using STL.Parser;

namespace STL.LIb
{
    internal enum AccessModifier
    {
        Private,
        Public
    }

    internal static class AccessControl
    {
        private sealed class Member
        {
            public string Owner;
            public AccessModifier Modifier;
        }

        private static readonly Dictionary<string, Member> members = new Dictionary<string, Member>();

        public static string CurrentFile { get; set; } = "<main>";

        public static void Declare(string kind, string name, AccessModifier modifier)
        {
            members[kind + ":" + name] = new Member
            {
                Owner = CurrentFile,
                Modifier = modifier
            };
        }

        public static void EnsureAccessible(string kind, string name)
        {
            Member member;
            if (!members.TryGetValue(kind + ":" + name, out member)) return;
            if (member.Modifier == AccessModifier.Private && !string.Equals(member.Owner, CurrentFile, StringComparison.OrdinalIgnoreCase))
                throw new StlException(StlErrorKind.Access,
                    "Access denied: private " + kind + " '" + name + "' is declared in another STL file.",
                    CurrentFile);
        }
    }

    internal class Variables
    {
        private static Dictionary<string, Value> variables = new Dictionary<string, Value>()
        {
            { "pi", new DoubleValue(Math.PI) },
            { "e", new DoubleValue(Math.E) },
            { "zero", new DoubleValue(0)}
            
        };

        private static readonly Stack<Dictionary<string, Value>> scopes = new Stack<Dictionary<string, Value>>();

        public static void Push()
        {
            scopes.Push(new Dictionary<string, Value>());
        }

        public static void Pop()
        {
            if (scopes.Count == 0)
                throw new StlException(StlErrorKind.Runtime, "Cannot leave a scope because no scope is active.");
            scopes.Pop();
        }

        public static bool IsExists(string name) 
        { 
            if (LowLevelRuntime.IsRegister(name)) return true;
            return FindScope(name) != null;
        }

        public static Value Get(string name) 
        {
            if (LowLevelRuntime.IsRegister(name))
                return new DoubleValue(LowLevelRuntime.GetRegister(name));

            AccessControl.EnsureAccessible("variable", name);
            Dictionary<string, Value> scope = FindScope(name);
            if (scope == null)
                throw new StlException(StlErrorKind.Runtime, "Variable '" + name + "' does not exist.");
            return scope[name];
        }

        public static void Set(string name, Value value) 
        {
            if (LowLevelRuntime.IsRegister(name))
            {
                LowLevelRuntime.SetRegister(name, value.ToInt());
                return;
            }

            Dictionary<string, Value> scope = FindScope(name);
            if (scope != null)
            {
                if (scope == variables)
                    AccessControl.EnsureAccessible("variable", name);
                scope[name] = value;
                return;
            }

            if (scopes.Count > 0)
                scopes.Peek().Add(name, value);
            else
            {
                AccessControl.Declare("variable", name, AccessModifier.Private);
                variables.Add(name, value);
            }
        }

        private static Dictionary<string, Value> FindScope(string name)
        {
            foreach (Dictionary<string, Value> scope in scopes)
                if (scope.ContainsKey(name)) return scope;

            return variables.ContainsKey(name) ? variables : null;
        }

    }
}

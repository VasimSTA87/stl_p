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

        internal static void Reset()
        {
            members.Clear();
            CurrentFile = "<main>";
        }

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

        private static Stack<Dictionary<string, Value>> scopes = new Stack<Dictionary<string, Value>>();

        // Retain lexical frames (not their caller's future frames). The managed
        // runtime keeps them alive even after the defining function returns.
        internal static Dictionary<string, Value>[] CaptureLambdaScopes()
        {
            if (InNumericWorker)
                throw new StlException(StlErrorKind.Runtime, "Lambdas are not supported inside numeric workers.");
            return scopes.ToArray();
        }

        internal static Value RunLambda(Dictionary<string, Value>[] captured,
            string sourceFile, Func<Value> execute)
        {
            if (InNumericWorker)
                throw new StlException(StlErrorKind.Runtime, "Lambdas are not supported inside numeric workers.");
            var previous = scopes;
            string previousFile = AccessControl.CurrentFile;
            var lexical = new Stack<Dictionary<string, Value>>();
            for (int i = captured.Length - 1; i >= 0; i--)
                lexical.Push(captured[i]);
            lexical.Push(new Dictionary<string, Value>());
            scopes = lexical;
            AccessControl.CurrentFile = sourceFile;
            try { return execute(); }
            finally
            {
                scopes = previous;
                AccessControl.CurrentFile = previousFile;
            }
        }

        internal static LambdaValue FindLambda(string name)
        {
            if (InNumericWorker) return null;
            var scope = FindScope(name);
            if (scope == null) return null;
            var lambda = scope[name] as LambdaValue;
            if (lambda != null && scope == variables)
                AccessControl.EnsureAccessible("variable", name);
            return lambda;
        }

        // The interpreter executes parallel workers serially. A worker gets
        // its own numeric locals and cannot see or modify the caller's scope.
        private static Dictionary<string, Value> numericWorker;
        internal static bool InNumericWorker { get { return numericWorker != null; } }

        internal static void Reset()
        {
            scopes.Clear();
            numericWorker = null;
            variables.Clear();
            variables.Add("pi", new DoubleValue(Math.PI));
            variables.Add("e", new DoubleValue(Math.E));
            variables.Add("zero", new DoubleValue(0));
        }

        internal static Value RunNumericWorker(string parameter, DoubleValue input, Func<Value> execute)
        {
            if (InNumericWorker) throw new InvalidOperationException("Nested numeric workers are not supported.");
            var locals = new Dictionary<string, Value>(StringComparer.Ordinal)
            {
                { "pi", new DoubleValue(Math.PI) },
                { "e", new DoubleValue(Math.E) },
                { "zero", new DoubleValue(0) },
                { parameter, input }
            };
            numericWorker = locals;
            try { return execute(); }
            finally { numericWorker = null; }
        }

        // Bind arguments in the new frame, even if the caller has a variable
        // with the same name. In particular, recursion must not overwrite n.
        internal static void BindParameter(string name, Value value)
        {
            if (scopes.Count == 0) throw new InvalidOperationException("No function scope is active.");
            scopes.Peek()[name] = value;
        }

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
            if (InNumericWorker) return numericWorker.ContainsKey(name);
            return FindScope(name) != null;
        }

        public static Value Get(string name) 
        {
            if (InNumericWorker)
            {
                Value local;
                if (!numericWorker.TryGetValue(name, out local))
                    throw new StlException(StlErrorKind.Runtime, "Numeric worker variable '" + name + "' does not exist.");
                return local;
            }

            Dictionary<string, Value> scope = FindScope(name);
            if (scope == null)
                throw new StlException(StlErrorKind.Runtime, "Variable '" + name + "' does not exist.");
            if (scope == variables) AccessControl.EnsureAccessible("variable", name);
            return scope[name];
        }

        public static void Set(string name, Value value, bool explicitTypeChange = false,
            AccessModifier accessModifier = AccessModifier.Private)
        {
            if (InNumericWorker)
            {
                if (!(value is DoubleValue))
                    throw new StlException(StlErrorKind.Runtime, "Numeric workers require numeric local variables.");
                numericWorker[name] = value;
                return;
            }

            Dictionary<string, Value> scope = FindScope(name);
            if (scope != null)
            {
                if (scope == variables)
                    AccessControl.EnsureAccessible("variable", name);
                scope[name] = SizedTypes.Assign(name, scope[name], value, explicitTypeChange);
                return;
            }

            if (scopes.Count > 0)
                scopes.Peek().Add(name, value);
            else
            {
                AccessControl.Declare("variable", name, accessModifier);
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

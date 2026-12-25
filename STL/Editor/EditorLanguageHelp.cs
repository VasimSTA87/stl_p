using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace STL.Editor
{
    internal sealed class EditorSignature
    {
        internal readonly string Name, Parameters, Description;
        internal readonly string[] Arguments;
        internal string Text { get { return Name + "(" + Parameters + ")\n" + Description; } }
        internal EditorSignature(string name, string parameters, string description)
        {
            Name = name; Parameters = parameters; Description = description;
            Arguments = parameters.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }
        internal string ParameterNote(int argument)
        {
            if (argument < 0 || argument >= Arguments.Length) return "";
            string parameter = Arguments[argument].Trim('[', ']');
            string note;
            switch (parameter)
            {
                case "address": case "base": note = "Адреса пам'яті."; break;
                case "array": note = "Масив даних."; break;
                case "index": note = "Індекс, починаючи з нуля."; break;
                case "angle": note = "Кут у радіанах."; break;
                case "socket": note = "Ідентифікатор сокета."; break;
                case "session": note = "Ідентифікатор сесії або запиту."; break;
                case "handle": case "h": case "token": note = "Ідентифікатор ресурсу."; break;
                case "op": note = "Ідентифікатор асинхронної операції."; break;
                case "buffer": case "output": note = "Адреса буфера."; break;
                case "offset": case "srcOffset": case "dstOffset": note = "Зсув від початку."; break;
                case "size": note = "Розмір у байтах."; break;
                case "capacity": note = "Місткість буфера або кількість записів."; break;
                case "ms": case "milliseconds": case "timeoutMs": note = "Час у мілісекундах."; break;
                case "host": note = "Ім'я вузла або IP-адреса."; break;
                case "port": note = "Номер мережевого порту."; break;
                case "path": note = "Шлях до файла або ресурсу."; break;
                case "enabled": note = "0 — вимкнути, 1 — увімкнути."; break;
                case "mask": note = "Бітова маска."; break;
                case "expected": note = "Очікуване попереднє значення."; break;
                case "replacement": note = "Нове значення."; break;
                case "worker": note = "Ім'я робочої функції."; break;
                case "callback": note = "Функція зворотного виклику."; break;
                case "initial": note = Name == "reduce" ? "Початковий акумулятор." : "Початкове значення."; break;
                case "expression": note = "Константний вираз."; break;
                case "target": note = Name == "encode" ? "Назва або ID кодування." : ""; break;
                case "returnType": note = "Тип результату зовнішньої функції."; break;
                case "argTypes": note = "Типи параметрів зовнішньої функції."; break;
                case "dll": note = "Назва DLL."; break;
                case "export": note = "Назва експортованої функції."; break;
                case "alias": note = "Ім'я функції у STL."; break;
                default: return "";
            }
            return note.Length == 0 ? "" : "\n" + parameter + " — " + note;
        }

        internal void Highlight(int argument, out int start, out int end)
        {
            start = end = 0;
            if (argument < 0 || Arguments.Length == 0) return;
            int variadic = Array.IndexOf(Arguments, "...");
            if (variadic >= 0 && argument >= variadic - 1)
                argument = Math.Max(0, variadic - 1);
            if (argument >= Arguments.Length) return;
            start = Name.Length + 1;
            for (int i = 0; i < argument; i++) start += Arguments[i].Length + 1;
            end = start + Arguments[argument].Length;
        }
    }

    // Contextual words should not recolor ordinary variables outside their syntax.
    internal sealed class EditorLexicalContext
    {
        internal static readonly HashSet<string> MachineWords = new HashSet<string>(
            ("cmp neg not inc dec bswap rol ror sar adc sbb spill restore label " +
             "jmp je jz jne jnz jb jc jae jnc ja jbe jl jle jg jge jo jno js jns " +
             "zf cf sf of paddb paddw paddd paddq psubb psubw psubd psubq unpackq highq").Split(' '), StringComparer.Ordinal);
        internal static readonly HashSet<string> ImportWords = new HashSet<string>(new[] { "stl", "dll", "cs" }, StringComparer.Ordinal);
        private int machineDepth, argumentDepth, importRemaining;
        private bool pendingMachine;
        internal bool InMachine { get { return machineDepth > 0; } }
        internal bool InImport { get { return importRemaining > 0; } }

        internal bool Read(Match token)
        {
            if (token.Groups["comment"].Success) return false;
            string text = token.Value;
            bool keyword = token.Groups["word"].Success &&
                ((InMachine && MachineWords.Contains(text)) || (InImport && ImportWords.Contains(text)));
            if (InImport) importRemaining--;
            if (InMachine)
            {
                if (text == "{") machineDepth++;
                else if (text == "}") machineDepth--;
                return keyword;
            }
            if (pendingMachine)
            {
                if (text == "(") { argumentDepth++; return keyword; }
                if (text == ")" && argumentDepth > 0) { argumentDepth--; return keyword; }
                if (argumentDepth > 0) return keyword;
                pendingMachine = false;
                if (text == "{") { machineDepth = 1; return keyword; }
            }
            if (text == "asm64") pendingMachine = true;
            else if (text == "import") importRemaining = 2;
            return keyword;
        }
    }

    // Index only editor text: do not evaluate expressions, load DLLs or run user code.
    internal sealed class EditorLanguageHelp
    {
        internal const int MaxSourceLength = 200000;
        internal const string ExtraKeywords = "asm64 comptime extern";
        internal const string ExtraTypes = "ascii utf8 utf16 utf16le utf32 utf32le cp1251 cp1252 koi8u";
        private static readonly HashSet<string> Prefixes = Words(
            "uint1 int8 uint8 int16 uint16 int32 uint32 int64 uint64 float8 ufloat8 float16 ufloat16 float32 ufloat32 float64 ufloat64 " + ExtraTypes);
        private static readonly HashSet<string> NonCalls = Words(
            "write writeln if else while for foreach do break continue function return import struct enum public private null true false");
        private static readonly HashSet<string> BinaryOps = Words(
            "+ - * / = += -= *= /= == != < > <= >= & | ^ << >> && || &= |= ^= <<= >>=");
        private static HashSet<string> Words(string s) { return new HashSet<string>(s.Split(' '), StringComparer.Ordinal); }

        private readonly List<Match> allTokens, tokens;
        private readonly Dictionary<string, EditorSignature> declared = new Dictionary<string, EditorSignature>(StringComparer.Ordinal);
        private readonly string source;

        internal EditorLanguageHelp(string source, Regex lexer)
        {
            this.source = source;
            allTokens = lexer.Matches(source).Cast<Match>().ToList();
            tokens = allTokens.Where(x => !x.Groups["comment"].Success).ToList();
            for (int i = 0; i + 2 < tokens.Count; i++)
            {
                if (tokens[i].Value != "function" || !Word(tokens[i + 1]) || tokens[i + 2].Value != "(") continue;
                var args = new List<string>();
                int j = i + 3;
                while (j < tokens.Count && Word(tokens[j]))
                {
                    args.Add(tokens[j].Value);
                    j++;
                }
                if (j < tokens.Count && tokens[j].Value == ")")
                {
                    string name = tokens[i + 1].Value;
                    declared[name] = new EditorSignature(name, string.Join(" ", args), "Функція поточного файла.");
                }
            }
        }

        internal IEnumerable<string> SourceWords { get { return tokens.Where(Word).Select(x => x.Value); } }
        internal IEnumerable<string> ContextualWords(int position)
        {
            var context = new EditorLexicalContext();
            foreach (Match token in tokens)
            {
                if (token.Index >= position) break;
                context.Read(token);
            }
            if (context.InMachine) return EditorLexicalContext.MachineWords;
            if (context.InImport) return EditorLexicalContext.ImportWords;
            return Enumerable.Empty<string>();
        }
        private static bool Word(Match m) { return m.Groups["word"].Success; }
        private static int End(Match m) { return m.Index + m.Length; }
        private static int AtOrBefore(List<Match> list, int position)
        {
            int lo = 0, hi = list.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (list[mid].Index <= position) lo = mid + 1; else hi = mid;
            }
            return lo - 1;
        }
        internal bool IsLiteralOrComment(int caret)
        {
            int i = AtOrBefore(allTokens, caret - 1);
            if (i < 0) return false;
            Match m = allTokens[i];
            if (caret <= m.Index || caret > End(m)) return false;
            if (m.Groups["comment"].Success)
            {
                if (m.Value.StartsWith("//", StringComparison.Ordinal)) return true;
                return caret < End(m) || !m.Value.EndsWith("*/", StringComparison.Ordinal);
            }
            if (!m.Groups["str"].Success) return false;
            if (caret < End(m)) return true;
            // A single quote or an escaped final quote is not a closing delimiter.
            if (m.Length < 2 || m.Value[m.Length - 1] != '"') return true;
            int escapes = 0;
            for (int k = m.Length - 2; k >= 0 && m.Value[k] == '\\'; k--) escapes++;
            return (escapes & 1) != 0;
        }

        internal EditorSignature Lookup(string name)
        {
            EditorSignature result;
            if (declared.TryGetValue(name, out result)) return result;
            return EditorBuiltinCatalog.Entries.TryGetValue(name, out result) ? result : null;
        }
        internal EditorSignature Hover(int position, out int anchor)
        {
            anchor = position;
            int i = AtOrBefore(allTokens, position);
            if (i < 0 || !Word(allTokens[i]) || position >= End(allTokens[i])) return null;
            anchor = allTokens[i].Index;
            return Lookup(allTokens[i].Value);
        }

        private static bool Opening(string text) { return text == "(" || text == "[" || text == "{"; }
        private static bool Closing(string text) { return text == ")" || text == "]" || text == "}"; }
        private static string Opener(string text) { return text == ")" ? "(" : text == "]" ? "[" : "{"; }
        internal EditorSignature CallAt(int caret, out int anchor, out int argument)
        {
            anchor = caret; argument = -1;
            if (caret < 0 || caret > source.Length) return null;
            int containing = AtOrBefore(allTokens, caret - 1);
            // Do not offer tips in comments. Quoted arguments, however, keep the
            // surrounding call visible while the user types the string.
            if (containing >= 0 && allTokens[containing].Groups["comment"].Success && IsLiteralOrComment(caret))
                return null;
            int last = AtOrBefore(tokens, caret - 1);
            var closes = new Stack<string>();
            // Bound backwards work on incomplete (possibly malformed) code.
            for (int i = last; i >= 0 && last - i < 4096; i--)
            {
                string t = tokens[i].Value;
                if (Closing(t)) { closes.Push(Opener(t)); continue; }
                if (!Opening(t)) continue;
                if (closes.Count > 0)
                {
                    if (closes.Pop() != t) return null;
                    continue;
                }
                if (t != "(" || i == 0 || !Word(tokens[i - 1])) continue;
                string name = tokens[i - 1].Value;
                if (NonCalls.Contains(name) || Prefixes.Contains(name) || (i > 1 && tokens[i - 2].Value == "function")) continue;
                EditorSignature sig = Lookup(name);
                if (sig == null) continue;
                anchor = tokens[i].Index;
                argument = ArgumentAt(i + 1, last, caret);
                return sig;
            }
            return null;
        }

        // STL separates adjacent expressions with whitespace, not required commas.
        // This tolerant lexical estimate handles nested expressions, typed values,
        // indexing, lambda arrows and infix operators while code is incomplete.
        private int ArgumentAt(int first, int last, int caret)
        {
            int argument = 0, depth = 0, ternary = 0;
            bool hasValue = false, expectsOperand = true, lastWasWord = false;
            for (int i = first; i <= last; i++)
            {
                Match token = tokens[i];
                string t = token.Value;
                if (depth > 0)
                {
                    if (Opening(t)) depth++;
                    else if (Closing(t) && --depth == 0)
                    {
                        hasValue = true; expectsOperand = false; lastWasWord = false;
                    }
                    continue;
                }
                if (Closing(t)) break;
                if (t == ",")
                {
                    argument++; hasValue = false; expectsOperand = true; lastWasWord = false; continue;
                }
                if (t == "?" || (t == ":" && ternary > 0))
                {
                    ternary += t == "?" ? 1 : -1;
                    expectsOperand = true; lastWasWord = false; continue;
                }
                if (BinaryOps.Contains(t) || t == "=>" || t == "." || t == "`" || t == "++" || t == "--")
                {
                    expectsOperand = t != "++" && t != "--"; lastWasWord = false; continue;
                }
                bool suffix = Opening(t) && lastWasWord && !expectsOperand && (t == "(" || t == "[");
                if (hasValue && !expectsOperand && !suffix)
                {
                    argument++; hasValue = false;
                }
                if (Opening(t)) { depth++; expectsOperand = true; lastWasWord = false; }
                else if (Prefixes.Contains(t) || t == "!" || t == "~")
                {
                    expectsOperand = true; lastWasWord = false;
                }
                else
                {
                    hasValue = true; expectsOperand = false; lastWasWord = Word(token);
                }

            }
            if (depth == 0 && hasValue && !expectsOperand && last >= first && caret > End(tokens[last]))
                argument++;
            return argument;
        }
    }
}

using System;
using System.Globalization;
using STL.LIb;

namespace STL.Expressions
{
    // Prefix conversion for numeric values. A numeric prefix or a quoted
    // string literal at the root of an assignment authorizes retyping.
    internal sealed class ExplicitTypeExpression : Expression
    {
        internal string TypeName { get; private set; }
        private readonly Expression operand;
        private readonly string literal;
        private readonly bool hexadecimal;
        private readonly bool negative;
        private readonly SizedNumber folded;

        internal ExplicitTypeExpression(SizedNumber value)
        {
            TypeName = value.Kind;
            folded = value;
        }

        internal bool NativeHasLiteral { get { return folded != null || literal != null; } }
        internal Expression NativeOperand { get { return operand; } }

        internal ExplicitTypeExpression(string typeName, Expression operand)
        {
            TypeName = typeName;
            this.operand = operand;
        }

        internal ExplicitTypeExpression(string typeName, string literal, bool hexadecimal, bool negative)
        {
            TypeName = typeName;
            this.literal = literal;
            this.hexadecimal = hexadecimal;
            this.negative = negative;
        }

        public Value Eval()
        {
            if (folded != null) return folded;
            if (literal != null) return SizedTypes.FromLiteral(TypeName, literal, hexadecimal, negative);
            return SizedTypes.ConvertValue(TypeName, operand.Eval(), true);
        }
    }
}

namespace STL.LIb
{
    // Decimal stores every signed/unsigned 64-bit integer exactly. This is
    // an interpreter representation, not a promise of packed storage.
    internal sealed class SizedNumber : Value
    {
        internal readonly string Kind;
        internal readonly decimal Integer;
        internal readonly double Real;
        internal bool IsInteger { get { return SizedTypes.IsInteger(Kind); } }

        internal SizedNumber(string kind, decimal integer)
        {
            Kind = kind;
            Integer = integer;
        }
        internal SizedNumber(string kind, double real)
        {
            Kind = kind;
            Real = real;
        }
        internal double AsReal() { return IsInteger ? (double)Integer : Real; }
        public double ToDouble()
        {
            double value = AsReal();
            if (IsInteger && (!SizedTypes.IsExactDoubleInteger(value) || SizedTypes.DoubleInteger(value) != Integer))
                throw SizedTypes.Error("Cannot pass " + Kind + " to a binary64 operation without losing precision. Use an explicit float conversion.");
            return value;
        }
        private decimal IntegralPart()
        {
            return IsInteger ? Integer : checked((decimal)Math.Truncate(Real));
        }
        public byte ToByte() { return checked((byte)IntegralPart()); }
        public short ToShort() { return checked((short)IntegralPart()); }
        public int ToInt() { return checked((int)IntegralPart()); }
        public long ToLong() { return checked((long)IntegralPart()); }
        public bool ToBool()
        {
            if (IsInteger ? Integer == 0 : Real == 0) return false;
            if (IsInteger ? Integer == 1 : Real == 1) return true;
            throw SizedTypes.Error("Logical value of " + Kind + " must be 0 or 1.");
        }
        public override string ToString()
        {
            if (IsInteger) return Integer.ToString("0", CultureInfo.InvariantCulture);
            return Kind.EndsWith("32", StringComparison.Ordinal)
                ? ((float)Real).ToString("R", CultureInfo.InvariantCulture)
                : Real.ToString("R", CultureInfo.InvariantCulture);
        }
        public ArrayValue ToArray() { return new ArrayValue(ToString()); }
        public StructValue ToStruct() { throw SizedTypes.Error("A number is not a structure."); }
    }

    internal static class SizedTypes
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        internal static Exception Error(string message)
        {
            return new STL.Parser.StlException(STL.Parser.StlErrorKind.Runtime, "Type error: " + message);
        }
        internal static bool IsInteger(string kind)
        {
            return kind == "uint1" || kind == "int8" || kind == "uint8" ||
                kind == "int16" || kind == "uint16" || kind == "int32" || kind == "uint32" ||
                kind == "int64" || kind == "uint64";
        }
        internal static bool IsTypeName(string kind)
        {
            return IsInteger(kind) || kind == "float8" || kind == "float16" ||
                kind == "float32" || kind == "float64" || kind == "ufloat8" || kind == "ufloat16" ||
                kind == "ufloat32" || kind == "ufloat64";
        }
        private static bool IsUnsigned(string kind) { return kind.StartsWith("u", StringComparison.Ordinal); }
        private static int Bits(string kind)
        {
            int i = 0;
            while (i < kind.Length && !char.IsDigit(kind[i])) i++;
            return int.Parse(kind.Substring(i), Invariant);
        }
        internal static int ByteWidth(string kind)
        {
            return (Bits(kind) + 7) / 8;
        }

        private static decimal Pow2(int bits)
        {
            decimal result = 1;
            for (int i = 0; i < bits; i++) result *= 2;
            return result;
        }
        private static SizedNumber IntegerValue(string kind, decimal value)
        {
            int bits = Bits(kind);
            decimal min = IsUnsigned(kind) ? 0 : -Pow2(bits - 1);
            decimal max = IsUnsigned(kind) ? Pow2(bits) - 1 : Pow2(bits - 1) - 1;
            if (value != decimal.Truncate(value) || value < min || value > max)
                throw Error(value.ToString(Invariant) + " is not representable as " + kind +
                    " [" + min.ToString(Invariant) + ", " + max.ToString(Invariant) + "].");
            return new SizedNumber(kind, value);
        }
        private static SizedNumber FloatValue(string kind, double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || (IsUnsigned(kind) && value < 0))
                throw Error("Value is not representable as " + kind + ".");
            int bits = Bits(kind);
            if (bits == 32) value = (float)value;
            else if (bits == 8 || bits == 16) value = RoundSmallFloat(value, bits);
            if (double.IsInfinity(value) || (bits == 8 && Math.Abs(value) > 240.0) ||
                (bits == 16 && Math.Abs(value) > 65504.0)) throw Error("Overflow in " + kind + ".");
            return new SizedNumber(kind, value);
        }
        // E4M3 (exponent 15 reserved) and IEEE binary16; nearest, ties to even.
        private static double RoundSmallFloat(double value, int bits)
        {
            ulong raw = unchecked((ulong)BitConverter.DoubleToInt64Bits(value));
            ulong sign = raw & (1UL << 63);
            ulong magnitude = raw & ~(1UL << 63);
            double abs = Math.Abs(value);
            double minNormal = bits == 8 ? 1.0 / 64.0 : 1.0 / 16384.0;
            double quantum = bits == 8 ? 1.0 / 512.0 : 1.0 / 16777216.0;
            if (abs < minNormal)
                magnitude = unchecked((ulong)BitConverter.DoubleToInt64Bits(Math.Round(abs / quantum, MidpointRounding.ToEven) * quantum));
            else
            {
                // No intermediate binary32 rounding: reduce the binary64 mantissa directly.
                if (abs > (bits == 8 ? 256.0 : 65536.0)) return value;
                int shift = bits == 8 ? 49 : 42;
                ulong mask = (1UL << shift) - 1;
                magnitude = (magnitude + (mask >> 1) + ((magnitude >> shift) & 1UL)) & ~mask;
            }
            return BitConverter.Int64BitsToDouble(unchecked((long)(magnitude | sign)));
        }
        internal static bool IsExactDoubleInteger(double d)
        {
            return !double.IsNaN(d) && !double.IsInfinity(d) && d == Math.Truncate(d) &&
                d >= -9223372036854775808.0 && d < 18446744073709551616.0;
        }
        internal static decimal DoubleInteger(double d)
        {
            if (!IsExactDoubleInteger(d)) throw Error("Number is not an integral value in the supported 64-bit range.");
            return d < 0 ? (decimal)checked((long)d) : (decimal)checked((ulong)d);
        }
        internal static Value FromLiteral(string kind, string text, bool hex, bool negative)
        {
            try
            {
                string signed = negative ? "-" + text : text;
                if (hex)
                {
                    decimal n = Convert.ToUInt64(text, 16);
                    if (negative) n = -n;
                    if (IsInteger(kind)) return IntegerValue(kind, n);
                    return FloatValue(kind, (double)n);
                }
                if (IsInteger(kind)) return IntegerValue(kind, decimal.Parse(signed, NumberStyles.Float, Invariant));
                return FloatValue(kind, double.Parse(signed, NumberStyles.Float, Invariant));
            }
            catch (OverflowException) { throw Error("Literal is out of range for " + kind + "."); }
            catch (FormatException) { throw Error("Invalid numeric literal for " + kind + "."); }
        }
        internal static Value ConvertValue(string kind, Value value, bool explicitConversion)
        {
            if (!(value is SizedNumber) && !(value is DoubleValue) && !(explicitConversion && value is StringValue))
                throw Error("Expected a number for " + kind + ".");
            try
            {
                var number = value as SizedNumber;
                if (IsInteger(kind))
                {
                    decimal n;
                    if (number != null && number.IsInteger) n = number.Integer;
                    else if (value is StringValue)
                    {
                        n = decimal.Parse(value.ToString(), NumberStyles.Float, Invariant);
                        if (explicitConversion) n = decimal.Truncate(n);
                    }
                    else
                    {
                        double d = number == null ? value.ToDouble() : number.Real;
                        if (explicitConversion) d = Math.Truncate(d);
                        n = DoubleInteger(d);
                    }
                    return IntegerValue(kind, n);
                }
                return FloatValue(kind, number != null && explicitConversion ? number.AsReal() : value.ToDouble());
            }
            catch (OverflowException) { throw Error("Value is out of range for " + kind + "."); }
            catch (FormatException) { throw Error("Invalid numeric conversion to " + kind + "."); }
        }
        // An explicitly typed value fixes the destination type until an
        // explicit prefix appears at the root of a later assignment.
        internal static bool AllowsTypeChange(STL.Expressions.Expression expression)
        {
            var literal = expression as STL.Expressions.ValueExpression;
            var call = expression as STL.Expressions.FunctionalExpression;
            return expression is STL.Expressions.ExplicitTypeExpression ||
                (literal != null && literal.NativeValue is StringValue) ||
                (call != null && (call.NativeName == "$textView" || call.NativeName == "$textEncode" || call.NativeName == "encode" || call.NativeName == "textBytes" ||
                    (call.NativeName == STL.Expressions.FunctionalExpression.ArrayLiteral &&
                     call.LiteralRank > 0)));
        }
        internal static Value Assign(string name, Value previous, Value next, bool explicitChange)
        {
            if (explicitChange) return next;
            if (previous is StringValue)
            {
                if (!(next is StringValue)) throw Error("Variable or field '" + name + "' has string type. Use an explicit numeric prefix to change it.");
                return next;
            }
            var typed = previous as SizedNumber;
            string kind = typed != null ? typed.Kind : null;
            if (kind == null) return next;
            try { return ConvertValue(kind, next, false); }
            catch (Exception e) when (e is STL.Parser.StlException || e is OverflowException)
            {
                throw Error("Variable '" + name + "' has type " + kind + ". " + e.Message +
                    " Use an explicit type prefix to change its type.");
            }
        }
        internal static Value Boolean(bool value)
        {
            // Native numeric worker AST is deliberately restricted to legacy doubles.
            return Variables.InNumericWorker ? (Value)new DoubleValue(value) : IntegerValue("uint1", value ? 1m : 0m);
        }
        private static bool TryInteger(Value value, out decimal n, out string kind)
        {
            var sized = value as SizedNumber;
            if (sized != null && sized.IsInteger) { n = sized.Integer; kind = sized.Kind; return true; }
            if (value is DoubleValue && IsExactDoubleInteger(value.ToDouble()))
            {
                n = DoubleInteger(value.ToDouble());
                kind = n > long.MaxValue ? "uint64" : "int64";
                return true;
            }
            n = 0; kind = null; return false;
        }
        private static string PromoteInteger(string a, string b)
        {
            int ab = Bits(a), bb = Bits(b);
            bool au = IsUnsigned(a), bu = IsUnsigned(b);
            if (au == bu) return (au ? "uint" : "int") + Math.Max(ab, bb);
            int signed = au ? bb : ab, unsigned = au ? ab : bb;
            if (signed > unsigned) return "int" + signed;
            if (unsigned == 64) return "uint64";
            return "int" + (unsigned < 8 ? 8 : unsigned * 2);
        }
        private static bool IsNumber(Value v) { return v is SizedNumber || v is DoubleValue; }
        internal static Value PointerAlign(Value address, Value alignment, bool up)
        {
            decimal addressValue, alignmentValue; string ignored;
            if (!TryInteger(address, out addressValue, out ignored) ||
                !TryInteger(alignment, out alignmentValue, out ignored))
                throw Error("Pointer alignment requires integral operands.");
            IntegerValue("uint64", addressValue);
            IntegerValue("uint64", alignmentValue);
            ulong value = (ulong)addressValue, align = (ulong)alignmentValue;
            if (align == 0 || (align & (align - 1)) != 0)
                throw Error("Alignment must be a nonzero power of two.");
            ulong mask = align - 1;
            if (up)
            {
                if (value > ulong.MaxValue - mask) throw Error("Pointer alignment overflow.");
                value += mask;
            }
            return IntegerValue("uint64", (decimal)(value & ~mask));
        }

        internal static bool IsBitwise(string op)
        {
            return op == "&" || op == "|" || op == "^" || op == "<<" || op == ">>";
        }

        private static ulong RawBits(decimal n)
        {
            return n < 0 ? unchecked((ulong)(long)n) : (ulong)n;
        }

        private static Value FromBits(string kind, ulong raw)
        {
            int width = Bits(kind);
            if (width < 64) raw &= (1UL << width) - 1;
            decimal n = raw;
            if (!IsUnsigned(kind) && (raw & (1UL << (width - 1))) != 0)
                n -= Pow2(width);
            return IntegerValue(kind, n);
        }

        // Keep the historical int32 behavior only when neither operand is typed.
        internal static Value Bitwise(string op, Value left, Value right)
        {
            if (!(left is SizedNumber) && !(right is SizedNumber))
            {
                int a = left.ToInt(), b = right.ToInt();
                switch (op)
                {
                    case "&": return new DoubleValue(a & b);
                    case "|": return new DoubleValue(a | b);
                    case "^": return new DoubleValue(a ^ b);
                    case "<<": return new DoubleValue(a << b);
                    case ">>": return new DoubleValue(a >> b);
                    default: throw Error("Unknown bitwise operator.");
                }
            }

            decimal x, y; string xKind, yKind;
            if (!TryInteger(left, out x, out xKind) || !TryInteger(right, out y, out yKind))
                throw Error("Bitwise operations require integral operands.");
            // Native treats an untyped operand as signed int64 in typed expressions.
            if (left is DoubleValue) xKind = "int64";
            if (right is DoubleValue) yKind = "int64";

            if (op == "<<" || op == ">>")
            {
                IntegerValue(xKind, x);
                int width = Bits(xKind);
                if (y < 0 || y >= width) throw Error("Shift count outside operand width.");
                int count = (int)y;
                ulong raw = RawBits(x);
                if (op == "<<") return FromBits(xKind, raw << count);
                return FromBits(xKind, IsUnsigned(xKind) ? raw >> count :
                    unchecked((ulong)((long)raw >> count)));
            }

            if ((xKind == "uint64" && !IsUnsigned(yKind)) ||
                (yKind == "uint64" && !IsUnsigned(xKind)))
                throw Error("Mixing uint64 with signed integers requires an explicit conversion.");
            string kind = PromoteInteger(xKind, yKind);
            IntegerValue(kind, x); IntegerValue(kind, y);
            ulong aBits = RawBits(x), bBits = RawBits(y);
            switch (op)
            {
                case "&": return FromBits(kind, aBits & bBits);
                case "|": return FromBits(kind, aBits | bBits);
                case "^": return FromBits(kind, aBits ^ bBits);
                default: throw Error("Unknown bitwise operator.");
            }
        }

        internal static Value BitwiseNot(Value value)
        {
            var number = value as SizedNumber;
            if (number == null) return new DoubleValue(~value.ToInt());
            if (!number.IsInteger) throw Error("Bitwise operations require integers.");
            return FromBits(number.Kind, ~RawBits(number.Integer));
        }

        internal static bool TryArithmetic(string op, Value left, Value right, out Value result)
        {
            result = null;
            if (!(left is SizedNumber) && !(right is SizedNumber)) return false;
            if (!IsNumber(left) || !IsNumber(right)) throw Error("Arithmetic requires numeric operands.");
            decimal a, b; string ak, bk;
            if (TryInteger(left, out a, out ak) && TryInteger(right, out b, out bk))
            {
                string kind = PromoteInteger(ak, bk);
                try
                {
                    decimal n;
                    switch (op)
                    {
                        case "+": n = a + b; break;
                        case "-": n = a - b; break;
                        case "*": n = a * b; break;
                        case "/":
                            if (b == 0) throw Error("Division by zero.");
                            n = (a - a % b) / b; break;
                        default: throw Error("Unknown typed arithmetic operator " + op + ".");
                    }
                    result = IntegerValue(kind, n);
                    return true;
                }
                catch (OverflowException) { throw Error("Arithmetic overflow in " + kind + "."); }
            }
            double x = left.ToDouble(), y = right.ToDouble(), r;
            var lt = left as SizedNumber; var rt = right as SizedNumber;
            bool wide = (lt == null || (!lt.IsInteger && Bits(lt.Kind) == 64)) ||
                (rt == null || (!rt.IsInteger && Bits(rt.Kind) == 64));
            string floatKind = wide ? "float64" : "float32";
            switch (op)
            {
                case "+": r = x + y; break;
                case "-": r = x - y; break;
                case "*": r = x * y; break;
                case "/": r = x / y; break;
                default: throw Error("Invalid floating-point operation '" + op + "'.");
            }
            result = FloatValue(floatKind, r);
            return true;
        }
        internal static Value Negate(SizedNumber value)
        {
            return value.IsInteger ? (Value)IntegerValue(value.Kind, -value.Integer) : FloatValue(value.Kind, -value.Real);
        }
        internal static bool TryCompare(string op, Value left, Value right, out Value result)
        {
            result = null;
            if (!(left is SizedNumber) && !(right is SizedNumber)) return false;
            if (op == "And" || op == "Or")
            {
                bool l = left.ToBool(), r = right.ToBool();
                result = Boolean(op == "And" ? l && r : l || r); return true;
            }
            if (!IsNumber(left) || !IsNumber(right)) throw Error("Numeric comparison requires numeric operands.");
            decimal a, b; string ak, bk;
            int comparison;
            if (TryInteger(left, out a, out ak) && TryInteger(right, out b, out bk)) comparison = a.CompareTo(b);
            else
            {
                double l = left.ToDouble(), r = right.ToDouble();
                if (double.IsNaN(l) || double.IsNaN(r)) { result = Boolean(op == "NotEquals"); return true; }
                comparison = l.CompareTo(r);
            }
            bool truth;
            switch (op)
            {
                case "Equals": truth = comparison == 0; break;
                case "NotEquals": truth = comparison != 0; break;
                case "LT": truth = comparison < 0; break;
                case "LTEQ": truth = comparison <= 0; break;
                case "GT": truth = comparison > 0; break;
                case "GTEQ": truth = comparison >= 0; break;
                default: throw Error("Invalid numeric comparison '" + op + "'.");
            }
            result = Boolean(truth); return true;
        }
    }
}

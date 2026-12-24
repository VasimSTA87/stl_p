using System;
using System.Globalization;
using System.Text;
using STL.Compiler.Native;

namespace STL.LIb
{
    // A text value is a mutable, compact uint8 array with an encoding tag.
    // StringValue is kept as an internal semantic adapter for existing APIs.
    internal sealed class StringValue : ArrayValue
    {
        private readonly byte[] bytes;
        internal byte EncodingId { get; private set; }
        internal byte[] Bytes { get { return (byte[])bytes.Clone(); } }

        public StringValue(string value) : this(value, 2) { }
        public StringValue(char value) : this(value.ToString()) { }
        internal StringValue(string value, byte encoding) : this(TextEncoding.Encode(value ?? "", encoding), encoding) { }
        internal StringValue(byte[] value, byte encoding) : base(0, "uint8", 1)
        {
            TextEncoding.CheckId(encoding);
            bytes = (byte[])value.Clone();
            EncodingId = encoding;
        }
        public override int Length() { return bytes.Length; }
        public override Value GetValue(int index) { return new SizedNumber("uint8", (decimal)bytes[index]); }
        public override void Set(int index, Value value)
        {
            bytes[index] = (byte)((SizedNumber)SizedTypes.ConvertValue("uint8", value, false)).Integer;
        }
        public override Value[] ToValues()
        {
            var values = new Value[bytes.Length];
            for (int i = 0; i < values.Length; i++) values[i] = GetValue(i);
            return values;
        }
        public override ArrayValue Append(Value value)
        { throw SizedTypes.Error("Text byte arrays have fixed length; construct a replacement array."); }
        public override string ToString() { return TextEncoding.Decode(bytes, EncodingId); }
        public override bool ToBool() { return bool.Parse(ToString()); }
        public override byte ToByte() { return byte.Parse(ToString(), CultureInfo.InvariantCulture); }
        public override short ToShort() { return short.Parse(ToString(), CultureInfo.InvariantCulture); }
        public override int ToInt() { return int.Parse(ToString(), CultureInfo.InvariantCulture); }
        public override long ToLong() { return long.Parse(ToString(), CultureInfo.InvariantCulture); }
        public override double ToDouble() { return double.Parse(ToString(), NumberStyles.Float, CultureInfo.InvariantCulture); }
    }

    internal static class TextEncoding
    {
        internal static byte Id(string name)
        {
            switch (name)
            {
                case "ascii": return 1;
                case "utf8": return 2;
                case "utf16": case "utf16le": return 3;
                case "utf32": case "utf32le": return 4;
                case "cp1251": return 5;
                case "cp1252": return 6;
                case "koi8u": return 7;
                default: return 0;
            }
        }
        internal static void CheckId(byte id)
        {
            if (id < 1 || id > 7) throw SizedTypes.Error("Unknown text encoding ID.");
        }
        private static Encoding Unicode(byte id)
        {
            switch (id)
            {
                case 1: return Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                case 2: return new UTF8Encoding(false, true);
                case 3: return new UnicodeEncoding(false, false, true);
                case 4: return new UTF32Encoding(false, false, true);
                default: return null;
            }
        }
        private static uint Table(byte id, int index)
        { return BitConverter.ToUInt32(TextCodecBlob.Tables, ((id - 5) * 256 + index) * 4); }
        internal static byte[] Encode(string text, byte id)
        {
            CheckId(id);
            var unicode = Unicode(id);
            if (unicode != null) return unicode.GetBytes(text);
            var result = new byte[text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                int j;
                for (j = 0; j < 256 && Table(id, j) != text[i]; j++) { }
                if (j == 256) throw SizedTypes.Error("Character cannot be represented in the requested encoding.");
                result[i] = (byte)j;
            }
            return result;
        }
        internal static string Decode(byte[] bytes, byte id)
        {
            CheckId(id);
            var unicode = Unicode(id);
            if (unicode != null) return unicode.GetString(bytes);
            var result = new char[bytes.Length];
            for (int i = 0; i < bytes.Length; i++)
            {
                uint c = Table(id, bytes[i]);
                if (c == uint.MaxValue) throw SizedTypes.Error("Invalid byte for the requested encoding.");
                result[i] = (char)c;
            }
            return new string(result);
        }
        internal static byte[] ReadBytes(Value value)
        {
            var text = value as StringValue;
            if (text != null) return text.Bytes;
            var scalar = value as SizedNumber;
            if (scalar != null && scalar.Kind == "uint8") return new[] { (byte)scalar.Integer };
            var array = value as ArrayValue;
            if (array == null || array.TypedRank != 1 || array.ElementKind != "uint8")
                throw SizedTypes.Error("Text interpretation requires a rank-one uint8 array or a uint8 scalar.");
            var bytes = new byte[array.Length()];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)((SizedNumber)array.GetValue(i)).Integer;
            return bytes;
        }
        internal static byte TargetId(Value value)
        {
            var text = value as StringValue;
            byte id = text == null ? (byte)((SizedNumber)SizedTypes.ConvertValue("uint8", value, false)).Integer : Id(text.ToString());
            CheckId(id);
            return id;
        }
        internal static ArrayValue Untagged(byte[] bytes)
        {
            var values = new Value[bytes.Length];
            for (int i = 0; i < values.Length; i++) values[i] = new SizedNumber("uint8", (decimal)bytes[i]);
            return ArrayValue.FromLiteral(values, "uint8", 1);
        }
    }
}

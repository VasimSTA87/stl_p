namespace STL.LIb
{
    internal class NullValue : Value
    {
        public ArrayValue ToArray()
        {
            return null;
        }

        public bool ToBool()
        {
            return false;
        }

        public byte ToByte()
        {
            return 0;
        }

        public double ToDouble()
        {
            return 0;
        }

        public int ToInt()
        {
            return 0;
        }

        public long ToLong()
        {
            return 0;
        }

        public short ToShort()
        {
            return 0;
        }

        public StructValue ToStruct()
        {
            return null;
        }

        public override string ToString()
        {
            return "null";
        }
    }
}

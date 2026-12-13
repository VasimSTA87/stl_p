namespace STL.LIb
{
    internal class DoubleValue : Value
    {
        private readonly double _value;
        public DoubleValue(double value)
        {
            _value = value;
        }
        
        public DoubleValue(bool value)
        {
            _value = value ? 1 : 0;
        }

        public ArrayValue ToArray()
        {
            int size = _value.ToString().Length;
            ArrayValue array = new ArrayValue(size);
            string value = _value.ToString();

            for(int i = 0; i < size; i++)
            {
                array.Set(i, new StringValue(value[i]));
            }
            return array;
        }

        public bool ToBool()
        {
            return _value != 0;
        }

        public byte ToByte()
        {
            return (byte) _value;
        }

        public double ToDouble()
        {
            return _value;
        }

        public int ToInt()
        {
            return (int) _value;
        }

        public long ToLong()
        {
            return (long) _value;
        }

        public short ToShort()
        {
            return (short) _value;
        }
        public override string ToString()
        {
            return _value.ToString();
        }

        public StructValue ToStruct()
        {
            throw new System.NotImplementedException();
        }
    }
}

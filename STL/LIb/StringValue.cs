using System.Globalization;

namespace STL.LIb
{
    internal class StringValue : Value
    {
        private readonly string _value;

        public StringValue(string value)
        {
            _value = value;
        }

        public StringValue(char value)
        {
            _value = value.ToString();
        }

        public ArrayValue ToArray()
        {
            int size = _value.ToString().Length;
            ArrayValue array = new ArrayValue(size);
            string value = _value.ToString();

            for (int i = 0; i < size; i++)
            {
                array.Set(i, new StringValue(value[i]));
            }
            return array;
        }

        public bool ToBool()
        {
            try
            {
                return bool.Parse(_value);
            }
            catch
            {
                throw new System.Exception("0c00000");
            }
        }

        public byte ToByte()
        {
            try
            {
                return byte.Parse(_value);
            }
            catch
            {
                throw new System.Exception("0c00000");
            }
        }

        public double ToDouble()
        {
            try
            {
                return double.Parse(_value, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            catch
            {
                throw new System.Exception("0c00000");
            }
        }

        public int ToInt()
        {
            try
            {
                return int.Parse(_value);
            }
            catch
            {
                throw new System.Exception("0c00000");
            }
        }

        public long ToLong()
        {
            try
            {
                return long.Parse(_value);
            }
            catch
            {
                throw new System.Exception("0c00000");
            }
        }

        public short ToShort()
        {
            try
            {
                return short.Parse(_value);
            }
            catch
            {
                throw new System.Exception("0c00000");
            }
        }

        public override string ToString()
        {
            return _value;
        }

        public StructValue ToStruct()
        {
            throw new System.NotImplementedException();
        }
    }
}

namespace STL.LIb
{
    internal class StructValue : Value
    {
        private readonly Value[] variables;

        public StructValue(Value[] variables)
        {
            this.variables = variables;
        }

        public ArrayValue ToArray()
        {
            
            throw new System.NotImplementedException();
        }

        public bool ToBool()
        {
            throw new System.NotImplementedException();
        }

        public byte ToByte()
        {
            throw new System.NotImplementedException();
        }

        public double ToDouble()
        {
            throw new System.NotImplementedException();
        }

        public int ToInt()
        {
            throw new System.NotImplementedException();
        }

        public long ToLong()
        {
            throw new System.NotImplementedException();
        }

        public short ToShort()
        {
            throw new System.NotImplementedException();
        }

        public StructValue ToStruct()
        {
            throw new System.NotImplementedException();
        }
    }
}

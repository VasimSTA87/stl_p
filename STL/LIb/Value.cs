namespace STL.LIb
{
    internal interface Value
    {
        bool ToBool();
        byte ToByte();
        short ToShort();
        int ToInt();
        long ToLong();
        double ToDouble();
        string ToString();
        ArrayValue ToArray();
        StructValue ToStruct();
    }
}

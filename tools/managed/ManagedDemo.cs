namespace ManagedDemo
{
    public static class Entry
    {
        public static int Length(string argument) { return argument.Length; }
        public static int Negative(string argument) { return -42; }
        public static int Minimum(string argument) { return int.MinValue; }
        public static int Maximum(string argument) { return int.MaxValue; }
    }
}

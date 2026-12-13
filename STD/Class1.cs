using System;
namespace STD
{
    public static class STD
    {
        public static void Print(object v)
        {
            Console.WriteLine(v);
        }
        public static void Beep()
        {
            Console.Beep();
        }
        
        public static string ReadLine()
        {
            return Console.ReadLine();
        }
        
        public static int Read()
        {
            return Console.Read();
        }
        
        public static new void Equals(object a, object b)
        {
            System.Environment.Equals(a, b);
        }
        
        public static void SetEnvironmentVariable(string variable, string value)
        {
            System.Environment.SetEnvironmentVariable(variable, value);
        }
        
        public static string GetEnvironmentVariable(string variable)
        {
            return System.Environment.GetEnvironmentVariable(variable);
        }
        
        public static string[] GetLogicalDrives()
        {
            return System.Environment.GetLogicalDrives();
        }
        
        public static string UserName()
        {
            return System.Environment.UserName;
        }
        
        public static string SystemDirectory()
        {
            return System.Environment.SystemDirectory;
        }
        
        public static string ConvertToString(object value)
        {
            return System.Convert.ToString(value);
        }
        public static double ConvertToDouble(object value)
        {
            return System.Convert.ToDouble(value);
        }
        
        public static void HI() { Console.WriteLine("HI"); }
    }
}

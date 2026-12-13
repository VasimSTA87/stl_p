using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace STL
{
    internal class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            //AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Editor.Editor());
        }
        /*
        private static Assembly ResolveAssembly(object sender, ResolveEventArgs args)
        {
            var requested = new AssemblyName(args.Name);
            if (!string.Equals(requested.Name, "ScintillaNET", StringComparison.OrdinalIgnoreCase))
                return null;

            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string assemblyPath = Path.Combine(baseDirectory, "ScintillaNET.dll");
            if (!File.Exists(assemblyPath))
                return null;

            byte[] rawAssembly = File.ReadAllBytes(assemblyPath);
            return Assembly.Load(rawAssembly);
        }*/
    }
}
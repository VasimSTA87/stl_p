using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace STL
{
    internal class Program
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "build")
                return Compiler.Native.TargetBuild.Run(args);
            // Set DPI awareness before creating any WinForms handles.
            try { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetProcessDPIAware(); }
            catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length > 0 && args[0] == "--stl-editor-worker")
                return ExecuteEditorWorker(args);

            Application.Run(new Editor.Editor());
            return 0;
        }

        // The editor launches this mode in the same STL.exe with redirected
        // standard streams. No extra executable or shared interpreter globals.
        private static int ExecuteEditorWorker(string[] args)
        {
            try
            {
                var utf8 = new System.Text.UTF8Encoding(false);
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
                Console.SetIn(new StreamReader(Console.OpenStandardInput(), utf8));
                if (args.Length != 4) throw new ArgumentException("Invalid editor worker arguments.");
                string snapshot = Decode(args[1]);
                string directory = Decode(args[2]);
                string currentFile = Decode(args[3]);
                var result = new Editor.StlExecutionService().Execute(
                    File.ReadAllText(snapshot, utf8), directory,
                    currentFile.Length == 0 ? null : currentFile, true);
                return result.IsSuccess ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        private static string Decode(string value)
        {
            string decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
            return decoded == "\0" ? string.Empty : decoded;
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
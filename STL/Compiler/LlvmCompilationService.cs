using System;
using System.IO;
using System.Diagnostics;
using System.Text;

namespace STL.Compiler
{
    internal sealed class LlvmCompilationResult
    {
        public string OutputPath { get; set; }
        public CompilerException Error { get; set; }
        public bool IsSuccess { get { return Error == null; } }
    }

    internal sealed class LlvmCompilationService
    {
        public LlvmCompilationResult CompileToFile(string source, string outputPath)
        {
            var result = new LlvmCompilationResult { OutputPath = outputPath };
            try
            {
                string ir = new LlvmIrCompiler().Compile(source);
                string directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                File.WriteAllText(outputPath, ir, new UTF8Encoding(false));
            }
            catch (CompilerException exception)
            {
                result.Error = exception;
            }
            catch (Exception exception)
            {
                result.Error = new CompilerException(exception.Message, 0);
            }
            return result;
        }

        public LlvmCompilationResult CompileToNative(string source, string outputPath, string clangPath = null)
        {
            var result = new LlvmCompilationResult { OutputPath = outputPath };
            string irPath = Path.Combine(Path.GetTempPath(), Path.GetFileNameWithoutExtension(outputPath) + "-" + Guid.NewGuid().ToString("N") + ".ll");
            try
            {
                string compiler = string.IsNullOrEmpty(clangPath) ? FindClang() : clangPath;
                if (string.IsNullOrEmpty(compiler))
                    throw new CompilerException("Clang не найден. Установите LLVM и добавьте clang.exe в PATH.", 0);

                LlvmCompilationResult irResult = CompileToFile(source, irPath);
                if (!irResult.IsSuccess) return irResult;

                var startInfo = new ProcessStartInfo
                {
                    FileName = compiler,
                    Arguments = Quote(irPath) + " -o " + Quote(outputPath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process process = Process.Start(startInfo))
                {
                    string standardOutput = process.StandardOutput.ReadToEnd();
                    string standardError = process.StandardError.ReadToEnd();
                    process.WaitForExit();
                    if (process.ExitCode != 0)
                    {
                        string details = string.IsNullOrWhiteSpace(standardError) ? standardOutput : standardError;
                        throw new CompilerException("Clang завершился с кодом " + process.ExitCode + ": " + details.Trim(), 0);
                    }
                }
            }
            catch (CompilerException exception)
            {
                result.Error = exception;
            }
            catch (Exception exception)
            {
                result.Error = new CompilerException(exception.Message, 0);
            }
            finally
            {
                try
                {
                    if (File.Exists(irPath)) File.Delete(irPath);
                }
                catch
                {
                }
            }
            return result;
        }

        private static string FindClang()
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string directory in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(directory)) continue;
                string candidate = Path.Combine(directory.Trim(), "clang.exe");
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(directory.Trim(), "clang");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }
    }
}

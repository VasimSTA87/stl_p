using STL.LIb;
using STL.Parser;
using STL.Statements;
using System;
using System.IO;

namespace STL.Editor
{
    internal sealed class ExecutionResult
    {
        public string Output { get; set; }
        public Exception Error { get; set; }
        public bool IsSuccess { get { return Error == null; } }
    }

    internal sealed class StlExecutionService
    {
        public ExecutionResult Execute(string source, string baseDirectory, string currentFile)
        {
            var result = new ExecutionResult();
            var output = new StringWriter();
            TextWriter oldOut = Console.Out;
            TextWriter oldError = Console.Error;

            try
            {
                TryCloseGraphicsWindow();
                Console.SetOut(output);
                Console.SetError(output);
                ImportStatement.ResetModules();
                Structures.Reset();
                ImportStatement.BaseDirectory = string.IsNullOrEmpty(baseDirectory)
                    ? AppDomain.CurrentDomain.BaseDirectory
                    : baseDirectory;
                AccessControl.CurrentFile = currentFile ?? "<main>";

                var tokens = new Lexer(source ?? string.Empty, currentFile).Tokenize();
                Statement program = new Parser.Parser(tokens, currentFile).Parse();
                program.Execute();
                result.Output = output.ToString();
            }
            catch (Exception exception)
            {
                result.Output = output.ToString();
                if (!string.IsNullOrEmpty(result.Output) && !result.Output.EndsWith(Environment.NewLine))
                    result.Output += Environment.NewLine;
                result.Output += "=== Runtime exception details ===" + Environment.NewLine + exception + Environment.NewLine;
                result.Error = exception as StlException
                    ?? new StlException(
                        StlErrorKind.Runtime,
                        "Execution failed.",
                        currentFile,
                        -1,
                        exception);
            }
            finally
            {
                TryCloseGraphicsWindow();
                Console.SetOut(oldOut);
                Console.SetError(oldError);
                output.Dispose();
            }

            return result;
        }

        private static void TryCloseGraphicsWindow()
        {
            TryInvokeClose("STL_Graphics.STL_Graphics, STL_Graphics");
            TryInvokeClose("Game2D.Game2D, Game2D");
        }

        private static void TryInvokeClose(string qualifiedTypeName)
        {
            try
            {
                Type type = Type.GetType(qualifiedTypeName, false);
                System.Reflection.MethodInfo close = type?.GetMethod("Close", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (close != null && close.GetParameters().Length == 0)
                    close.Invoke(null, null);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}

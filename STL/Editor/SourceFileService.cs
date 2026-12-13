using System;
using System.IO;
using System.Text;

namespace STL.Editor
{
    internal sealed class SourceFileService
    {
        public string Read(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException("The file was not found.", path);
            return File.ReadAllText(path, Encoding.UTF8);
        }

        public void Write(string path, string content)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("The file path was not specified.", "path");
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, content ?? string.Empty, Encoding.UTF8);
        }

        public bool IsStlFile(string path)
        {
            return !string.IsNullOrEmpty(path)
                && string.Equals(Path.GetExtension(path), ".stl", StringComparison.OrdinalIgnoreCase);
        }
    }
}

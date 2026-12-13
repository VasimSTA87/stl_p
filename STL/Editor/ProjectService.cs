using System;
using System.IO;
using System.Text;
using System.Xml.Linq;

namespace STL.Editor
{
    internal sealed class ProjectInfo
    {
        public string Directory { get; set; }
        public string Name { get; set; }
        public string EntryFile { get; set; }
        public string ProjectFile
        {
            get { return Path.Combine(Directory, ".stlproj"); }
        }
    }

    internal sealed class ProjectService
    {
        private const string ProjectFileName = ".stlproj";

        public bool IsProject(string directory)
        {
            return !string.IsNullOrEmpty(directory)
                && File.Exists(Path.Combine(directory, ProjectFileName));
        }

        public ProjectInfo Open(string directory)
        {
            if (!IsProject(directory))
                throw new InvalidDataException("The required .stlproj file is missing from the project root.");

            XDocument document = XDocument.Load(Path.Combine(directory, ProjectFileName));
            XElement root = document.Element("stlProject");
            if (root == null)
                throw new InvalidDataException("The .stlproj file must contain an stlProject element.");

            string name = (string)root.Attribute("name");
            string entryFile = (string)root.Element("entryFile");
            if (string.IsNullOrWhiteSpace(name))
                name = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar));

            return new ProjectInfo
            {
                Directory = Path.GetFullPath(directory),
                Name = name,
                EntryFile = entryFile
            };
        }

        public ProjectInfo Create(string directory, string name, string entryFile = "main.stl")
        {
            if (string.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("The project directory was not specified.", "directory");
            if (IsProject(directory))
                throw new InvalidOperationException("An STL project already exists in the selected directory.");

            System.IO.Directory.CreateDirectory(directory);
            string projectName = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar))
                : name;

            new XDocument(new XElement("stlProject",
                new XAttribute("name", projectName),
                new XElement("entryFile", entryFile)))
                .Save(Path.Combine(directory, ProjectFileName));

            string entryPath = Path.Combine(directory, entryFile);
            if (!File.Exists(entryPath))
                File.WriteAllText(entryPath, "write \"Hello from " + projectName + "\"\r\n", Encoding.UTF8);

            return Open(directory);
        }

        public string GetEntryPath(ProjectInfo project)
        {
            if (project == null || string.IsNullOrWhiteSpace(project.EntryFile)) return null;
            return Path.GetFullPath(Path.Combine(project.Directory, project.EntryFile));
        }

        public string ResolveFile(ProjectInfo project, string relativePath)
        {
            if (project == null) throw new ArgumentNullException("project");
            if (string.IsNullOrWhiteSpace(relativePath)) throw new ArgumentException("The file path was not specified.", "relativePath");

            string root = Path.GetFullPath(project.Directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string path = Path.GetFullPath(Path.Combine(project.Directory, relativePath));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The file is outside the project root.");
            return path;
        }
    }
}

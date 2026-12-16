using System;
using System.IO;
using System.Xml.Linq;

namespace STL.Editor
{
    internal sealed class EditorSettings
    {
        private readonly string filePath;

        public int WindowWidth { get; set; } = 1000;
        public int WindowHeight { get; set; } = 700;
        public int ProjectWidth { get; set; } = 180;
        public int EditorHeight { get; set; } = 470;
        public bool DarkTheme { get; set; }
        public string Language { get; set; } = "uk";
        public int CompilerIndex { get; set; }

        public EditorSettings()
        {
            filePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "STL", "editor-settings.xml");
        }

        public void Load()
        {
            try
            {
                if (!File.Exists(filePath)) return;

                XElement root = XDocument.Load(filePath).Element("settings");
                if (root == null) return;

                WindowWidth = ReadInt(root, "width", WindowWidth);
                WindowHeight = ReadInt(root, "height", WindowHeight);
                ProjectWidth = ReadInt(root, "projectWidth", ProjectWidth);
                EditorHeight = ReadInt(root, "editorHeight", EditorHeight);
                DarkTheme = ReadBool(root, "darkTheme", DarkTheme);
                Language = (string)root.Element("language") ?? Language;

                CompilerIndex = ReadInt(root, "compiler", CompilerIndex);
                Normalize();
            }
            catch
            {
                Reset();
            }
        }

        public void Save()
        {
            try
            {
                Normalize();
                Directory.CreateDirectory(Path.GetDirectoryName(filePath));
                new XDocument(
                    new XElement("settings",
                        new XElement("width", WindowWidth),
                        new XElement("height", WindowHeight),
                        new XElement("projectWidth", ProjectWidth),
                        new XElement("editorHeight", EditorHeight),
                        new XElement("darkTheme", DarkTheme),
                        new XElement("language", Language),
                        new XElement("compiler", CompilerIndex)))
                    .Save(filePath);
            }
            catch
            {
                // Налаштування не повинні зупиняти редактор.
            }
        }

        private void Normalize()
        {
            if (WindowWidth < 600) WindowWidth = 1000;
            if (WindowHeight < 400) WindowHeight = 700;
            if (ProjectWidth < 120) ProjectWidth = 180;
            if (EditorHeight < 150) EditorHeight = 470;
            if (string.IsNullOrEmpty(Language)) Language = "uk";
            if (CompilerIndex < 0 || CompilerIndex > 2) CompilerIndex = 0;
        }

        private void Reset()
        {
            WindowWidth = 1000;
            WindowHeight = 700;
            ProjectWidth = 180;
            EditorHeight = 470;
            DarkTheme = false;
            Language = "uk";
            CompilerIndex = 0;
        }

        private static int ReadInt(XElement root, string name, int fallback)
        {
            int value;
            return int.TryParse((string)root.Element(name), out value) ? value : fallback;
        }

        private static bool ReadBool(XElement root, string name, bool fallback)
        {
            bool value;
            return bool.TryParse((string)root.Element(name), out value) ? value : fallback;
        }
    }
}

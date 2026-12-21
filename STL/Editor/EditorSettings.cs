using System;
using System.Collections.Generic;
using System.Linq;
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
        public bool DarkTheme { get; set; } // Legacy settings compatibility.
        public string ThemeId { get; set; } = "light";
        public List<EditorTheme> CustomThemes { get; } = new List<EditorTheme>();
        public string Language { get; set; } = "uk";

        public EditorSettings() : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "STL", "editor-settings.xml")) { }

        internal EditorSettings(string path)
        {
            filePath = path;
        }

        public List<EditorTheme> AllThemes()
        {
            var themes = EditorTheme.BuiltInThemes();
            themes.AddRange(CustomThemes);
            return themes;
        }

        public EditorTheme SelectedTheme()
        {
            var themes = AllThemes();
            return themes.FirstOrDefault(theme => theme.Id == ThemeId) ??
                   themes.First(theme => theme.Id == (DarkTheme ? "dark" : "light"));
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
                ThemeId = (string)root.Element("themeId") ?? (DarkTheme ? "dark" : "light");
                CustomThemes.Clear();
                var usedIds = new HashSet<string>(StringComparer.Ordinal);
                var usedNames = new HashSet<string>(EditorTheme.BuiltInThemes().Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
                var themeList = root.Element("customThemes");
                if (themeList != null)
                {
                    foreach (XElement node in themeList.Elements("theme"))
                    {
                        try
                        {
                            EditorTheme theme = EditorTheme.FromXml(node);
                            if (usedIds.Contains(theme.Id) || usedNames.Contains(theme.Name)) continue;
                            usedIds.Add(theme.Id);
                            usedNames.Add(theme.Name);
                            CustomThemes.Add(theme);
                        }
                        catch (FormatException) { /* Ignore only the malformed theme. */ }
                    }
                }
                Language = (string)root.Element("language") ?? Language;

                Normalize();
            }
            catch
            {
                Reset();
            }
        }

        public bool Save()
        {
            string temporary = null;
            try
            {
                Normalize();
                Directory.CreateDirectory(Path.GetDirectoryName(filePath));
                temporary = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                new XDocument(
                    new XElement("settings",
                        new XElement("width", WindowWidth),
                        new XElement("height", WindowHeight),
                        new XElement("projectWidth", ProjectWidth),
                        new XElement("editorHeight", EditorHeight),
                        new XElement("darkTheme", DarkTheme),
                        new XElement("themeId", ThemeId),
                        new XElement("customThemes", CustomThemes.Select(theme => theme.ToXml())),
                        new XElement("language", Language)))
                    .Save(temporary);
                if (File.Exists(filePath)) File.Replace(temporary, filePath, null);
                else File.Move(temporary, filePath);
                return true;
            }
            catch
            {
                // Налаштування не повинні зупиняти редактор.
                return false;
            }
            finally
            {
                if (temporary != null)
                    try { File.Delete(temporary); } catch { }
            }
        }

        private void Normalize()
        {
            if (WindowWidth < 600) WindowWidth = 1000;
            if (WindowHeight < 400) WindowHeight = 700;
            if (ProjectWidth < 120) ProjectWidth = 180;
            if (EditorHeight < 150) EditorHeight = 470;
            if (string.IsNullOrEmpty(Language)) Language = "uk";
            EditorTheme theme = SelectedTheme();
            ThemeId = theme.Id;
            DarkTheme = theme.IsDark;
        }

        private void Reset()
        {
            WindowWidth = 1000;
            WindowHeight = 700;
            ProjectWidth = 180;
            EditorHeight = 470;
            DarkTheme = false;
            ThemeId = "light";
            CustomThemes.Clear();
            Language = "uk";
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

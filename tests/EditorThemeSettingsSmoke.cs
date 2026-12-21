using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using STL.Editor;

internal static class EditorThemeSettingsSmoke
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Main()
    {
        string directory = Path.Combine(Path.GetTempPath(), "STL-theme-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "settings.xml");
        try
        {
            var builtIns = EditorTheme.BuiltInThemes();
            Check(builtIns.Count == 7 && builtIns.Select(t => t.Id).Distinct().Count() == 7, "Built-in theme count/IDs");
            foreach (bool dark in new[] { false, true })
            {
                new XElement("settings", new XElement("darkTheme", dark)).Save(path);
                var legacy = new EditorSettings(path);
                legacy.Load();
                Check(legacy.SelectedTheme().Id == (dark ? "dark" : "light"), "Legacy theme migration");
            }

            var settings = new EditorSettings(path);
            settings.Load();
            var custom = builtIns[1].CopyAsCustom("Test palette");
            var second = builtIns[0].CopyAsCustom("Another palette");
            var copy = custom.Clone();
            copy[ThemeColor.Background] = Color.Red;
            Check(custom[ThemeColor.Background].ToArgb() != copy[ThemeColor.Background].ToArgb(), "Clone isolation");

            foreach (ThemeColor role in Enum.GetValues(typeof(ThemeColor)))
                custom[role] = Color.FromArgb(20 + (int)role, 90, 150);
            settings.CustomThemes.Add(custom);
            settings.CustomThemes.Add(second);
            settings.ThemeId = custom.Id;
            settings.WindowWidth = 1200;
            settings.Language = "en";
            Check(settings.Save(), "Save");

            var loaded = new EditorSettings(path);
            loaded.Load();
            Check(loaded.CustomThemes.Count == 2, "Multiple custom themes");
            Check(loaded.SelectedTheme().Id == custom.Id && loaded.SelectedTheme().Name == custom.Name, "Selected theme");
            foreach (ThemeColor role in Enum.GetValues(typeof(ThemeColor)))
                Check(loaded.SelectedTheme()[role].ToArgb() == custom[role].ToArgb(), "Color round trip: " + role);
            Check(loaded.WindowWidth == 1200 && loaded.Language == "en", "Existing settings retained");

            loaded.ThemeId = second.Id;
            Check(loaded.Save(), "Resave");
            loaded.Load();
            Check(loaded.CustomThemes.Count == 2 && loaded.SelectedTheme().Id == second.Id, "Resave/reload");

            var xml = XDocument.Load(path);
            xml.Root.Element("customThemes").Elements("theme").First().Element("Background").Value = "invalid";
            xml.Root.Element("themeId").Value = custom.Id;
            xml.Root.Element("darkTheme").Value = "true";
            xml.Save(path);
            loaded.Load();
            Check(loaded.CustomThemes.Count == 1, "Invalid palette ignored independently");
            Check(loaded.SelectedTheme().Id == "dark", "Missing selected palette fallback");

            loaded.CustomThemes.Clear();
            loaded.ThemeId = "light";
            Check(loaded.Save(), "Delete custom themes");
            loaded.Load();
            Check(loaded.CustomThemes.Count == 0 && loaded.SelectedTheme().Id == "light", "Delete persisted");
            Console.WriteLine("PASS: editor theme settings");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}

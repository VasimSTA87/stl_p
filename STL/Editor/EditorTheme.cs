using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace STL.Editor
{
    // Keep this order stable: the XML representation uses the enum names.
    internal enum ThemeColor
    {
        Background, Foreground, Panel, InactiveTab, Accent, Selection, LineNumberBackground,
        LineNumberText, Hover, Border, Keyword, Number, String, Comment, Operator, Type, Builtin
    }

    internal sealed class EditorTheme
    {
        private static readonly ThemeColor[] Roles = (ThemeColor[])Enum.GetValues(typeof(ThemeColor));
        private readonly Color[] colors;

        public string Id { get; private set; }
        public string Name { get; set; }
        public bool IsCustom { get { return Id.StartsWith("custom-", StringComparison.Ordinal); } }
        public bool IsDark { get { return this[ThemeColor.Background].GetBrightness() < 0.5f; } }

        public Color this[ThemeColor role]
        {
            get { return colors[(int)role]; }
            set { colors[(int)role] = Color.FromArgb(value.R, value.G, value.B); }
        }

        private EditorTheme(string id, string name, Color[] palette)
        {
            Id = id;
            Name = name;
            colors = (Color[])palette.Clone();
        }

        private static EditorTheme Preset(string id, string name, params string[] hex)
        {
            if (hex.Length != Roles.Length) throw new ArgumentException("Incomplete theme palette.");
            return new EditorTheme(id, name, hex.Select(ParseColor).ToArray());
        }

        // Original themes plus five distinct palettes. Return independent objects so
        // editing a custom copy can never mutate a built-in preset.
        public static List<EditorTheme> BuiltInThemes()
        {
            return new List<EditorTheme>
            {
                Preset("light", "Light", "#FFFFFF", "#19222E", "#F2F5F9", "#E7ECF3", "#2787BE", "#ADD8E6",
                    "#F5F5F5", "#808080", "#DCE9F4", "#9EACBB", "#000080", "#008B8B", "#A52A2A",
                    "#228B22", "#800000", "#008080", "#8B008B"),
                Preset("dark", "Dark", "#1F2229", "#DCDCDC", "#2A2E37", "#2A2E37", "#2787BE", "#3E4E68",
                    "#2A2E37", "#DCDCDC", "#3C495E", "#4E5969", "#87CEFA", "#98FB98", "#F0E68C",
                    "#90EE90", "#F4A460", "#40E0D0", "#DDA0DD"),
                Preset("midnight", "Midnight", "#101929", "#D6E5FA", "#18263D", "#1D2D45", "#66A8FF", "#294B78",
                    "#18263D", "#94A9C6", "#2A4165", "#3B577E", "#9EBBFF", "#E5B7FF", "#A9E4C2",
                    "#91A9C3", "#F8C47E", "#7DDDDC", "#F2A9C8"),
                Preset("forest", "Forest", "#17231D", "#E0EADF", "#203229", "#2A3C31", "#79C99A", "#38583F",
                    "#203229", "#A1B9A2", "#354D3D", "#577660", "#A2D88A", "#F1C98A", "#D9EBA1",
                    "#91B19A", "#EAB39C", "#7CD4CB", "#C9B7F1"),
                Preset("amber", "Amber Terminal", "#211A10", "#FFE6AC", "#32271A", "#3D3020", "#FFBD55", "#60431D",
                    "#32271A", "#BFA471", "#58411F", "#8B6838", "#FFD077", "#FFE6AC", "#BFE08F",
                    "#BBA47A", "#F6A55D", "#9FD7D1", "#E8B5D9"),
                Preset("violet", "Violet", "#211B30", "#EAE3FC", "#302641", "#382D4C", "#B69BFF", "#503B73",
                    "#302641", "#ADA0C8", "#4E3C67", "#725895", "#C4A7FF", "#FFCE9F", "#BEE5A7",
                    "#A89FBB", "#F7AFCC", "#8FE1E6", "#E4C4FF"),
                Preset("paper", "Warm Paper", "#F9F3E6", "#372C23", "#EEE4D1", "#E8DBC4", "#9C592C", "#E6CEA6",
                    "#EEE4D1", "#786753", "#E1D0B3", "#B8A184", "#654097", "#98501D", "#386A42",
                    "#6F725C", "#9B4332", "#245C71", "#875482")
            };
        }

        public EditorTheme CopyAsCustom(string name)
        { return new EditorTheme("custom-" + Guid.NewGuid().ToString("N"), name, colors); }

        public EditorTheme Clone()
        { return new EditorTheme(Id, Name, colors); }

        public static bool ValidName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && name.Length <= 60 && !name.Any(char.IsControl);
        }

        public static string ToHex(Color color)
        { return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", color.R, color.G, color.B); }

        public static Color ParseColor(string value)
        {
            int rgb;
            if (value == null || value.Length != 7 || value[0] != '#' ||
                !int.TryParse(value.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb))
                throw new FormatException("Expected #RRGGBB.");
            return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
        }

        public XElement ToXml()
        {
            return new XElement("theme", new XAttribute("id", Id), new XAttribute("name", Name),
                Roles.Select(role => new XElement(role.ToString(), ToHex(this[role]))));
        }

        public static EditorTheme FromXml(XElement node)
        {
            string id = (string)node.Attribute("id"), name = ((string)node.Attribute("name") ?? "").Trim();
            Guid guid;
            if (id == null || !id.StartsWith("custom-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(id.Substring(7), "N", out guid) || !ValidName(name))
                throw new FormatException("Invalid custom theme identity.");
            return new EditorTheme("custom-" + guid.ToString("N"), name,
                Roles.Select(role => ParseColor((string)node.Element(role.ToString()))).ToArray());
        }
    }
}

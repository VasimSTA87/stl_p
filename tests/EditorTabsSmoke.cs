using System;
using System.Drawing;
using System.Windows.Forms;
using STL.Editor;

internal static class EditorTabsSmoke
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [STAThread]
    private static void Main()
    {
        using (var host = new EditorTabs(true))
        using (var first = new EditorTabPage { Text = "first.stl" })
        using (var second = new EditorTabPage { Text = "second.stl" })
        using (var third = new EditorTabPage { Text = "third.stl" })
        {
            int changes = 0;
            host.SelectedIndexChanged += (s, e) => changes++;
            host.AddPage(first);
            host.AddPage(second);
            host.AddPage(third);
            Check(host.SelectedTab == first && changes == 1, "First page selected automatically");
            host.SelectRelative(1);
            Check(host.SelectedTab == second, "Next page");
            host.SelectRelative(-1);
            host.SelectRelative(-1);
            Check(host.SelectedTab == third, "Previous page wraps");
            var dark = EditorTheme.BuiltInThemes().Find(t => t.Id == "dark");
            host.SetTheme(dark);
            Check(first.BackColor.ToArgb() == dark[ThemeColor.Background].ToArgb(), "Inactive page themed");
            Check(host.SelectedTab == third, "Theme change preserves selection");
            host.RemovePage(second);
            Check(host.SelectedTab == third && second.Parent == null, "Remove inactive page");
            host.RemovePage(third);
            Check(host.SelectedTab == first && third.Parent == null, "Remove selected page");
            host.RemovePage(first);
            Check(host.SelectedTab == null, "Remove last page");
            host.SelectRelative(1);
            Check(host.SelectedTab == null, "No pages");
            host.AddPage(first);
            Check(host.SelectedTab == first, "Reopen after empty");
        }
        Console.WriteLine("PASS: editor tab host");
    }
}

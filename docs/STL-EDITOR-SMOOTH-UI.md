# Smooth editor appearance

Apply after the editor themes patch. The main workspace no longer relies on
the Windows TabControl, which was responsible for light outlines and white tab
strips even when a dark palette was active. Document/result pages use ordinary
panels with a double-buffered rounded tab header. Tabs, menus, buttons, project
tree and result panels use the current palette; the compiler backend is a
plain label instead of a disabled combo box.

Windows 11 can use the selected palette for the native title bar and border,
while Windows 10 may only support the dark caption mode. Standard Windows
dialogs, native scrollbars and other operating-system chrome may still follow
the OS appearance. No new packages are required.

## Windows tests

From a Visual Studio Developer Command Prompt in the repository root, compile
against the .NET Framework 4.7.2 desktop reference assemblies:

    csc /nologo /target:exe /out:"%TEMP%\STLTabsSmoke.exe" /r:System.Drawing.dll /r:System.Xml.Linq.dll /r:System.Windows.Forms.dll STL\Editor\EditorTheme.cs STL\Editor\EditorChrome.cs STL\Editor\EditorTabs.cs tests\EditorTabsSmoke.cs
    "%TEMP%\STLTabsSmoke.exe"

Then rebuild the full STL editor and verify:

- Switch all built-in and custom themes; no white native frames around
  document or output tabs in dark palettes.
- Open many documents, resize the window until the tab overflow arrow appears;
  select a hidden document in the list. The selected tab must be visible.
- Click a tab, close via X and middle-click, use Ctrl+Tab / Ctrl+Shift+Tab,
  Ctrl+W. Check the dirty-document confirmation and cancellation.
- Close the last document and open a new one. Check the result tabs, project
  tree, console input and splitters; hide and show the project/result panes.
- Switch language and theme, maximize/restore, resize and check 100%, 125%,
  150% and 200% DPI scaling. Check keyboard selection of the focused tab header.
- Verify caption colors and native window buttons on Windows 11; check the
  dark-caption fallback on Windows 10.

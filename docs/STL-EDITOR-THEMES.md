# Editor themes

Open **View > Themes > Select theme**. The original Light and Dark palettes are
available alongside Midnight, Forest, Amber Terminal, Violet and Warm Paper.

**Create custom…** starts from a copy of the active theme. Choose a name,
select a palette role, then click the color button to open the Windows color
picker. The code sample updates immediately. Save applies the palette to all
open and future document tabs; Cancel leaves the original theme unchanged.

To update or delete a saved custom theme, select it first and then choose
**Edit current…** or **Delete current**. Built-in themes cannot be overwritten.
Deleting the active custom theme returns to Light or Dark.

The selected theme and custom palettes are saved automatically in
%APPDATA%\STL\editor-settings.xml. Older settings with only darkTheme are
migrated on load. Invalid custom palette records are ignored individually.
No new NuGet packages are needed. Native Windows window chrome, scrollbars
and system dialogs may still follow the Windows appearance.

## Windows verification

Build STL in Visual Studio (existing .NET Framework 4.7.2 project).
In a Visual Studio Developer Command Prompt from the repository root, run:

    csc /nologo /target:exe /out:"%TEMP%\STLThemeSmoke.exe" /r:System.Drawing.dll /r:System.Xml.Linq.dll STL\Editor\EditorTheme.cs STL\Editor\EditorSettings.cs tests\EditorThemeSettingsSmoke.cs
    "%TEMP%\STLThemeSmoke.exe"

Manual checks:

1. Open two source tabs and switch between every built-in theme. Inspect
   syntax colors, margins, tabs, menus, project tree, output and input.
2. Create a new theme; change the foreground, background, strings, numbers
   and keyword colors. Verify the preview and both open tabs after Save.
   Open a new tab and verify the same colors.
3. Create a second theme based on the first. Switch between them and edit
   only one. Cancel an edit and confirm the active theme does not change.
4. Try to save a blank or duplicate theme name. Confirm it is rejected.
5. Restart and check the selected theme and both custom themes are retained.
   Delete the active custom theme, restart and confirm it is gone.
6. Check the theme dialog and editor at 100%, 125%, 150% and 200% display
   scaling. Change the UI language and check the theme menu labels.

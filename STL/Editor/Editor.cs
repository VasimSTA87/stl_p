using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Xml.Linq;
using ScintillaNET;
using STL.Compiler;
using STL.LIb;
using STL.Parser;
using STL.Statements;

namespace STL.Editor
{
    public partial class Editor : Form
    {
        private readonly Scintilla codeBox;
        private readonly TextBox outputBox;
        private readonly TreeView projectTree;
        private readonly ProjectService projectService = new ProjectService();
        private readonly SourceFileService sourceFileService = new SourceFileService();
        private readonly StlExecutionService executionService = new StlExecutionService();
        private readonly LlvmCompilationService llvmCompilationService = new LlvmCompilationService();
        private readonly LocalizationService localizationService = new LocalizationService();
        private SplitContainer mainSplit;
        private SplitContainer editorSplit;
        private string currentFile;
        private string projectDirectory;
        private bool darkTheme;
        private string language = "ru";
        private readonly EditorSettings settings = new EditorSettings();
        private static readonly string[] CompletionItems =
        {
            "write", "writeln", "if", "else", "while", "for", "do", "break", "continue",
            "function", "return", "import", "struct", "public", "private", "null",
            "sin", "cos", "tan", "newArray", "len", "stringToArray", "readf", "writef",
            "move", "copy", "del", "existsFile", "appendText", "input", "toNum", "addToArr"
        };

        private const string ProjectFileName = ".stlproj";

        public Editor()
        {
            Text = "STL Editor";
            Icon = Resource.stl_black_pic;
            Width = 1000;
            Height = 700;
            StartPosition = FormStartPosition.CenterScreen;
            settings.Load();
            Width = settings.WindowWidth;
            Height = settings.WindowHeight;
            language = settings.Language;

            var menu = new MenuStrip();
            menu.Dock = DockStyle.Top;
            var fileMenu = new ToolStripMenuItem("Файл");
            var openItem = new ToolStripMenuItem("Открыть", null, OpenFile);
            var saveItem = new ToolStripMenuItem("Сохранить", null, SaveFile);
            var saveAsItem = new ToolStripMenuItem("Сохранить как...", null, SaveFileAs);
            var newProjectItem = new ToolStripMenuItem("Создать проект...", null, CreateProject);
            var openProjectItem = new ToolStripMenuItem("Открыть проект...", null, OpenProject);
            var saveProjectItem = new ToolStripMenuItem("Сохранить проект", null, SaveProject);
            var buildProject = new ToolStripMenuItem("Сборка");
            var buildProjectItem = new ToolStripMenuItem("Собрать проект", null, BuildProject);
            var runProjectItem = new ToolStripMenuItem("Запустить проект", null, RunCode);
            var stopProjectItem = new ToolStripMenuItem("Остановить выполнение", null, StopExecution);
            var importProjectItem = new ToolStripMenuItem("Импорт проекта...", null, ImportProject);
            var exportProjectItem = new ToolStripMenuItem("Экспорт проекта...", null, ExportProject);
            var exitItem = new ToolStripMenuItem("Выход", null, (s, e) => Close());
            fileMenu.DropDownItems.Add(openItem);
            fileMenu.DropDownItems.Add(saveItem);
            fileMenu.DropDownItems.Add(saveAsItem);
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(newProjectItem);
            fileMenu.DropDownItems.Add(openProjectItem);
            fileMenu.DropDownItems.Add(saveProjectItem);
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(buildProject);
            buildProject.DropDownItems.Add(buildProjectItem);
            fileMenu.DropDownItems.Add(runProjectItem);
            fileMenu.DropDownItems.Add(stopProjectItem);
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(importProjectItem);
            fileMenu.DropDownItems.Add(exportProjectItem);
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(exitItem);

            var runItem = new ToolStripMenuItem("Запуск", null, RunCode);
            buildProject.DropDownItems.Add(new ToolStripMenuItem("Native EXE (STL x64, experimental)...", null, CompileToOwnNative));
            buildProject.DropDownItems.Add(new ToolStripMenuItem("Компилировать в LLVM IR...", null, CompileToLlvm));
            buildProject.DropDownItems.Add(new ToolStripMenuItem("Собрать native EXE через Clang...", null, CompileToNative));
            var editMenu = new ToolStripMenuItem("Редактирование");
            editMenu.DropDownItems.Add(new ToolStripMenuItem("Отменить", null, (s, e) => codeBox.Undo())
            {
                ShortcutKeys = Keys.Control | Keys.Z
            });
            editMenu.DropDownItems.Add(new ToolStripMenuItem("Повторить", null, (s, e) => codeBox.Redo())
            {
                ShortcutKeys = Keys.Control | Keys.Y
            });
            editMenu.DropDownItems.Add(new ToolStripSeparator());
            editMenu.DropDownItems.Add(new ToolStripMenuItem("Вырезать", null, (s, e) => codeBox.Cut())
            {
                ShortcutKeys = Keys.Control | Keys.X
            });
            editMenu.DropDownItems.Add(new ToolStripMenuItem("Копировать", null, (s, e) => codeBox.Copy())
            {
                ShortcutKeys = Keys.Control | Keys.C
            });
            editMenu.DropDownItems.Add(new ToolStripMenuItem("Вставить", null, (s, e) => codeBox.Paste())
            {
                ShortcutKeys = Keys.Control | Keys.V
            });
            editMenu.DropDownItems.Add(new ToolStripSeparator());
            editMenu.DropDownItems.Add(new ToolStripMenuItem("Выделить всё", null, (s, e) => codeBox.SelectAll())
            {
                ShortcutKeys = Keys.Control | Keys.A
            });
            editMenu.DropDownItems.Add(new ToolStripSeparator());
            editMenu.DropDownItems.Add(new ToolStripMenuItem("Поиск...", null, FindInCode)
            {
                ShortcutKeys = Keys.Control | Keys.F
            });
            editMenu.DropDownItems.Add(new ToolStripMenuItem("Заменить...", null, ReplaceInCode)
            {
                ShortcutKeys = Keys.Control | Keys.H
            });

            var settingsMenu = new ToolStripMenuItem("Настройки");
            settingsMenu.DropDownItems.Add(new ToolStripMenuItem("Форматировать код", null, FormatCode)
            {
                ShortcutKeys = Keys.Control | Keys.K
            });
            settingsMenu.DropDownItems.Add(new ToolStripMenuItem("Проверить синтаксис", null, CheckSyntax)
            {
                ShortcutKeys = Keys.F7
            });

            var themeMenu = new ToolStripMenuItem("Theme");
            themeMenu.DropDownItems.Add(new ToolStripMenuItem("Светлая", null, (s, e) => SetTheme(false)));
            themeMenu.DropDownItems.Add(new ToolStripMenuItem("Тёмная", null, (s, e) => SetTheme(true)));
            var languageMenu = new ToolStripMenuItem("Language");
            languageMenu.DropDownItems.Add(new ToolStripMenuItem("English", null, (s, e) => SetLanguage("en")));
            languageMenu.DropDownItems.Add(new ToolStripMenuItem("Русский", null, (s, e) => SetLanguage("ru")));
            languageMenu.DropDownItems.Add(new ToolStripMenuItem("Українська", null, (s, e) => SetLanguage("uk")));
            languageMenu.DropDownItems.Add(new ToolStripMenuItem("Deutsch", null, (s, e) => SetLanguage("de")));
            languageMenu.DropDownItems.Add(new ToolStripMenuItem("Español", null, (s, e) => SetLanguage("es")));
            languageMenu.DropDownItems.Add(new ToolStripMenuItem("Français", null, (s, e) => SetLanguage("fr")));
            settingsMenu.DropDownItems.Add(themeMenu);
            settingsMenu.DropDownItems.Add(languageMenu);

            menu.Items.Add(fileMenu);
            menu.Items.Add(editMenu);
            menu.Items.Add(settingsMenu);
            menu.Items.Add(runItem);
            MainMenuStrip = menu;

            projectTree = new TreeView
            {
                Width = 100,
                Dock = DockStyle.Fill,
                HideSelection = false,
                LabelEdit = false
            };
            projectTree.NodeMouseDoubleClick += ProjectTreeNodeDoubleClick;
            projectTree.MouseUp += ProjectTreeMouseUp;

            editorSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                SplitterDistance = settings.EditorHeight
            };

            codeBox = new Scintilla
            {
                Dock = DockStyle.Fill,
                Font = new Font("Consolas", 11),
                TabWidth = 4,
                UseTabs = true,
                WrapMode = WrapMode.None,
                Text = "write \"Hello from STL\"\r\n"
            };
            codeBox.Margins[0].Type = MarginType.Number;
            codeBox.Margins[0].Width = 48;
            codeBox.Margins[0].Sensitive = false;
            codeBox.Lexer = ScintillaNET.Lexer.Null;
            codeBox.TextChanged += (s, e) => HighlightSyntax();
            codeBox.CharAdded += CodeBoxCharAdded;
            codeBox.KeyDown += CodeBoxKeyDown;
            codeBox.AutoCIgnoreCase = true;
            codeBox.AutoCMaxHeight = 12;

            outputBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                Font = new Font("Consolas", 10),
                BackColor = Color.White,
                WordWrap = false
            };

            editorSplit.Panel1.Controls.Add(codeBox);
            editorSplit.Panel2.Controls.Add(outputBox);

            mainSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterDistance = settings.ProjectWidth
            };
            mainSplit.Panel1.Controls.Add(projectTree);
            mainSplit.Panel2.Controls.Add(editorSplit);

            var contentPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(0, 20, 0, 0)
            };
            contentPanel.Controls.Add(mainSplit);
            Controls.Add(contentPanel);
            Controls.Add(menu);
            menu.BringToFront();

            Load += (s, e) =>
            {
                TryLoadDefaultFile();
                ApplySavedSplitters();
            };
            FormClosing += (s, e) => SaveSettings();
            SetTheme(settings.DarkTheme);
            ApplyLanguage();
        }

        private void ApplySavedSplitters()
        {
            try
            {
                if (mainSplit.Width > mainSplit.Panel1MinSize + mainSplit.Panel2MinSize)
                    mainSplit.SplitterDistance = Math.Max(mainSplit.Panel1MinSize,
                        Math.Min(settings.ProjectWidth, mainSplit.Width - mainSplit.Panel2MinSize));

                if (editorSplit.Height > editorSplit.Panel1MinSize + editorSplit.Panel2MinSize)
                    editorSplit.SplitterDistance = Math.Max(editorSplit.Panel1MinSize,
                        Math.Min(settings.EditorHeight, editorSplit.Height - editorSplit.Panel2MinSize));
            }
            catch (ArgumentException)
            {
                // Розмір буде збережено знову після ручного переміщення роздільника.
            }
        }

        private void CompileToNative(object sender, EventArgs e)
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.Filter = "Executable files (*.exe)|*.exe|All files (*.*)|*.*";
                dialog.DefaultExt = "exe";
                dialog.FileName = string.IsNullOrEmpty(currentFile)
                    ? "program.exe"
                    : Path.GetFileNameWithoutExtension(currentFile) + ".exe";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;

                LlvmCompilationResult result = llvmCompilationService.CompileToNative(codeBox.Text, dialog.FileName);
                outputBox.Text = result.IsSuccess
                    ? "Native EXE сохранён: " + result.OutputPath
                    : "Native compilation error" + Environment.NewLine + FormatCompilerError(result.Error);
            }
        }

        private void CompileToOwnNative(object sender, EventArgs e)
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.Filter = "Executable files (*.exe)|*.exe";
                dialog.DefaultExt = "exe";
                dialog.FileName = string.IsNullOrEmpty(currentFile)
                    ? "program.exe"
                    : Path.GetFileNameWithoutExtension(currentFile) + ".exe";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    string baseDirectory = !string.IsNullOrEmpty(projectDirectory)
                        ? projectDirectory
                        : (!string.IsNullOrEmpty(currentFile)
                            ? Path.GetDirectoryName(currentFile)
                            : AppDomain.CurrentDomain.BaseDirectory);
                    STL.Compiler.Native.NativeCompiler.CompileToFileInProject(
                        codeBox.Text, dialog.FileName, baseDirectory, currentFile);
                    outputBox.Text = "STL native EXE: " + dialog.FileName;
                }
                catch (Exception exception)
                {
                    outputBox.Text = "STL native compilation error" + Environment.NewLine + exception.Message;
                }
            }
        }

        private void TryLoadDefaultFile()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            if (File.Exists(Path.Combine(directory, ProjectFileName)))
            {
                LoadProject(directory);
                return;
            }

            string path = Path.Combine(directory, "test.stl");
            if (!File.Exists(path))
                path = Path.Combine(directory, "test.txt");

            if (File.Exists(path))
            {
                currentFile = path;
                codeBox.Text = sourceFileService.Read(path);
                UpdateTitle();
            }
        }

        private void CreateProject(object sender, EventArgs e)
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Выберите папку для нового STL-проекта";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;

                string directory = dialog.SelectedPath;
                if (projectService.IsProject(directory))
                {
                    MessageBox.Show(this, "В выбранной папке уже есть файл .stlproj.", "Проект", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    LoadProject(directory);
                    return;
                }

                projectService.Create(directory, Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar)));
                LoadProject(directory);
            }
        }

        private void OpenProject(object sender, EventArgs e)
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Выберите папку STL-проекта с файлом .stlproj";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                LoadProject(dialog.SelectedPath);
            }
        }

        private void LoadProject(string directory)
        {
            if (!projectService.IsProject(directory))
            {
                MessageBox.Show(this, "В корне выбранной папки отсутствует обязательный файл .stlproj.", "Проект не найден", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            try
            {
                ProjectInfo project = projectService.Open(directory);

                projectDirectory = project.Directory;
                RefreshProjectTree();

                string entryPath = projectService.GetEntryPath(project);
                if (!string.IsNullOrEmpty(entryPath))
                {
                    if (File.Exists(entryPath)) OpenSourceFile(entryPath);
                }
                else
                {
                    UpdateTitle();
                }
            }
            catch (Exception exception)
            {
                MessageBox.Show(this, exception.Message, "Ошибка проекта", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void RefreshProjectTree()
        {
            projectTree.Nodes.Clear();
            if (string.IsNullOrEmpty(projectDirectory) || !Directory.Exists(projectDirectory)) return;

            TreeNode root = new TreeNode(Path.GetFileName(projectDirectory)) { Tag = projectDirectory };
            projectTree.Nodes.Add(root);
            AddDirectoryNodes(root, projectDirectory);
            root.Expand();
            UpdateTitle();
        }

        private void AddDirectoryNodes(TreeNode parent, string directory)
        {
            foreach (string subdirectory in Directory.GetDirectories(directory))
            {
                TreeNode node = new TreeNode(Path.GetFileName(subdirectory)) { Tag = subdirectory };
                parent.Nodes.Add(node);
                AddDirectoryNodes(node, subdirectory);
            }

            foreach (string file in Directory.GetFiles(directory))
            {
                parent.Nodes.Add(new TreeNode(Path.GetFileName(file)) { Tag = file });
            }
        }

        private void ProjectTreeNodeDoubleClick(object sender, TreeNodeMouseClickEventArgs e)
        {
            string path = e.Node.Tag as string;
            if (File.Exists(path)) OpenSourceFile(path);
        }

        private void OpenSourceFile(string path)
        {
            try
            {
                currentFile = path;
                codeBox.Text = sourceFileService.Read(path);
                UpdateTitle();
            }
            catch (Exception exception)
            {
                MessageBox.Show(this, exception.Message, "File error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ProjectTreeMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            TreeNode node = projectTree.GetNodeAt(e.Location);
            if (node == null) return;
            projectTree.SelectedNode = node;

            var menu = new ContextMenuStrip();
            menu.Items.Add("Новый файл", null, (s, a) => CreateProjectFile(node));
            menu.Items.Add("Новая папка", null, (s, a) => CreateProjectDirectory(node));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Переименовать", null, (s, a) => RenameProjectItem(node));
            menu.Items.Add("Удалить", null, (s, a) => DeleteProjectItem(node));
            menu.Show(projectTree, e.Location);
        }

        private string GetDirectoryForNode(TreeNode node)
        {
            string path = node.Tag as string;
            return Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        }

        private void CreateProjectFile(TreeNode node)
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.InitialDirectory = GetDirectoryForNode(node);
                dialog.Filter = "STL files (*.stl)|*.stl|All files (*.*)|*.*";
                dialog.DefaultExt = "stl";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                if (!File.Exists(dialog.FileName)) File.WriteAllText(dialog.FileName, "", Encoding.UTF8);
                RefreshProjectTree();
                OpenSourceFile(dialog.FileName);
            }
        }

        private void CreateProjectDirectory(TreeNode node)
        {
            string name = PromptForName("Имя новой папки:", "Новая папка");
            if (string.IsNullOrWhiteSpace(name)) return;
            Directory.CreateDirectory(Path.Combine(GetDirectoryForNode(node), name));
            RefreshProjectTree();
        }

        private void RenameProjectItem(TreeNode node)
        {
            if (node.Parent == null) return;
            string oldPath = node.Tag as string;
            string name = PromptForName("Новое имя:", Path.GetFileName(oldPath));
            if (string.IsNullOrWhiteSpace(name)) return;
            string newPath = Path.Combine(Path.GetDirectoryName(oldPath), name);
            if (Directory.Exists(oldPath)) Directory.Move(oldPath, newPath);
            else File.Move(oldPath, newPath);
            if (string.Equals(currentFile, oldPath, StringComparison.OrdinalIgnoreCase)) currentFile = newPath;
            RefreshProjectTree();
        }

        private void DeleteProjectItem(TreeNode node)
        {
            if (node.Parent == null) return;
            string path = node.Tag as string;
            if (MessageBox.Show(this, "Удалить выбранный элемент?", "Подтверждение", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else File.Delete(path);
            RefreshProjectTree();
        }

        private TreeNode GetSelectedProjectNode()
        {
            if (projectTree.SelectedNode != null)
                return projectTree.SelectedNode;
            return projectTree.Nodes.Count > 0 ? projectTree.Nodes[0] : null;
        }

        private bool EnsureProjectOpened()
        {
            if (!string.IsNullOrEmpty(projectDirectory) && Directory.Exists(projectDirectory))
                return true;

            MessageBox.Show(this, "Сначала откройте или создайте проект.", "Проект", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        private void CreateProjectFileFromMenu(object sender, EventArgs e)
        {
            if (!EnsureProjectOpened()) return;
            TreeNode node = GetSelectedProjectNode();
            if (node != null) CreateProjectFile(node);
        }

        private void CreateProjectDirectoryFromMenu(object sender, EventArgs e)
        {
            if (!EnsureProjectOpened()) return;
            TreeNode node = GetSelectedProjectNode();
            if (node != null) CreateProjectDirectory(node);
        }

        private void RenameProjectItemFromMenu(object sender, EventArgs e)
        {
            if (!EnsureProjectOpened()) return;
            TreeNode node = GetSelectedProjectNode();
            if (node != null) RenameProjectItem(node);
        }

        private void DeleteProjectItemFromMenu(object sender, EventArgs e)
        {
            if (!EnsureProjectOpened()) return;
            TreeNode node = GetSelectedProjectNode();
            if (node != null) DeleteProjectItem(node);
        }

        private void SaveProject(object sender, EventArgs e)
        {
            if (!EnsureProjectOpened()) return;

            SaveFile(sender, e);
            if (!projectService.IsProject(projectDirectory))
            {
                string entryFile = "main.stl";
                if (!string.IsNullOrEmpty(currentFile))
                {
                    string root = Path.GetFullPath(projectDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    string fullCurrentPath = Path.GetFullPath(currentFile);
                    if (fullCurrentPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        entryFile = fullCurrentPath.Substring(root.Length);
                }

                projectService.Create(projectDirectory, Path.GetFileName(projectDirectory.TrimEnd(Path.DirectorySeparatorChar)), entryFile);
            }

            RefreshProjectTree();
            outputBox.Text = "Проект сохранён.";
        }

        private void BuildProject(object sender, EventArgs e)
        {
            CheckSyntax(sender, e);
            if (!string.Equals(outputBox.Text, "Синтаксис: ошибок не найдено.", StringComparison.Ordinal))
                return;

            string tempPath = Path.Combine(Path.GetTempPath(), "stl_build_" + Guid.NewGuid().ToString("N") + ".ll");
            LlvmCompilationResult result = llvmCompilationService.CompileToFile(codeBox.Text, tempPath);
            if (!result.IsSuccess)
            {
                outputBox.Text = "Ошибка сборки" + Environment.NewLine + FormatCompilerError(result.Error);
                return;
            }

            if (File.Exists(tempPath))
                File.Delete(tempPath);
            outputBox.Text = "Сборка проекта успешно завершена.";
        }

        private void StopExecution(object sender, EventArgs e)
        {
            outputBox.Text = "Операция остановлена пользователем.";
        }

        private void ImportProject(object sender, EventArgs e)
        {
            using (var sourceDialog = new FolderBrowserDialog())
            {
                sourceDialog.Description = "Выберите папку проекта для импорта";
                if (sourceDialog.ShowDialog(this) != DialogResult.OK) return;

                if (!projectService.IsProject(sourceDialog.SelectedPath))
                {
                    MessageBox.Show(this, "Выбранная папка не содержит .stlproj.", "Импорт", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                using (var targetDialog = new FolderBrowserDialog())
                {
                    targetDialog.Description = "Выберите папку назначения для импорта";
                    if (targetDialog.ShowDialog(this) != DialogResult.OK) return;

                    string projectName = Path.GetFileName(sourceDialog.SelectedPath.TrimEnd(Path.DirectorySeparatorChar));
                    string destinationPath = Path.Combine(targetDialog.SelectedPath, projectName);
                    int index = 1;
                    while (Directory.Exists(destinationPath))
                    {
                        destinationPath = Path.Combine(targetDialog.SelectedPath, projectName + "_" + index);
                        index++;
                    }

                    CopyDirectory(sourceDialog.SelectedPath, destinationPath);
                    LoadProject(destinationPath);
                    outputBox.Text = "Проект импортирован: " + destinationPath;
                }
            }
        }

        private void ExportProject(object sender, EventArgs e)
        {
            if (!EnsureProjectOpened()) return;

            using (var targetDialog = new FolderBrowserDialog())
            {
                targetDialog.Description = "Выберите папку для экспорта проекта";
                if (targetDialog.ShowDialog(this) != DialogResult.OK) return;

                string projectName = Path.GetFileName(projectDirectory.TrimEnd(Path.DirectorySeparatorChar));
                string destinationPath = Path.Combine(targetDialog.SelectedPath, projectName);
                int index = 1;
                while (Directory.Exists(destinationPath))
                {
                    destinationPath = Path.Combine(targetDialog.SelectedPath, projectName + "_" + index);
                    index++;
                }

                CopyDirectory(projectDirectory, destinationPath);
                outputBox.Text = "Проект экспортирован: " + destinationPath;
            }
        }

        private static void CopyDirectory(string sourceDirectory, string targetDirectory)
        {
            Directory.CreateDirectory(targetDirectory);

            foreach (string file in Directory.GetFiles(sourceDirectory))
                File.Copy(file, Path.Combine(targetDirectory, Path.GetFileName(file)), false);

            foreach (string directory in Directory.GetDirectories(sourceDirectory))
            {
                string subDirectory = Path.Combine(targetDirectory, Path.GetFileName(directory));
                CopyDirectory(directory, subDirectory);
            }
        }

        private void FindInCode(object sender, EventArgs e)
        {
            string query = PromptForName("Поиск", string.Empty);
            if (string.IsNullOrEmpty(query)) return;

            int startPosition = Math.Max(0, codeBox.SelectionEnd);
            int foundIndex = codeBox.Text.IndexOf(query, startPosition, StringComparison.OrdinalIgnoreCase);
            if (foundIndex < 0 && startPosition > 0)
                foundIndex = codeBox.Text.IndexOf(query, 0, StringComparison.OrdinalIgnoreCase);

            if (foundIndex < 0)
            {
                MessageBox.Show(this, "Совпадения не найдены.", "Поиск", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            codeBox.SetSelection(foundIndex + query.Length, foundIndex);
            codeBox.ScrollCaret();
            codeBox.Focus();
        }

        private void ReplaceInCode(object sender, EventArgs e)
        {
            string findText;
            string replaceText;

            using (var dialog = new Form { Width = 420, Height = 180, Text = "Заменить", StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false })
            {
                var findLabel = new Label { Left = 12, Top = 15, Width = 120, Text = "Найти:" };
                var replaceLabel = new Label { Left = 12, Top = 50, Width = 120, Text = "Заменить на:" };
                var findInput = new TextBox { Left = 130, Top = 12, Width = 260 };
                var replaceInput = new TextBox { Left = 130, Top = 47, Width = 260 };
                var ok = new Button { Left = 234, Top = 86, Width = 75, Text = "ОК", DialogResult = DialogResult.OK };
                var cancel = new Button { Left = 315, Top = 86, Width = 75, Text = "Отмена", DialogResult = DialogResult.Cancel };

                dialog.Controls.Add(findLabel);
                dialog.Controls.Add(replaceLabel);
                dialog.Controls.Add(findInput);
                dialog.Controls.Add(replaceInput);
                dialog.Controls.Add(ok);
                dialog.Controls.Add(cancel);
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;

                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                findText = findInput.Text;
                replaceText = replaceInput.Text;
            }

            if (string.IsNullOrEmpty(findText))
                return;

            int count = Regex.Matches(codeBox.Text, Regex.Escape(findText)).Count;
            if (count == 0)
            {
                MessageBox.Show(this, "Совпадения не найдены.", "Замена", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            codeBox.Text = codeBox.Text.Replace(findText, replaceText);
            outputBox.Text = "Выполнено замен: " + count;
        }

        private void FormatCode(object sender, EventArgs e)
        {
            string normalized = codeBox.Text.Replace("\r\n", "\n").Replace("\r", "\n");
            string[] lines = normalized.Split('\n');
            for (int i = 0; i < lines.Length; i++)
                lines[i] = lines[i].TrimEnd();

            string formatted = string.Join(Environment.NewLine, lines);
            if (!formatted.EndsWith(Environment.NewLine, StringComparison.Ordinal))
                formatted += Environment.NewLine;

            codeBox.Text = formatted;
            outputBox.Text = "Форматирование завершено.";
        }

        private void CheckSyntax(object sender, EventArgs e)
        {
            try
            {
                var lexer = new STL.Parser.Lexer(codeBox.Text, currentFile);
                List<Token> tokens = lexer.Tokenize();
                var parser = new STL.Parser.Parser(tokens, currentFile);
                parser.Parse();
                outputBox.Text = "Синтаксис: ошибок не найдено.";
            }
            catch (StlException exception)
            {
                outputBox.Text = exception.ToString();
            }
            catch (Exception exception)
            {
                outputBox.Text = "Ошибка проверки синтаксиса" + Environment.NewLine + exception.Message;
            }
        }

        private string PromptForName(string caption, string value)
        {
            using (var dialog = new Form { Width = 360, Height = 130, Text = caption, StartPosition = FormStartPosition.CenterParent })
            {
                var input = new TextBox { Left = 12, Top = 12, Width = 320, Text = value };
                var ok = new Button { Left = 176, Top = 48, Width = 75, Text = "ОК", DialogResult = DialogResult.OK };
                var cancel = new Button { Left = 257, Top = 48, Width = 75, Text = "Отмена", DialogResult = DialogResult.Cancel };
                dialog.Controls.Add(input);
                dialog.Controls.Add(ok);
                dialog.Controls.Add(cancel);
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                return dialog.ShowDialog(this) == DialogResult.OK ? input.Text : null;
            }
        }

        private void OpenFile(object sender, EventArgs e)
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Filter = "STL files (*.stl)|*.stl|Text files (*.txt)|*.txt|All files (*.*)|*.*";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                currentFile = dialog.FileName;
                codeBox.Text = sourceFileService.Read(currentFile);
                UpdateTitle();
            }
        }

        private void SaveFile(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(currentFile))
            {
                SaveFileAs(sender, e);
                return;
            }

            sourceFileService.Write(currentFile, codeBox.Text);
            UpdateTitle();
        }

        private void SaveFileAs(object sender, EventArgs e)
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.Filter = "STL files (*.stl)|*.stl|Text files (*.txt)|*.txt|All files (*.*)|*.*";
                dialog.DefaultExt = "stl";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                currentFile = dialog.FileName;
                sourceFileService.Write(currentFile, codeBox.Text);
                UpdateTitle();
            }
        }

        private void RunCode(object sender, EventArgs e)
        {
            string baseDirectory = !string.IsNullOrEmpty(projectDirectory)
                ? projectDirectory
                : (!string.IsNullOrEmpty(currentFile)
                    ? Path.GetDirectoryName(currentFile)
                    : AppDomain.CurrentDomain.BaseDirectory);
            ExecutionResult result = executionService.Execute(codeBox.Text, baseDirectory, currentFile);
            outputBox.Text = result.Output ?? string.Empty;
            if (!result.IsSuccess)
                outputBox.Text += Environment.NewLine + result.Error;
        }

        private void CompileToLlvm(object sender, EventArgs e)
        {
            using (var dialog = new SaveFileDialog())
            {
                dialog.Filter = "LLVM IR files (*.ll)|*.ll|All files (*.*)|*.*";
                dialog.DefaultExt = "ll";
                dialog.FileName = string.IsNullOrEmpty(currentFile)
                    ? "program.ll"
                    : Path.GetFileNameWithoutExtension(currentFile) + ".ll";
                if (dialog.ShowDialog(this) != DialogResult.OK) return;

                LlvmCompilationResult result = llvmCompilationService.CompileToFile(codeBox.Text, dialog.FileName);
                if (!result.IsSuccess)
                {
                    outputBox.Text = "LLVM compilation error" + Environment.NewLine + FormatCompilerError(result.Error);
                    return;
                }

                outputBox.Text = "LLVM IR сохранён: " + result.OutputPath;
            }
        }

        private static string FormatCompilerError(CompilerException error)
        {
            return (error.Line > 0 ? "Line " + error.Line + ": " : string.Empty) + error.Message;
        }

        private void CodeBoxCharAdded(object sender, CharAddedEventArgs e)
        {
            char character = (char)e.Char;

            if (char.IsLetterOrDigit(character) || character == '_')
            {
                ShowAutoCompletion(false);
                return;
            }

            if (codeBox.AutoCActive)
                codeBox.AutoCCancel();
        }

        private void CodeBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Control && e.KeyCode == Keys.Space)
            {
                ShowAutoCompletion(true);
                e.SuppressKeyPress = true;
                return;
            }

            if ((e.KeyCode == Keys.Enter || e.KeyCode == Keys.Tab) && codeBox.AutoCActive)
            {
                codeBox.AutoCComplete();
                e.SuppressKeyPress = true;
            }
        }

        private void ShowAutoCompletion(bool force)
        {
            int currentPosition = codeBox.CurrentPosition;
            int wordStart = codeBox.WordStartPosition(currentPosition, true);
            int enteredLength = currentPosition - wordStart;

            if (!force && enteredLength <= 0)
                return;

            string prefix = enteredLength > 0
                ? codeBox.GetTextRange(wordStart, enteredLength)
                : string.Empty;

            if (!force && string.IsNullOrWhiteSpace(prefix))
                return;

            List<string> suggestions = BuildCompletionCandidates(prefix);
            if (suggestions.Count == 0)
            {
                if (codeBox.AutoCActive)
                    codeBox.AutoCCancel();
                return;
            }

            codeBox.AutoCShow(enteredLength, string.Join(" ", suggestions));
        }

        private List<string> BuildCompletionCandidates(string prefix)
        {
            var comparer = StringComparer.OrdinalIgnoreCase;
            var candidates = new HashSet<string>(CompletionItems, comparer);

            foreach (Match match in Regex.Matches(codeBox.Text, @"\b[_\p{L}][_\p{L}\p{Nd}]*\b"))
                candidates.Add(match.Value);

            return candidates
                .Where(candidate => prefix.Length == 0 || candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(candidate => candidate, comparer)
                .Take(200)
                .ToList();
        }

        private void UpdateTitle()
        {
            Text = string.IsNullOrEmpty(currentFile)
                ? "STL Editor"
                : "STL Editor — " + Path.GetFileName(currentFile);
        }

        private void HighlightSyntax()
        {
            int length = codeBox.TextLength;
            codeBox.StartStyling(0);
            codeBox.SetStyling(length, 0);

            Highlight(@"\b(write|writeln|if|else|while|for|foreach|do|break|continue|function|return|import|struct|enum|null)\b", 1);
            Highlight(@"\b(?:\d+(?:[\.,]\d+)?|#[0-9A-Fa-f]+)\b", 2);
            Highlight("\\\"(?:\\\\.|[^\"\\\\])*\\\"", 3);
            Highlight(@"//[^\r\n]*", 4);
            Highlight(@"(==|!=|<=|>=|&&|\|\||[+\-*/=<>\[\]{}(),.`])", 5);
        }

        private void SetTheme(bool dark)
        {
            darkTheme = dark;
            Color background = dark ? Color.FromArgb(30, 30, 30) : Color.White;
            Color foreground = dark ? Color.Gainsboro : Color.Black;

            codeBox.BackColor = background;
            codeBox.ForeColor = foreground;
            outputBox.BackColor = background;
            outputBox.ForeColor = foreground;
            projectTree.BackColor = background;
            projectTree.ForeColor = foreground;
            BackColor = dark ? Color.FromArgb(45, 45, 48) : SystemColors.Control;

            ConfigureStyles();
            HighlightSyntax();
        }

        private void SetLanguage(string value)
        {
            language = value;
            settings.Language = value;
            ApplyLanguage();
            SaveSettings();
        }

        private void ApplyLanguage()
        {
            if (MainMenuStrip == null || MainMenuStrip.Items.Count < 5) return;

            string[] labels = localizationService.GetMainMenuLabels(language);

            for (int i = 0; i < labels.Length; i++)
                MainMenuStrip.Items[i].Text = labels[i];
        }

        private void SaveSettings()
        {
            settings.WindowWidth = Width;
            settings.WindowHeight = Height;
            settings.ProjectWidth = mainSplit == null ? settings.ProjectWidth : mainSplit.SplitterDistance;
            settings.EditorHeight = editorSplit == null ? settings.EditorHeight : editorSplit.SplitterDistance;
            settings.DarkTheme = darkTheme;
            settings.Language = language;
            settings.Save();
        }

        private void ConfigureStyles()
        {
            Color background = darkTheme ? Color.FromArgb(30, 30, 30) : Color.White;
            Color foreground = darkTheme ? Color.Gainsboro : Color.Black;

            codeBox.Styles[Style.Default].BackColor = background;
            codeBox.Styles[Style.Default].ForeColor = foreground;
            codeBox.Styles[Style.Default].Font = "Consolas";
            codeBox.Styles[Style.Default].Size = 11;
            codeBox.StyleClearAll();

            codeBox.Styles[0].ForeColor = foreground;
            codeBox.Styles[1].ForeColor = darkTheme ? Color.LightBlue : Color.Blue;
            codeBox.Styles[2].ForeColor = darkTheme ? Color.LightCyan : Color.DarkCyan;
            codeBox.Styles[3].ForeColor = darkTheme ? Color.Khaki : Color.Brown;
            codeBox.Styles[4].ForeColor = darkTheme ? Color.LightGreen : Color.Green;
            codeBox.Styles[5].ForeColor = darkTheme ? Color.Orange : Color.DarkRed;

            for (int style = 0; style <= 5; style++)
                codeBox.Styles[style].BackColor = background;

            codeBox.CaretForeColor = darkTheme ? Color.White : Color.Black;
            codeBox.SetSelectionBackColor(true, darkTheme ? Color.FromArgb(70, 70, 70) : Color.LightBlue);
            codeBox.Margins[0].BackColor = darkTheme ? Color.FromArgb(45, 45, 48) : Color.WhiteSmoke;
            codeBox.Styles[Style.LineNumber].ForeColor = darkTheme ? Color.Gainsboro : Color.Gray;
            codeBox.Styles[Style.LineNumber].BackColor = darkTheme ? Color.FromArgb(45, 45, 48) : Color.WhiteSmoke;
        }

        private void Highlight(string pattern, int style)
        {
            foreach (Match match in Regex.Matches(codeBox.Text, pattern, RegexOptions.Multiline))
            {
                codeBox.StartStyling(match.Index);
                codeBox.SetStyling(match.Length, style);
            }
        }
    }
}

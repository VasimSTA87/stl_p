using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScintillaNET;
using STL.Compiler;
using STL.Parser;

namespace STL.Editor
{
    public partial class Editor : Form
    {
        private sealed class Document
        {
            internal string Path, SavedText;
            internal EditorTabPage Page;
            internal Scintilla Code;
            internal Timer HighlightTimer;
            internal EditorLanguageHelp Help;
            internal EditorSignature OpenSignature;
            internal int TipAnchor = -1, TipCaret = -1, TipArgument = -1;
            internal bool HoverTip, TipDismissed;
            internal bool Dirty { get { return Code.Text != SavedText; } }
        }

        private sealed class Diagnostic
        {
            internal string Path, Message;
            internal Document Document;
            internal int Position = -1, Line;
            public override string ToString() { return Message; }
        }

        private readonly ProjectService projectService = new ProjectService();
        private readonly SourceFileService sourceFileService = new SourceFileService();
        private readonly EditorSettings settings = new EditorSettings();
        private readonly Dictionary<ToolStripItem, string> labels = new Dictionary<ToolStripItem, string>();
        private readonly List<ToolStripItem> idleCommands = new List<ToolStripItem>();
        private readonly List<ToolStripItem> stopCommands = new List<ToolStripItem>();
        private readonly List<Document> documents = new List<Document>();
        private readonly MenuStrip menu = new MenuStrip();
        private readonly ToolStrip toolbar = new ToolStrip();
        private readonly StatusStrip status = new StatusStrip();
        private readonly ToolStripStatusLabel state = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly ToolStripStatusLabel caret = new ToolStripStatusLabel();
        private readonly ToolStripLabel compiler = new ToolStripLabel("STL Native x64") { Alignment = ToolStripItemAlignment.Right };
        private readonly EditorTabs tabs = new EditorTabs(true) { Dock = DockStyle.Fill };
        private readonly EditorTabs results = new EditorTabs(false) { Dock = DockStyle.Fill };
        private readonly EditorTabPage outputPage = new EditorTabPage(), errorsPage = new EditorTabPage();
        private readonly TextBox outputBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, MaxLength = 0, Font = new Font("Consolas", 10) };
        private readonly ListBox errors = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true };
        private readonly TreeView projectTree = new TreeView { Dock = DockStyle.Fill, HideSelection = false };
        private readonly Label projectHeader = new Label { Dock = DockStyle.Top, Height = 25, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0) };
        private readonly TextBox input = new TextBox { Dock = DockStyle.Fill, MaxLength = 4096, Enabled = false };
        private readonly SmoothButton send = new SmoothButton { Dock = DockStyle.Fill, Enabled = false };
        private readonly TableLayoutPanel inputRow = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 36, ColumnCount = 2,
            RowCount = 1, Margin = Padding.Empty, Padding = new Padding(8, 3, 5, 3) };
        private readonly SplitContainer mainSplit = new SplitContainer { Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, SplitterWidth = 5 };
        private readonly SplitContainer editorSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, BorderStyle = BorderStyle.None, SplitterWidth = 5 };
        private string projectDirectory, language;
        private bool busy, stopRequested;
        private EditorTheme currentTheme;
        private ToolStripMenuItem themeChoices, editThemeCommand, deleteThemeCommand;
        private Process activeProcess;

        private Document Active { get { return tabs.SelectedTab == null ? null : tabs.SelectedTab.Tag as Document; } }
        private Scintilla codeBox { get { return Active == null ? null : Active.Code; } }
        private static readonly string[] Languages = { "uk", "en", "ru", "de", "es", "fr" };
        private static readonly string Keywords = "write writeln if else while for foreach do break continue function return import struct enum public private null true false";
        private static readonly string Types = "uint1 int8 uint8 int16 uint16 int32 uint32 int64 uint64 float8 ufloat8 float16 ufloat16 float32 ufloat32 float64 ufloat64";
        private static readonly string Builtins = "sin cos tan len dims shape stringToArray arrGet arrGetString arrGetArray arrSet readf writef move copy del existsFile appendText input toNum band bor bxor bnot bshl bshr memAlloc memFree memRealloc memClone memBase memSize memRemaining memContains memCheck memSlice ptrCheckedIndex memLiveBytes memLiveCount threadStart threadWait threadReady threadJoin threadJoinAll threadCount threadId threadSleep eventCreate eventSet eventReset semaphoreCreate semaphoreRelease mutexCreate mutexRelease syncWait syncPoll syncClose syncCount syncCloseAll clockTicks clockFrequency ipv4 tcpOpen tcpBind tcpConnect tcpListen tcpAccept tcpSend tcpReceive tcpShutdown tcpSetReceiveTimeout tcpSetSendTimeout tcpLocalPort tcpPeerPort tcpLocalAddress tcpPeerAddress tcpClose tcpCount tcpCloseAll tcpError tcpSetBlocking tcpPendingBytes tcpSocketError tcpPoll tcpPollMany tcpSetNoDelay tcpSetKeepAlive tcpResolve4 tcpResolveAll4 udpOpen udpBind udpConnect udpSend udpReceive udpSendTo udpReceiveFrom udpSenderAddress udpSenderPort udpLocalAddress udpLocalPort udpPeerAddress udpPeerPort udpSetBlocking udpSetReceiveTimeout udpSetSendTimeout udpSetBroadcast udpPendingBytes udpSocketError udpPoll udpPollMany netPollMany udpCount udpClose udpCloseAll udpError ipv6Endpoint ipv6Text netResolve6 tcpOpen6 udpOpen6 tcpBind6 tcpConnect6 udpBind6 udpConnect6 udpSendTo6 udpReceiveFrom6 tcpLocalEndpoint6 tcpPeerEndpoint6 udpLocalEndpoint6 udpPeerEndpoint6 udpSenderEndpoint6 netFamily netSetV6Only httpsOpen httpsSetTimeouts httpsAddHeader httpsSend httpsStatus httpsRead httpsAvailable httpsHeadersSize httpsHeaderSize httpsHeaders httpsHeader httpsClose httpsCount httpsCloseAll httpsError atomicFence cpuPause atomicLoad8 atomicLoad16 atomicLoad32 atomicLoad64 atomicStore8 atomicStore16 atomicStore32 atomicStore64 atomicExchange8 atomicExchange16 atomicExchange32 atomicExchange64 atomicCompareExchange8 atomicCompareExchange16 atomicCompareExchange32 atomicCompareExchange64 atomicFetchAdd8 atomicFetchAdd16 atomicFetchAdd32 atomicFetchAdd64 atomicFetchSub8 atomicFetchSub16 atomicFetchSub32 atomicFetchSub64 atomicFetchAnd8 atomicFetchAnd16 atomicFetchAnd32 atomicFetchAnd64 atomicFetchOr8 atomicFetchOr16 atomicFetchOr32 atomicFetchOr64 atomicFetchXor8 atomicFetchXor16 atomicFetchXor32 atomicFetchXor64 bitPopCount8 bitPopCount16 bitPopCount32 bitPopCount64 bitClz8 bitClz16 bitClz32 bitClz64 bitCtz8 bitCtz16 bitCtz32 bitCtz64 bitRotl8 bitRotl16 bitRotl32 bitRotl64 bitRotr8 bitRotr16 bitRotr32 bitRotr64 bitByteSwap8 bitByteSwap16 bitByteSwap32 bitByteSwap64 arrayByteSize arrayToMem arrayWriteMem memToArray ptrIndex rawStruct rawUnion structSize structAlign structOffset structFieldSize structFieldCount structFieldStride structAlloc structAt structCheckedAt structCheck structAddr structRead structWrite structBitsRead structBitsWrite structElemAddr structElemRead structElemWrite binOpen binClose binRead binWrite binSeek binTell binSize binFlush memCopy memLoad8 memLoad16 memLoad32 memLoad64 memStore8 memStore16 memStore32 memStore64 memFill memCompare memEqual memFind memFindLast memCount memReverse ptrAlignDown ptrAlignUp memLoad16BE memLoad32BE memLoad64BE memLoadI8 memLoadI16 memLoadI16BE memLoadI32 memLoadI32BE memLoadI64 memLoadI64BE memStore16BE memStore32BE memStore64BE memStoreI8 memStoreI16 memStoreI16BE memStoreI32 memStoreI32BE memStoreI64 memStoreI64BE asm64 nativeRdtsc addToArr extern gcCollect gcLiveBytes utf16Decode parallelPair parallelMap GetTickCount64 GetCurrentProcessId GetCurrentThreadId Sleep";
        private const string MulticastBuiltins = "udpJoin4 udpJoin6 udpLeave4 udpLeave6 udpJoinSource4 udpLeaveSource4 udpBlockSource4 udpUnblockSource4 udpBlockSource6 udpUnblockSource6 udpJoinSource6 udpLeaveSource6 udpSetMulticastInterface4 udpMulticastInterface4 udpSetMulticastInterface6 udpMulticastInterface6 udpSetMulticastTtl4 udpMulticastTtl4 udpSetMulticastHops6 udpMulticastHops6 udpSetMulticastLoop4 udpMulticastLoop4 udpSetMulticastLoop6 udpMulticastLoop6 udpSetReuseAddress udpReuseAddress udpSetExclusiveAddressUse udpExclusiveAddressUse";
        private const string TlsBuiltins = "tlsUpgrade tlsRead tlsWrite tlsSetTimeouts tlsClose tlsCount tlsError tlsErrorDomain tlsCloseAll tlsProtocol tlsPending";
        private const string AsyncBuiltins = "netAsyncAttach netAsyncSend netAsyncRecv netAsyncWait netAsyncStatus netAsyncBytes netAsyncOpError netAsyncCopy netAsyncCancel netAsyncRelease netAsyncClose netAsyncCount netAsyncOpCount netAsyncError netAsyncErrorDomain netAsyncCloseAll netAsyncSocket netAsyncKind netAsyncPending netAsyncResolve4 netAsyncConnect4 netAsyncListen4 netAsyncAccept netAsyncPort netAsyncTake netAsyncAddress4 netAsyncResolve6 netAsyncAddress6 netAsyncConnect6 netAsyncListen6 netAsyncUdp4 netAsyncUdp6 netAsyncSendTo4 netAsyncSendTo6 netAsyncRecvFrom netAsyncSender4 netAsyncSenderPort netAsyncSender6 netAsyncTlsUpgrade netAsyncTlsUpgrade13 netAsyncTlsShutdown netAsyncTlsProtocol netAsyncTlsPending netAsyncTlsErrorDomain netAsyncTlsSetTimeouts netAsyncTlsWrite netAsyncTlsRead tlsUpgrade13 netAsyncWaitMany tlsAccept tlsAccept13 tlsServerReady tlsServerReady13 tlsIsServer netAsyncTlsAccept netAsyncTlsAccept13 threadNetBuffer threadNetCapacity";
        private static readonly HashSet<string> KeywordSet = Words(Keywords + " " + EditorLanguageHelp.ExtraKeywords), TypeSet = Words(Types + " " + EditorLanguageHelp.ExtraTypes), BuiltinSet = BuildBuiltinSet(Builtins + " " + MulticastBuiltins + " " + TlsBuiltins + " " + AsyncBuiltins + " " + STL.Compiler.Native.NativeCompiler.SharedBuiltinNames + " " + STL.Compiler.Native.NativeCompiler.GcBuiltinNames + " " + STL.Compiler.Native.NativeCompiler.ThreadGroupNames + " " + STL.LIb.PathFunction.Names);
        // A single left-to-right match prevents operators and keywords from recolouring strings/comments.
        private static readonly Regex Tokens = new Regex(
            @"(?<comment>//[^\r\n]*|/\*[\s\S]*?(?:\*/|\z))|(?<str>""(?:\\[\s\S]|[^""\\])*?(?:""|\z))|(?<reg>:(?:[er]?(?:[abcd]x|si|di)|[abcd]l|[sd]il|r(?:[89]|1[0-5])[bwd]?|xmm[0-5])\b)|(?<num>\#[0-9a-fA-F]+|\b\d+(?:\.\d*)?)|(?<word>\b[\p{L}_][\p{L}\p{Nd}_]*\b)|(?<op>=>|<<=|>>=|\+\+|--|[+\-*/&|^=<>!]=|<<|>>|&&|\|\||[+\-*/=<>!&|^~\[\]{}(),.`?:;])",
            RegexOptions.Compiled);

        private static HashSet<string> Words(string text)
        { return new HashSet<string>(text.Split(' '), StringComparer.Ordinal); }

        private static HashSet<string> BuildBuiltinSet(string existing)
        {
            var names = Words(existing);
            names.UnionWith(EditorBuiltinCatalog.Entries.Keys);
            // Arrays are now literals, not newArray/newMatrix helper calls.
            names.ExceptWith(new[] { "newArray", "newNDArray", "newMatrix", "matrixGet", "matrixSet",
                "matrixRows", "matrixCols", "matrixAdd", "matrixSub", "matrixMul", "matrixTranspose" });
            return names;
        }

        public Editor()
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            settings.Load();
            language = Languages.Contains(settings.Language) ? settings.Language : "uk";
            currentTheme = settings.SelectedTheme();
            BackColor = currentTheme[ThemeColor.Panel];
            ForeColor = currentTheme[ThemeColor.Foreground];
            HandleCreated += (s, e) => EditorChrome.ApplyCaption(this, currentTheme);
            Font = new Font("Segoe UI", 9F);
            menu.Font = toolbar.Font = status.Font = Font;
            Text = "STL Editor";
            Icon = Resource.stl_black_pic;
            MinimumSize = new Size(700, 430);
            Size = new Size(settings.WindowWidth, settings.WindowHeight);
            StartPosition = FormStartPosition.CenterScreen;
            BuildMenus();

            // Flat menu, toolbar and workspace; each region takes its theme color.
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = Padding.Empty, Padding = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            menu.Dock = toolbar.Dock = status.Dock = DockStyle.Fill;
            menu.Margin = toolbar.Margin = status.Margin = mainSplit.Margin = Padding.Empty;
            menu.Padding = new Padding(6, 2, 6, 1);
            toolbar.Padding = new Padding(6, 2, 8, 3);
            status.Padding = new Padding(8, 3, 8, 3);
            status.SizingGrip = false;
            MainMenuStrip = menu;
            status.Items.AddRange(new ToolStripItem[] { state, caret });
            layout.Controls.Add(menu, 0, 0);
            layout.Controls.Add(toolbar, 0, 1);
            layout.Controls.Add(mainSplit, 0, 2);
            layout.Controls.Add(status, 0, 3);
            Controls.Add(layout);

            var projectLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, Padding = Padding.Empty };
            projectLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            projectLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            projectLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            projectHeader.Dock = DockStyle.Fill;
            projectHeader.Height = 38;
            projectHeader.Padding = new Padding(12, 0, 0, 0);
            projectHeader.Margin = projectTree.Margin = Padding.Empty;
            projectTree.BorderStyle = BorderStyle.None;
            projectTree.ShowLines = false;
            projectTree.ShowNodeToolTips = true;
            projectTree.FullRowSelect = true;
            projectTree.ItemHeight = 24;
            projectLayout.Controls.Add(projectHeader, 0, 0);
            projectLayout.Controls.Add(projectTree, 0, 1);
            mainSplit.Panel1.Controls.Add(projectLayout);
            mainSplit.Panel2.Controls.Add(editorSplit);
            editorSplit.Panel1.Controls.Add(tabs);
            editorSplit.Panel2.Controls.Add(results);
            inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            inputRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            input.Dock = DockStyle.None;
            input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            input.Margin = new Padding(3, 0, 6, 0);
            inputRow.Controls.Add(input, 0, 0);
            inputRow.Controls.Add(send, 1, 0);
            outputPage.Controls.Add(outputBox); outputPage.Controls.Add(inputRow);
            errorsPage.Controls.Add(errors);
            results.AddPage(outputPage); results.AddPage(errorsPage);
            tabs.StyleMenu = results.StyleMenu = PaintStrip;
            tabs.SelectedIndexChanged += (s, e) => UpdateTitle();
            tabs.CloseRequested += page => Guard(() => CloseDocument(page.Tag as Document));
            tabs.MouseSelected += page => { var document = page.Tag as Document; if (document != null) document.Code.Focus(); };
            projectTree.NodeMouseDoubleClick += (s, e) => { string p = e.Node.Tag as string; if (IsTextFile(p)) Guard(() => OpenDocument(p)); };
            projectTree.MouseUp += ProjectTreeMenu;
            errors.DoubleClick += (s, e) => NavigateDiagnostic();
            send.Click += async (s, e) => await SendInput();
            input.KeyDown += async (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SendInput(); } };
            Load += (s, e) => { RestoreSplitters(); LoadDefault(); };
            FormClosing += ClosingEditor;
            ApplyLanguage();
            SetTheme(currentTheme, false);
            SetBusy(false);
        }

        // All menu/toolbar labels are keyed by action, not menu position.
        // For non-Ukrainian/Russian languages technical dialogs use English.
        private string L(string variants)
        {
            string[] parts = variants.Split('|');
            int index = Array.IndexOf(Languages, language);
            return parts.Length > index && index >= 0 ? parts[index] : parts.Length > 1 ? parts[1] : parts[0];
        }
        private string T(string uk, string en, string ru = null)
        { return language == "uk" ? uk : language == "ru" && ru != null ? ru : en; }
        private ToolStripMenuItem AddMenu(string names, ToolStripItemCollection parent)
        {
            var item = new ToolStripMenuItem { Padding = new Padding(7, 3, 7, 3) };
            labels[item] = names; parent.Add(item); return item;
        }
        private void Command(ToolStripItemCollection parent, string names, Action action, Keys shortcut = Keys.None, bool idle = false, bool stop = false)
        {
            var item = AddMenu(names, parent);
            item.ShortcutKeys = shortcut;
            item.Click += (s, e) => Guard(action);
            if (idle) idleCommands.Add(item);
            if (stop) stopCommands.Add(item);
        }
        private void Tool(string names, Action action, bool idle = false, bool stop = false)
        {
            var button = new ToolStripButton { DisplayStyle = ToolStripItemDisplayStyle.Text, Padding = new Padding(9, 4, 9, 4),
                Margin = new Padding(2, 1, 2, 1) };
            labels[button] = names;
            button.Click += (s, e) => Guard(action);
            toolbar.Items.Add(button);
            if (idle) idleCommands.Add(button);
            if (stop) stopCommands.Add(button);
        }
        private static void Sep(ToolStripItemCollection items) { items.Add(new ToolStripSeparator()); }
        private void BuildMenus()
        {
            var f = AddMenu("Файл|File|Файл|Datei|Archivo|Fichier", menu.Items).DropDownItems;
            Command(f, "Новий файл|New file|Новый файл|Neue Datei|Nuevo archivo|Nouveau fichier", () => NewDocument(), Keys.Control | Keys.N);
            Command(f, "Відкрити…|Open…|Открыть…|Öffnen…|Abrir…|Ouvrir…", OpenFile, Keys.Control | Keys.O);
            Command(f, "Зберегти|Save|Сохранить|Speichern|Guardar|Enregistrer", () => SaveDocument(Active), Keys.Control | Keys.S);
            Command(f, "Зберегти як…|Save as…|Сохранить как…|Speichern unter…|Guardar como…|Enregistrer sous…", () => SaveDocument(Active, true), Keys.Control | Keys.Shift | Keys.S);
            Command(f, "Зберегти все|Save all|Сохранить всё|Alles speichern|Guardar todo|Tout enregistrer", () => SaveAll(), Keys.Control | Keys.Alt | Keys.S);
            Command(f, "Закрити вкладку|Close tab|Закрыть вкладку|Tab schließen|Cerrar pestaña|Fermer l’onglet", () => CloseDocument(Active), Keys.Control | Keys.W);
            Sep(f); Command(f, "Вихід|Exit|Выход|Beenden|Salir|Quitter", Close);
            var e = AddMenu("Редагування|Edit|Редактирование|Bearbeiten|Editar|Édition", menu.Items).DropDownItems;
            Command(e, "Скасувати|Undo|Отменить|Rückgängig|Deshacer|Annuler", () => { if (codeBox != null && codeBox.ContainsFocus) codeBox.Undo(); else if (input.Focused) input.Undo(); }, Keys.Control | Keys.Z);
            Command(e, "Повторити|Redo|Повторить|Wiederholen|Rehacer|Rétablir", () => { if (codeBox != null && codeBox.ContainsFocus) codeBox.Redo(); }, Keys.Control | Keys.Y);
            Sep(e);
            Command(e, "Вирізати|Cut|Вырезать|Ausschneiden|Cortar|Couper", () => { if (input.Focused) input.Cut(); else if (codeBox != null) codeBox.Cut(); }, Keys.Control | Keys.X);
            Command(e, "Копіювати|Copy|Копировать|Kopieren|Copiar|Copier", () => { if (input.Focused) input.Copy(); else if (outputBox.Focused) outputBox.Copy(); else if (codeBox != null) codeBox.Copy(); }, Keys.Control | Keys.C);
            Command(e, "Вставити|Paste|Вставить|Einfügen|Pegar|Coller", () => { if (input.Focused) input.Paste(); else if (codeBox != null && !outputBox.Focused) codeBox.Paste(); }, Keys.Control | Keys.V);
            Command(e, "Виділити все|Select all|Выделить всё|Alles auswählen|Seleccionar todo|Tout sélectionner", () => { if (input.Focused) input.SelectAll(); else if (outputBox.Focused) outputBox.SelectAll(); else if (codeBox != null) codeBox.SelectAll(); }, Keys.Control | Keys.A);
            Sep(e);
            Command(e, "Пошук…|Find…|Поиск…|Suchen…|Buscar…|Rechercher…", Find, Keys.Control | Keys.F);
            Command(e, "Замінити…|Replace…|Заменить…|Ersetzen…|Reemplazar…|Remplacer…", Replace, Keys.Control | Keys.H);
            Command(e, "Прибрати кінцеві пробіли|Trim trailing spaces|Удалить конечные пробелы|Zeilenenden bereinigen|Quitar espacios finales|Nettoyer les fins de ligne", FormatCode, Keys.Control | Keys.K);
            var p = AddMenu("Проєкт|Project|Проект|Projekt|Proyecto|Projet", menu.Items).DropDownItems;
            Command(p, "Створити…|Create…|Создать…|Erstellen…|Crear…|Créer…", CreateProject, idle: true);
            Command(p, "Відкрити…|Open…|Открыть…|Öffnen…|Abrir…|Ouvrir…", OpenProject, idle: true);
            Command(p, "Закрити|Close|Закрыть|Schließen|Cerrar|Fermer", CloseProject, idle: true);
            Command(p, "Зберегти проєкт|Save project|Сохранить проект|Projekt speichern|Guardar proyecto|Enregistrer le projet", SaveProject);
            Command(p, "Новий файл…|New file…|Новый файл…|Neue Datei…|Nuevo archivo…|Nouveau fichier…", () => WithNode(CreateProjectFile), idle: true);
            Command(p, "Нова папка…|New folder…|Новая папка…|Neuer Ordner…|Nueva carpeta…|Nouveau dossier…", () => WithNode(CreateFolder), idle: true);
            Command(p, "Зробити точкою входу|Set entry file|Назначить входной файл|Startdatei setzen|Definir entrada|Définir l’entrée", () => WithNode(SetEntry), idle: true);
            Command(p, "Оновити дерево|Refresh tree|Обновить дерево|Baum aktualisieren|Actualizar árbol|Actualiser l’arbre", RefreshTree, idle: true);
            Sep(p);
            Command(p, "Імпорт…|Import…|Импорт…|Importieren…|Importar…|Importer…", () => TransferProject(true), idle: true);
            Command(p, "Експорт…|Export…|Экспорт…|Exportieren…|Exportar…|Exporter…", () => TransferProject(false), idle: true);
            var b = AddMenu("Збірка|Build|Сборка|Erstellen|Compilar|Compiler", menu.Items).DropDownItems;
            Command(b, "Зібрати проєкт / файл…|Build project / file…|Собрать проект / файл…|Projekt / Datei erstellen…|Compilar proyecto / archivo…|Compiler projet / fichier…", () => Build(true, false), Keys.F6, true);
            Command(b, "Зібрати поточний файл…|Build current file…|Собрать текущий файл…|Aktuelle Datei erstellen…|Compilar archivo actual…|Compiler le fichier actif…", () => Build(false, false), idle: true);
            Command(b, "Перевірити синтаксис|Check syntax|Проверить синтаксис|Syntax prüfen|Comprobar sintaxis|Vérifier la syntaxe", CheckSyntax, Keys.F7, true);
            var r = AddMenu("Запуск|Run|Запуск|Start|Ejecutar|Exécuter", menu.Items).DropDownItems;
            Command(r, "Запустити проєкт / файл|Run project / file|Запустить проект / файл|Projekt / Datei starten|Ejecutar proyecto / archivo|Exécuter projet / fichier", () => RunInterpreter(true), Keys.F5, true);
            Command(r, "Запустити поточний файл|Run current file|Запустить текущий файл|Aktuelle Datei starten|Ejecutar archivo actual|Exécuter le fichier actif", () => RunInterpreter(false), Keys.Control | Keys.F5, true);
            Command(r, "Зібрати й запустити EXE…|Build and run EXE…|Собрать и запустить EXE…|EXE erstellen und starten…|Compilar y ejecutar EXE…|Compiler et lancer EXE…", () => Build(true, true), Keys.Shift | Keys.F5, true);
            Command(r, "Зупинити|Stop|Остановить|Stopp|Detener|Arrêter", StopExecution, Keys.Control | Keys.Shift | Keys.F5, stop: true);
            var v = AddMenu("Вигляд|View|Вид|Ansicht|Vista|Affichage", menu.Items).DropDownItems;
            var themes = AddMenu("Теми|Themes|Темы|Designs|Temas|Thèmes", v).DropDownItems;
            themeChoices = AddMenu("Обрати тему|Select theme|Выбрать тему|Design auswählen|Elegir tema|Choisir un thème", themes);
            Sep(themes);
            Command(themes, "Створити власну…|Create custom…|Создать свою…|Eigenes erstellen…|Crear personalizado…|Créer un thème…", () => CustomizeTheme(false));
            editThemeCommand = AddMenu("Редагувати поточну…|Edit current…|Редактировать текущую…|Aktuelles bearbeiten…|Editar actual…|Modifier le thème…", themes);
            editThemeCommand.Click += (s, a) => Guard(() => CustomizeTheme(true));
            deleteThemeCommand = AddMenu("Видалити поточну|Delete current|Удалить текущую|Aktuelles löschen|Eliminar actual|Supprimer le thème", themes);
            deleteThemeCommand.Click += (s, a) => Guard(DeleteCustomTheme);
            Command(v, "Дерево проєкту|Project tree|Дерево проекта|Projektbaum|Árbol del proyecto|Arbre du projet", () => mainSplit.Panel1Collapsed = !mainSplit.Panel1Collapsed);
            Command(v, "Панель результатів|Results panel|Панель результатов|Ergebnisfenster|Panel de resultados|Panneau des résultats", () => editorSplit.Panel2Collapsed = !editorSplit.Panel2Collapsed);
            var lang = AddMenu("Мова|Language|Язык|Sprache|Idioma|Langue", v).DropDownItems;
            string[] names = { "Українська", "English", "Русский", "Deutsch", "Español", "Français" };
            for (int i = 0; i < Languages.Length; i++) { string choice = Languages[i]; Command(lang, names[i], () => { language = choice; ApplyLanguage(); }); }
            var h = AddMenu("Довідка|Help|Справка|Hilfe|Ayuda|Aide", menu.Items).DropDownItems;
            Command(h, "Про STL|About STL|О STL|Über STL|Acerca de STL|À propos de STL", () => { using (var about = new AboutBox()) about.ShowDialog(this); });
            toolbar.GripStyle = ToolStripGripStyle.Hidden;
            Tool("Новий|New|Новый|Neu|Nuevo|Nouveau", () => NewDocument());
            Tool("Зберегти|Save|Сохранить|Speichern|Guardar|Enregistrer", () => SaveDocument(Active));
            Tool("▶ Запуск|▶ Run|▶ Запуск|▶ Start|▶ Ejecutar|▶ Exécuter", () => RunInterpreter(true), true);
            Tool("■ Стоп|■ Stop|■ Стоп|■ Stopp|■ Detener|■ Arrêter", StopExecution, stop: true);
            Tool("Збірка|Build|Сборка|Erstellen|Compilar|Compiler", () => Build(true, false), true);
            // There is only one compiler backend; show it as plain text, not a disabled Windows combo box.
            compiler.Padding = new Padding(10, 0, 6, 0);
            toolbar.Items.Add(compiler);
        }

        private void ApplyLanguage()
        {
            foreach (var pair in labels) pair.Key.Text = L(pair.Value);
            RefreshThemeMenu();
            projectHeader.Text = L("ПРОЄКТ|PROJECT|ПРОЕКТ|PROJEKT|PROYECTO|PROJET");
            outputPage.Text = L("Вивід / введення|Output / input|Вывод / ввод|Ausgabe / Eingabe|Salida / entrada|Sortie / entrée");
            errorsPage.Text = L("Помилки|Errors|Ошибки|Fehler|Errores|Erreurs");
            tabs.OverflowLabel = results.OverflowLabel = L("Усі вкладки|All tabs|Все вкладки|Alle Tabs|Todas las pestañas|Tous les onglets");
            tabs.CloseLabel = L("Закрити вкладку|Close tab|Закрыть вкладку|Tab schließen|Cerrar pestaña|Fermer l’onglet");
            send.Text = L("Надіслати|Send|Отправить|Senden|Enviar|Envoyer");
            foreach (Document d in documents) UpdateDocument(d);
            UpdateTitle();
            if (!busy) state.Text = T("Готово", "Ready", "Готово");
        }

        private void Guard(Action action)
        {
            try { action(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, T("Помилка", "Error", "Ошибка"), MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }

        private void RestoreSplitters()
        {
            if (mainSplit.Width > 360) { mainSplit.Panel1MinSize = 120; mainSplit.Panel2MinSize = 220; mainSplit.SplitterDistance = Math.Max(120, Math.Min(settings.ProjectWidth, mainSplit.Width - mainSplit.SplitterWidth - 220)); }
            if (editorSplit.Height > 260) { editorSplit.Panel1MinSize = 100; editorSplit.Panel2MinSize = 100; editorSplit.SplitterDistance = Math.Max(100, Math.Min(settings.EditorHeight, editorSplit.Height - editorSplit.SplitterWidth - 100)); }
        }
        private void LoadDefault()
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            if (projectService.IsProject(root)) Guard(() => LoadProject(root));
            if (documents.Count == 0)
            {
                string path = Path.Combine(root, "test.stl");
                if (File.Exists(path)) OpenDocument(path); else NewDocument();
            }
        }
        private void ClosingEditor(object sender, FormClosingEventArgs e)
        {
            if (busy) { e.Cancel = true; MessageBox.Show(this, T("Спочатку зупини виконання або дочекайся завершення збірки.", "Stop execution or wait for the build to finish.")); return; }
            try { if (!ConfirmDocuments(documents.ToArray())) { e.Cancel = true; return; } }
            catch (Exception ex) { e.Cancel = true; MessageBox.Show(this, ex.Message); return; }
            SaveEditorSettings();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.Tab) || keyData == (Keys.Control | Keys.Shift | Keys.Tab))
            {
                tabs.SelectRelative((keyData & Keys.Shift) != 0 ? -1 : 1);
                if (codeBox != null) codeBox.Focus();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void NewDocument() { AddDocument(null, ""); }
        private Document AddDocument(string path, string text)
        {
            var d = new Document { Path = path, SavedText = text, Page = new EditorTabPage() };
            d.Code = new Scintilla { Dock = DockStyle.Fill, TabWidth = 4, UseTabs = true, WrapMode = WrapMode.None, Lexer = ScintillaNET.Lexer.Null, Text = text };
            d.Code.Margins[0].Type = MarginType.Number;
            d.Code.Margins[0].Width = 48;
            d.Code.AutoCIgnoreCase = false; d.Code.AutoCMaxHeight = 12;
            d.Code.MouseDwellTime = 550;
            d.Page.Tag = d; d.Page.Controls.Add(d.Code);
            documents.Add(d); tabs.AddPage(d.Page);
            d.Page.BackColor = currentTheme[ThemeColor.Background]; d.Page.ForeColor = currentTheme[ThemeColor.Foreground];
            ConfigureStyles(d.Code, currentTheme); Highlight(d.Code);
            d.HighlightTimer = new Timer { Interval = 120 };
            d.HighlightTimer.Tick += (s, e) => { d.HighlightTimer.Stop(); if (!d.Code.IsDisposed) Highlight(d.Code); };
            d.Code.TextChanged += (s, e) =>
            {
                d.Help = null; d.TipCaret = -1; d.TipDismissed = false;
                d.HighlightTimer.Stop(); d.HighlightTimer.Start(); UpdateDocument(d);
            };
            d.Page.Disposed += (s, e) => { d.HighlightTimer.Stop(); d.HighlightTimer.Dispose(); };
            d.Code.UpdateUI += (s, e) => { if (Active == d) { UpdateCaret(); UpdateSignature(d); } };
            d.Code.CharAdded += (s, e) =>
            {
                if (char.IsLetterOrDigit((char)e.Char) || e.Char == '_') Complete(d, false);
                UpdateSignature(d);
            };
            d.Code.DwellStart += (s, e) => ShowHoverHelp(d, e.Position);
            d.Code.DwellEnd += (s, e) => { if (d.HoverTip) CloseTip(d); };
            d.Code.LostFocus += (s, e) => { CloseTip(d); d.TipCaret = -1; };
            d.Code.KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.Space)
                {
                    if (e.Shift) { d.Code.AutoCCancel(); UpdateSignature(d, true); }
                    else Complete(d, true);
                    e.SuppressKeyPress = true;
                }
                else if (e.KeyCode == Keys.Escape && !d.Code.AutoCActive && d.Code.CallTipActive)
                {
                    CloseTip(d); d.TipDismissed = true; d.TipCaret = d.Code.CurrentPosition;
                    e.SuppressKeyPress = true;
                }
            };
            tabs.SelectedTab = d.Page; UpdateDocument(d); d.Code.Focus(); return d;
        }
        private Document OpenDocument(string path)
        {
            path = Path.GetFullPath(path);
            Document d = documents.FirstOrDefault(x => SamePath(x.Path, path));
            if (d != null) { tabs.SelectedTab = d.Page; return d; }
            return AddDocument(path, sourceFileService.Read(path));
        }
        private void OpenFile()
        {
            using (var dialog = new OpenFileDialog { Filter = "STL / text (*.stl;*.txt)|*.stl;*.txt|All files (*.*)|*.*" })
                if (dialog.ShowDialog(this) == DialogResult.OK) OpenDocument(dialog.FileName);
        }
        private static bool SamePath(string a, string b) { return a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        private static bool Within(string path, string root)
        { return path != null && root != null && (SamePath(path, root) || path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)); }
        private bool SaveDocument(Document d, bool saveAs = false)
        {
            if (d == null) return true;
            string path = d.Path;
            if (path == null || saveAs)
            {
                using (var dialog = new SaveFileDialog { Filter = "STL (*.stl)|*.stl|Text (*.txt)|*.txt|All files (*.*)|*.*", DefaultExt = "stl", FileName = path == null ? "main.stl" : Path.GetFileName(path) })
                {
                    if (projectDirectory != null) dialog.InitialDirectory = projectDirectory;
                    if (dialog.ShowDialog(this) != DialogResult.OK) return false;
                    path = Path.GetFullPath(dialog.FileName);
                }
            }
            if (documents.Any(x => x != d && SamePath(x.Path, path))) { MessageBox.Show(this, T("Цей файл вже відкрито.", "This file is already open.")); return false; }
            sourceFileService.Write(path, d.Code.Text); d.Path = path; d.SavedText = d.Code.Text;
            UpdateDocument(d);
            if (Within(path, projectDirectory)) RefreshTree();
            return true;
        }
        private bool SaveAll() { foreach (Document d in documents.ToArray()) if (d.Dirty && !SaveDocument(d)) return false; return true; }
        private bool ConfirmDocuments(IEnumerable<Document> list)
        {
            foreach (Document d in list)
            {
                if (!d.Dirty) continue;
                tabs.SelectedTab = d.Page;
                DialogResult answer = MessageBox.Show(this, T("Зберегти зміни?", "Save changes?", "Сохранить изменения?") + "\n" + d.Page.Text, "STL", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (answer == DialogResult.Cancel || (answer == DialogResult.Yes && !SaveDocument(d))) return false;
            }
            return true;
        }
        private void RemoveDocument(Document d) { documents.Remove(d); tabs.RemovePage(d.Page); d.Page.Dispose(); UpdateTitle(); }
        private void CloseDocument(Document d) { if (d != null && ConfirmDocuments(new[] { d })) RemoveDocument(d); }
        private void UpdateDocument(Document d)
        {
            d.Page.Text = (d.Path == null ? T("Без назви", "Untitled", "Без имени") : Path.GetFileName(d.Path)) + (d.Dirty ? " *" : "");
            d.Page.ToolTipText = d.Path ?? "";
            UpdateTitle();
        }
        private void UpdateTitle()
        {
            Text = "STL Editor" + (projectDirectory == null ? "" : " — " + Path.GetFileName(projectDirectory)) + (Active == null ? "" : " — " + Active.Page.Text);
            UpdateCaret();
        }
        private void UpdateCaret()
        {
            Scintilla c = codeBox;
            caret.Text = c == null ? "" : L("Рядок|Line|Строка|Zeile|Línea|Ligne") + " " + (c.LineFromPosition(c.CurrentPosition) + 1) + ", " + L("стовпець|column|столбец|Spalte|columna|colonne") + " " + (c.CurrentPosition - c.Lines[c.LineFromPosition(c.CurrentPosition)].Position + 1) + "   UTF-8";
        }

        private string PickFolder(string title)
        {
            using (var d = new FolderBrowserDialog { Description = title })
                return d.ShowDialog(this) == DialogResult.OK ? Path.GetFullPath(d.SelectedPath) : null;
        }
        private void CreateProject()
        {
            string root = PickFolder(T("Папка нового проєкту", "New project folder"));
            if (root == null) return;
            if (!projectService.IsProject(root)) projectService.Create(root, Path.GetFileName(root));
            LoadProject(root);
        }
        private void OpenProject()
        {
            string root = PickFolder(T("Папка з .stlproj", "Folder containing .stlproj"));
            if (root != null) LoadProject(root);
        }
        private void LoadProject(string root)
        {
            ProjectInfo info = projectService.Open(root);
            string entry = projectService.GetEntryPath(info);
            if (entry != null && !Within(entry, info.Directory)) throw new InvalidDataException("Entry file is outside the project.");
            if (projectDirectory != null && !SamePath(projectDirectory, info.Directory) && !TryCloseProject()) return;
            projectDirectory = info.Directory;
            RefreshTree();
            if (entry != null && File.Exists(entry)) OpenDocument(entry);
            UpdateTitle();
        }
        private bool TryCloseProject()
        {
            var closing = documents.Where(d => Within(d.Path, projectDirectory)).ToArray();
            if (!ConfirmDocuments(closing)) return false;
            foreach (var d in closing) RemoveDocument(d);
            projectDirectory = null; RefreshTree(); UpdateTitle(); return true;
        }
        private void CloseProject() { TryCloseProject(); }
        private void SaveProject()
        {
            if (projectDirectory == null) return;
            foreach (Document d in documents.ToArray())
                if (Within(d.Path, projectDirectory) && d.Dirty && !SaveDocument(d)) return;
            state.Text = T("Проєкт збережено", "Project saved", "Проект сохранён");
        }
        private void RefreshTree()
        {
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string selected = projectTree.SelectedNode == null ? null : projectTree.SelectedNode.Tag as string;
            foreach (TreeNode existing in projectTree.Nodes) RememberExpanded(existing, expanded);
            projectTree.BeginUpdate();
            try
            {
                projectTree.Nodes.Clear();
                if (projectDirectory == null) return;
                var root = new TreeNode(Path.GetFileName(projectDirectory)) { Tag = projectDirectory };
                projectTree.Nodes.Add(root); AddNodes(root, projectDirectory); root.Expand(); RestoreNodes(root, expanded, selected);
                projectTree.TopNode = root;
            }
            finally { projectTree.EndUpdate(); }
        }
        private static void RememberExpanded(TreeNode node, HashSet<string> expanded)
        {
            if (node.IsExpanded) expanded.Add((string)node.Tag);
            foreach (TreeNode child in node.Nodes) RememberExpanded(child, expanded);
        }
        private void RestoreNodes(TreeNode node, HashSet<string> expanded, string selected)
        {
            string path = node.Tag as string;
            if (expanded.Contains(path)) node.Expand();
            if (SamePath(path, selected)) projectTree.SelectedNode = node;
            foreach (TreeNode child in node.Nodes) RestoreNodes(child, expanded, selected);
        }
        private void AddNodes(TreeNode root, string directory)
        {
            foreach (string sub in Directory.GetDirectories(directory).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                // Avoid cycles and accidental traversal outside the project.
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                if (new[] { ".git", ".vs", "bin", "obj" }.Contains(Path.GetFileName(sub))) continue;
                var node = new TreeNode(Path.GetFileName(sub)) { Tag = sub };
                root.Nodes.Add(node); AddNodes(node, sub);
            }
            foreach (string file in Directory.GetFiles(directory).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                root.Nodes.Add(new TreeNode(Path.GetFileName(file)) { Tag = file });
        }
        private static bool IsTextFile(string p)
        {
            return p != null && File.Exists(p) && (new[] { ".stl", ".txt", ".md", ".json", ".xml", ".ll", ".stlproj" }.Contains(Path.GetExtension(p).ToLowerInvariant())
                || Path.GetFileName(p) == ".stlproj");
        }
        private void WithNode(Action<string> action)
        {
            if (projectDirectory == null) { MessageBox.Show(this, T("Відкрий проєкт.", "Open a project first.")); return; }
            action((projectTree.SelectedNode == null ? null : projectTree.SelectedNode.Tag as string) ?? projectDirectory);
        }
        private void ProjectTreeMenu(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right || busy) return;
            TreeNode node = projectTree.GetNodeAt(e.Location);
            if (node == null) return;
            projectTree.SelectedNode = node; string path = node.Tag as string;
            var popup = new ContextMenuStrip();
            popup.Items.Add(L("Новий файл…|New file…|Новый файл…|Neue Datei…|Nuevo archivo…|Nouveau fichier…"), null, (s, a) => Guard(() => CreateProjectFile(path)));
            popup.Items.Add(L("Нова папка…|New folder…|Новая папка…|Neuer Ordner…|Nueva carpeta…|Nouveau dossier…"), null, (s, a) => Guard(() => CreateFolder(path)));
            popup.Items.Add(L("Зробити точкою входу|Set entry file|Назначить входной файл|Startdatei setzen|Definir entrada|Définir l’entrée"), null, (s, a) => Guard(() => SetEntry(path))).Enabled = sourceFileService.IsStlFile(path);
            popup.Items.Add(L("Перейменувати…|Rename…|Переименовать…|Umbenennen…|Renombrar…|Renommer…"), null, (s, a) => Guard(() => RenameItem(path))).Enabled = node.Parent != null;
            popup.Items.Add(L("Видалити|Delete|Удалить|Löschen|Eliminar|Supprimer"), null, (s, a) => Guard(() => DeleteItem(path))).Enabled = node.Parent != null;
            PaintStrip(popup);
            popup.Closed += (s, a) => popup.Dispose();
            popup.Show(projectTree, e.Location);
        }
        private static string ParentFolder(string p) { return Directory.Exists(p) ? p : Path.GetDirectoryName(p); }
        private static string SafeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".." || name.EndsWith(".") || name.EndsWith(" ") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("Invalid file or folder name.");
            return name;
        }
        private void CreateProjectFile(string path)
        {
            string name = Prompt(T("Ім’я нового файлу", "New file name"), "module.stl");
            if (name == null) return;
            string file = Path.Combine(ParentFolder(path), SafeName(name));
            using (new FileStream(file, FileMode.CreateNew, FileAccess.Write)) { }
            RefreshTree(); OpenDocument(file);
        }
        private void CreateFolder(string path)
        {
            string name = Prompt(T("Ім’я папки", "Folder name"), "module");
            if (name != null) { Directory.CreateDirectory(Path.Combine(ParentFolder(path), SafeName(name))); RefreshTree(); }
        }
        private void SetEntry(string path)
        {
            if (!sourceFileService.IsStlFile(path) || !File.Exists(path) || !Within(path, projectDirectory)) return;
            string manifest = Path.Combine(projectDirectory, ".stlproj");
            if (documents.Any(d => SamePath(d.Path, manifest))) { MessageBox.Show(this, T("Закрий вкладку .stlproj перед зміною точки входу.", "Close the .stlproj tab before changing the entry file.")); return; }
            var xml = System.Xml.Linq.XDocument.Load(manifest);
            xml.Root.SetElementValue("entryFile", path.Substring(projectDirectory.TrimEnd(Path.DirectorySeparatorChar).Length + 1));
            xml.Save(manifest);
            state.Text = T("Точка входу: ", "Entry file: ") + Path.GetFileName(path);
        }
        private bool ProtectedProjectItem(string path)
        {
            string entry = projectService.GetEntryPath(projectService.Open(projectDirectory));
            if (Within(entry, path) || Within(Path.Combine(projectDirectory, ".stlproj"), path))
            {
                MessageBox.Show(this, T("Не можна видалити чи перейменувати точку входу або .stlproj. Спочатку зміни точку входу.", "Cannot delete or rename the entry file or .stlproj. Change the entry file first."));
                return true;
            }
            return false;
        }
        private void RenameItem(string path)
        {
            if (ProtectedProjectItem(path)) return;
            string name = Prompt(T("Нове ім’я", "New name"), Path.GetFileName(path));
            if (name == null) return;
            string next = Path.Combine(Path.GetDirectoryName(path), SafeName(name));
            if (Directory.Exists(path)) Directory.Move(path, next); else File.Move(path, next);
            foreach (Document d in documents.Where(d => Within(d.Path, path)).ToArray()) { d.Path = next + d.Path.Substring(path.Length); UpdateDocument(d); }
            RefreshTree();
        }
        private void DeleteItem(string path)
        {
            if (ProtectedProjectItem(path)) return;
            if (MessageBox.Show(this, T("Видалити назавжди?", "Permanently delete?") + "\n" + path, "STL", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            var closing = documents.Where(d => Within(d.Path, path)).ToArray();
            if (!ConfirmDocuments(closing)) return;
            if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path);
            foreach (var d in closing) RemoveDocument(d);
            RefreshTree();
        }
        private void TransferProject(bool import)
        {
            string source = import ? PickFolder(T("Папка проєкту для імпорту", "Project folder to import")) : projectDirectory;
            if (source == null) return;
            projectService.Open(source);
            if (!import && !SaveAll()) return;
            string target = PickFolder(T("Папка призначення", "Destination folder"));
            if (target == null) return;
            string destination = Path.Combine(target, Path.GetFileName(source));
            if (Within(destination, source)) throw new IOException("Destination is inside the source project.");
            string original = destination;
            for (int i = 1; Directory.Exists(destination) || File.Exists(destination); i++) destination = original + "_" + i;
            CopyDirectory(source, destination);
            if (import) LoadProject(destination);
            state.Text = destination;
        }
        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source))
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            foreach (string dir in Directory.GetDirectories(source))
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0) CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
        private string Prompt(string title, string initial)
        {
            using (var form = new Form { Text = title, ClientSize = new Size(370, 90), StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false })
            {
                var field = new TextBox { Text = initial, Left = 12, Top = 12, Width = 346, BorderStyle = BorderStyle.None,
                    BackColor = currentTheme[ThemeColor.Background], ForeColor = currentTheme[ThemeColor.Foreground] };
                var ok = new SmoothButton { Text = "OK", Left = 193, Top = 47, Width = 80, Height = 30, DialogResult = DialogResult.OK };
                var cancel = new SmoothButton { Text = T("Скасувати", "Cancel", "Отмена"), Left = 279, Top = 47, Width = 80, Height = 30, DialogResult = DialogResult.Cancel };
                form.BackColor = currentTheme[ThemeColor.Panel]; form.ForeColor = currentTheme[ThemeColor.Foreground];
                form.HandleCreated += (s, e) => EditorChrome.ApplyCaption(form, currentTheme);
                ok.SetTheme(currentTheme); cancel.SetTheme(currentTheme);
                form.Controls.AddRange(new Control[] { field, ok, cancel }); form.AcceptButton = ok; form.CancelButton = cancel;
                ApplyNativeTheme(field);
                return form.ShowDialog(this) == DialogResult.OK ? field.Text : null;
            }
        }
        private void Find()
        {
            if (codeBox == null) return;
            string query = Prompt(T("Пошук", "Find", "Поиск"), codeBox.SelectedText);
            if (string.IsNullOrEmpty(query)) return;
            int index = codeBox.Text.IndexOf(query, codeBox.SelectionEnd, StringComparison.OrdinalIgnoreCase);
            if (index < 0) index = codeBox.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index < 0) { state.Text = T("Не знайдено", "Not found"); return; }
            codeBox.SetSelection(index + query.Length, index); codeBox.ScrollCaret(); codeBox.Focus();
        }
        private void Replace()
        {
            if (codeBox == null) return;
            string from = Prompt(T("Знайти", "Find"), codeBox.SelectedText);
            if (string.IsNullOrEmpty(from)) return;
            string to = Prompt(T("Замінити на", "Replace with"), "");
            if (to == null) return;
            string text = codeBox.Text;
            int count = Regex.Matches(text, Regex.Escape(from)).Count;
            if (count == 0) return;
            if (MessageBox.Show(this, T("Замінити всі входження: ", "Replace all occurrences: ") + count + "?", "STL", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            codeBox.BeginUndoAction(); try { codeBox.SelectAll(); codeBox.ReplaceSelection(text.Replace(from, to)); } finally { codeBox.EndUndoAction(); }
        }
        private void FormatCode()
        {
            if (codeBox == null) return;
            // Preserve string and block-comment contents, including multiline literals.
            string text = codeBox.Text;
            var protectedRanges = Tokens.Matches(text).Cast<Match>().Where(m => m.Groups["str"].Success || m.Groups["comment"].Success && m.Value.StartsWith("/*", StringComparison.Ordinal)).ToArray();
            string formatted = Regex.Replace(text, @"[ \t]+(?=\r?$)", m => protectedRanges.Any(r => m.Index >= r.Index && m.Index < r.Index + r.Length) ? m.Value : "", RegexOptions.Multiline);
            if (formatted != text) { codeBox.BeginUndoAction(); try { codeBox.SelectAll(); codeBox.ReplaceSelection(formatted); } finally { codeBox.EndUndoAction(); } }
        }

        private Document Target(bool project)
        {
            if (!project || projectDirectory == null) return Active;
            string entry = projectService.GetEntryPath(projectService.Open(projectDirectory));
            if (entry == null || !Within(entry, projectDirectory) || !File.Exists(entry)) throw new IOException("Project entry file is missing or invalid.");
            return OpenDocument(entry);
        }
        private string BaseDirectory(Document d)
        { return Within(d.Path, projectDirectory) ? projectDirectory : d.Path == null ? AppDomain.CurrentDomain.BaseDirectory : Path.GetDirectoryName(d.Path); }
        private bool SaveDependencies(Document active)
        {
            string root = BaseDirectory(active);
            foreach (Document d in documents.ToArray())
                if (d != active && d.Dirty && Within(d.Path, root) && !SaveDocument(d)) return false;
            return true;
        }
        private void ResetResults()
        { outputBox.Clear(); errors.Items.Clear(); editorSplit.Panel2Collapsed = false; results.SelectedTab = outputPage; }
        private void Report(Exception ex, Document d)
        {
            var problem = new Diagnostic { Message = ex.Message, Path = d == null ? null : d.Path, Document = d };
            var stl = ex as StlException;
            if (stl != null) { problem.Path = stl.SourceFile ?? problem.Path; problem.Position = stl.Position; }
            var compile = ex as CompilerException;
            if (compile != null) problem.Line = compile.Line;
            problem.Message = (problem.Path == null ? "" : Path.GetFileName(problem.Path) + ": ") + (problem.Line > 0 ? problem.Line + ": " : "") + ex.Message;
            errors.Items.Add(problem); results.SelectedTab = errorsPage; outputBox.AppendText(ex + Environment.NewLine);
        }
        private void NavigateDiagnostic()
        {
            var error = errors.SelectedItem as Diagnostic;
            if (error == null || (error.Position < 0 && error.Line <= 0)) return;
            Guard(() =>
            {
                Document d = error.Document != null && documents.Contains(error.Document) && (error.Path == null || SamePath(error.Document.Path, error.Path)) ? error.Document : null;
                if (d == null && error.Path != null && File.Exists(error.Path)) d = OpenDocument(error.Path);
                if (d == null) return;
                tabs.SelectedTab = d.Page;
                int pos = error.Position >= 0 ? Math.Min(d.Code.TextLength, error.Position) : d.Code.Lines[Math.Min(d.Code.Lines.Count - 1, error.Line - 1)].Position;
                d.Code.SetSelection(pos, pos); d.Code.ScrollCaret(); d.Code.Focus();
            });
        }
        private void CheckSyntax()
        {
            if (busy || Active == null) return;
            ResetResults();
            try
            {
                new STL.Parser.Parser(new STL.Parser.Lexer(codeBox.Text, Active.Path).Tokenize(), Active.Path).Parse();
                outputBox.Text = T("Синтаксис: помилок не знайдено.", "Syntax check passed.");
            }
            catch (Exception ex) { Report(ex, Active); }
        }
        private async void Build(bool project, bool run)
        {
            if (busy) return;
            Document d = null;
            try
            {
                d = Target(project);
                if (d == null || (d.Path == null && !SaveDocument(d)) || !SaveDependencies(d)) return;
                string destination;
                using (var dialog = new SaveFileDialog { Filter = "Executable (*.exe)|*.exe", DefaultExt = "exe", FileName = Path.GetFileNameWithoutExtension(d.Path) + ".exe", InitialDirectory = Path.GetDirectoryName(d.Path) })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    destination = dialog.FileName;
                }
                if (!string.Equals(Path.GetExtension(destination), ".exe", StringComparison.OrdinalIgnoreCase)) throw new IOException("Use the selected output extension.");
                if (SamePath(destination, d.Path) || SamePath(destination, Application.ExecutablePath) || documents.Any(x => SamePath(x.Path, destination))) throw new IOException("Choose a separate output file.");
                string source = d.Code.Text, root = BaseDirectory(d), path = d.Path;
                ResetResults(); SetBusy(true); state.Text = T("Збірка…", "Building…");
                await Task.Run(() => STL.Compiler.Native.NativeCompiler.CompileToFileInProject(source, destination, root, path));
                outputBox.AppendText(T("Збірка успішна: ", "Build succeeded: ") + destination + Environment.NewLine);
                if (run) await RunProcess(destination, "", root, d);
                else state.Text = T("Збірку завершено", "Build completed");
            }
            catch (Exception ex) { Report(ex, d); state.Text = T("Помилка збірки", "Build failed"); }
            finally { SetBusy(false); }
        }
        private async void RunInterpreter(bool project)
        {
            if (busy) return;
            Document d = null; string snapshot = null;
            try
            {
                d = Target(project);
                if (d == null) return;
                // Save modified imported files; the active source is sent as a snapshot.
                if (!SaveDependencies(d)) return;
                snapshot = Path.Combine(Path.GetTempPath(), "stl-editor-" + Guid.NewGuid().ToString("N") + ".stl");
                File.WriteAllText(snapshot, d.Code.Text, new UTF8Encoding(false));
                string root = BaseDirectory(d);
                string args = "--stl-editor-worker " + Encode(snapshot) + " " + Encode(root) + " " + Encode(d.Path ?? "");
                ResetResults(); SetBusy(true);
                await RunProcess(Application.ExecutablePath, args, root, d);
            }
            catch (Exception ex) { Report(ex, d); state.Text = T("Помилка виконання", "Execution failed"); }
            finally
            {
                if (snapshot != null) { try { File.Delete(snapshot); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
                SetBusy(false);
            }
        }
        private static string Encode(string value) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(value.Length == 0 ? "\0" : value)); }
        private async Task RunProcess(string executable, string arguments, string directory, Document document)
        {
            stopRequested = false;
            var info = new ProcessStartInfo
            {
                FileName = executable, Arguments = arguments, WorkingDirectory = directory,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            using (var process = new Process { StartInfo = info })
            {
                if (!process.Start()) throw new InvalidOperationException("Process did not start.");
                activeProcess = process; UpdateRunControls(); state.Text = T("Виконання…", "Running…");
                try
                {
                    // Drain both pipes concurrently, including write() output without a newline.
                    var stderr = new StringBuilder();
                    Task stdoutTask = Pump(process.StandardOutput, null);
                    Task stderrTask = Pump(process.StandardError, stderr);
                    await Task.Run(() => process.WaitForExit());
                    await Task.WhenAll(stdoutTask, stderrTask);
                    string message = stopRequested ? T("Зупинено користувачем", "Stopped by user") : T("Код завершення: ", "Exit code: ") + process.ExitCode;
                    outputBox.AppendText(Environment.NewLine + message + Environment.NewLine); state.Text = message;
                    if (!stopRequested && process.ExitCode != 0)
                    {
                        string error = stderr.ToString().Trim();
                        var diagnostic = new Diagnostic { Document = document, Path = document == null ? null : document.Path,
                            Message = error.Length == 0 ? message : error.Replace("\r", " ").Replace("\n", " ") };
                        Match location = Regex.Match(error, @"^(?:Lexical|Syntax|Runtime|File|Import|Access) error(?: \[(?<file>[^\r\n]*?)\])? at position (?<pos>\d+):", RegexOptions.Multiline);
                        int position;
                        if (location.Success && int.TryParse(location.Groups["pos"].Value, out position))
                        {
                            diagnostic.Position = position;
                            if (location.Groups["file"].Success) diagnostic.Path = location.Groups["file"].Value;
                        }
                        errors.Items.Add(diagnostic);
                        results.SelectedTab = errorsPage;
                    }
                }
                finally { activeProcess = null; UpdateRunControls(); }
            }
        }
        private async Task Pump(StreamReader reader, StringBuilder diagnostic)
        {
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length)) != 0)
            {
                string chunk = new string(buffer, 0, count);
                if (diagnostic != null && diagnostic.Length < 16000) diagnostic.Append(chunk);
                // Bound retained output so an infinite printing loop cannot exhaust UI memory.
                if (outputBox.TextLength > 500000) { outputBox.Text = outputBox.Text.Substring(100000); outputBox.SelectionStart = outputBox.TextLength; }
                outputBox.AppendText(chunk);
                await Task.Yield();
            }
        }
        private void StopExecution()
        {
            Process process = activeProcess;
            if (process == null || process.HasExited) return;
            try { process.Kill(); stopRequested = true; state.Text = T("Зупинка…", "Stopping…"); }
            catch (InvalidOperationException) { if (!process.HasExited) throw; }
        }
        private async Task SendInput()
        {
            Process p = activeProcess;
            if (p == null || p.HasExited || !send.Enabled) return;
            string text = input.Text; input.Clear(); send.Enabled = false;
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text + Environment.NewLine);
                await p.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length);
                await p.StandardInput.BaseStream.FlushAsync();
            }
            catch (Exception ex) { state.Text = ex.Message; }
            finally { UpdateRunControls(); }
        }
        private void SetBusy(bool value)
        {
            busy = value;
            foreach (ToolStripItem item in idleCommands) item.Enabled = !busy;
            UpdateRunControls();
        }
        private void UpdateRunControls()
        {
            bool running = activeProcess != null;
            foreach (ToolStripItem item in stopCommands) item.Enabled = running;
            input.Enabled = send.Enabled = running;
        }

        private EditorLanguageHelp HelpFor(Document d)
        {
            if (d.Code.TextLength > EditorLanguageHelp.MaxSourceLength) return null;
            if (d.Help == null) d.Help = new EditorLanguageHelp(d.Code.Text, Tokens);
            return d.Help;
        }

        private void Complete(Document d, bool force)
        {
            Scintilla c = d.Code;
            int end = c.CurrentPosition, start = c.WordStartPosition(end, true);
            if (!force && end == start) return;
            EditorLanguageHelp help = HelpFor(d);
            if (help == null || help.IsLiteralOrComment(end)) { c.AutoCCancel(); return; }
            string prefix = c.GetTextRange(start, end - start);
            var candidates = new HashSet<string>(KeywordSet, StringComparer.Ordinal);
            candidates.UnionWith(TypeSet); candidates.UnionWith(BuiltinSet); candidates.UnionWith(Words("pi e zero"));
            candidates.UnionWith(help.SourceWords); candidates.UnionWith(help.ContextualWords(start));
            var matches = candidates.Where(x => x.StartsWith(prefix, StringComparison.Ordinal) && x != prefix)
                .OrderBy(x => x, StringComparer.Ordinal).Take(200).ToArray();
            if (matches.Length > 0)
            {
                CloseTip(d);
                c.AutoCShow(end - start, string.Join(" ", matches));
            }
            else c.AutoCCancel();
        }

        private static void CloseTip(Document d)
        {
            if (d.Code.CallTipActive) d.Code.CallTipCancel();
            d.OpenSignature = null; d.TipAnchor = -1; d.TipArgument = -1; d.HoverTip = false;
        }

        private void UpdateSignature(Document d, bool force = false)
        {
            Scintilla c = d.Code;
            if (Active != d || !c.Focused || c.AutoCActive) { CloseTip(d); d.TipCaret = -1; return; }
            int caret = c.CurrentPosition;
            if (!force && caret == d.TipCaret)
            {
                if (d.TipDismissed || d.HoverTip || c.CallTipActive || d.OpenSignature == null) return;
            }
            if (force || caret != d.TipCaret) d.TipDismissed = false;
            if (d.TipDismissed) return;
            d.TipCaret = caret;
            int anchor = caret, argument = -1;
            EditorLanguageHelp help = HelpFor(d);
            EditorSignature signature = help == null ? null : help.CallAt(caret, out anchor, out argument);
            if (signature == null) { CloseTip(d); return; }
            // Call tips and completion lists share Scintilla's popup area.
            // Keep the popup at the beginning of the active line of a multiline call.
            anchor = Math.Max(anchor, c.Lines[c.LineFromPosition(caret)].Position);
            if (!c.CallTipActive || d.OpenSignature != signature || d.HoverTip || d.TipAnchor != anchor || d.TipArgument != argument)
            {
                c.CallTipShow(anchor, signature.Text + signature.ParameterNote(argument));
                d.OpenSignature = signature; d.TipAnchor = anchor; d.TipArgument = argument; d.HoverTip = false;
            }
            int start, end;
            signature.Highlight(argument, out start, out end);
            c.CallTipSetHlt(start, end);
        }

        private void ShowHoverHelp(Document d, int position)
        {
            Scintilla c = d.Code;
            if (position < 0 || Active != d || !c.Focused || c.AutoCActive || c.CallTipActive) return;
            EditorLanguageHelp help = HelpFor(d);
            if (help == null) return;
            int anchor;
            EditorSignature signature = help.Hover(position, out anchor);
            if (signature == null) return;
            c.CallTipShow(anchor, signature.Text);
            d.OpenSignature = signature; d.TipAnchor = anchor; d.HoverTip = true;
        }

        private void Highlight(Scintilla c)
        {
            c.StartStyling(0); c.SetStyling(c.TextLength, 0);
            var context = new EditorLexicalContext();
            foreach (Match m in Tokens.Matches(c.Text))
            {
                bool contextualKeyword = context.Read(m);
                int style = m.Groups["comment"].Success ? 4 : m.Groups["str"].Success ? 3 : m.Groups["num"].Success ? 2 :
                    m.Groups["op"].Success ? 5 : (m.Groups["reg"].Success || TypeSet.Contains(m.Value)) ? 6 : (contextualKeyword || KeywordSet.Contains(m.Value)) ? 1 : BuiltinSet.Contains(m.Value) ? 7 : 0;
                if (style != 0) { c.StartStyling(m.Index); c.SetStyling(m.Length, style); }
            }
        }
        private void SaveEditorSettings(bool showWarning = false)
        {
            Rectangle bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            settings.WindowWidth = bounds.Width; settings.WindowHeight = bounds.Height;
            if (!mainSplit.Panel1Collapsed) settings.ProjectWidth = mainSplit.SplitterDistance;
            if (!editorSplit.Panel2Collapsed) settings.EditorHeight = editorSplit.SplitterDistance;
            settings.ThemeId = currentTheme.Id;
            settings.DarkTheme = currentTheme.IsDark;
            settings.Language = language;
            if (!settings.Save() && showWarning)
                MessageBox.Show(this, T("Не вдалося зберегти налаштування. Зміни діють лише в поточному сеансі, якщо зберегти їх пізніше не вдасться.",
                    "Could not save settings. Changes apply to this session unless a later save succeeds."), "STL", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private string ThemeName(EditorTheme theme)
        {
            if (theme.Id == "light") return L("Світла|Light|Светлая|Hell|Claro|Clair");
            if (theme.Id == "dark") return L("Темна|Dark|Тёмная|Dunkel|Oscuro|Sombre");
            return theme.Name;
        }

        private void RefreshThemeMenu()
        {
            // Dynamic names are not part of the translated command dictionary.
            while (themeChoices.DropDownItems.Count > 0)
            {
                ToolStripItem item = themeChoices.DropDownItems[0];
                themeChoices.DropDownItems.RemoveAt(0);
                item.Dispose();
            }
            foreach (EditorTheme theme in settings.AllThemes())
            {
                var item = new ToolStripMenuItem(ThemeName(theme).Replace("&", "&&"))
                { Checked = theme.Id == currentTheme.Id, Tag = theme.Id, CheckOnClick = false };
                item.Click += (sender, args) => Guard(() => SetTheme(theme));
                themeChoices.DropDownItems.Add(item);
            }
            UpdateThemeMenu();
            PaintStrip(themeChoices.DropDown);
        }

        private void UpdateThemeMenu()
        {
            foreach (ToolStripMenuItem item in themeChoices.DropDownItems)
                item.Checked = (string)item.Tag == currentTheme.Id;
            editThemeCommand.Enabled = deleteThemeCommand.Enabled = currentTheme.IsCustom;
        }

        private void SetTheme(EditorTheme theme, bool persist = true)
        {
            currentTheme = theme;
            Color bg = theme[ThemeColor.Background], panel = theme[ThemeColor.Panel], fg = theme[ThemeColor.Foreground];
            BackColor = panel;
            foreach (Control c in new Control[] { projectTree, outputBox, errors, input, projectHeader,
                inputRow, mainSplit, mainSplit.Panel1, mainSplit.Panel2, editorSplit, editorSplit.Panel1, editorSplit.Panel2 })
            {
                c.BackColor = c == projectTree || c == outputBox || c == errors ? bg : panel;
                c.ForeColor = fg;
            }
            tabs.SetTheme(theme); results.SetTheme(theme);
            send.SetTheme(theme);
            PaintStrip(menu); PaintStrip(toolbar); PaintStrip(status);
            compiler.ForeColor = EditorChrome.Mix(panel, fg, .72f);
            outputBox.BorderStyle = input.BorderStyle = errors.BorderStyle = BorderStyle.None;
            ApplyNativeTheme(projectTree); ApplyNativeTheme(outputBox); ApplyNativeTheme(input); ApplyNativeTheme(errors);
            EditorChrome.ApplyCaption(this, theme);
            foreach (Document d in documents) { ConfigureStyles(d.Code, theme); Highlight(d.Code); }
            UpdateThemeMenu();
            if (persist) SaveEditorSettings(true);
        }

        private void CustomizeTheme(bool edit)
        {
            if (edit && !currentTheme.IsCustom) return;
            EditorTheme draft = edit ? currentTheme.Clone() :
                currentTheme.CopyAsCustom(T("Моя тема", "My theme", "Моя тема"));
            // Generate an available initial name.
            string initialName = draft.Name;
            for (int n = 2; !edit && ThemeNameTaken(draft.Name, draft.Id); n++) draft.Name = initialName + " " + n;
            if (!ShowThemeEditor(draft)) return;
            if (edit)
            {
                int index = settings.CustomThemes.FindIndex(t => t.Id == draft.Id);
                if (index < 0) return;
                settings.CustomThemes[index] = draft;
            }
            else settings.CustomThemes.Add(draft);
            SetTheme(draft);
            RefreshThemeMenu();
        }

        private bool ThemeNameTaken(string name, string id)
        {
            return settings.AllThemes().Any(t => t.Id != id &&
                (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ThemeName(t), name, StringComparison.OrdinalIgnoreCase)));
        }

        private void DeleteCustomTheme()
        {
            if (!currentTheme.IsCustom) return;
            if (MessageBox.Show(this, T("Видалити тему: ", "Delete theme: ", "Удалить тему: ") + currentTheme.Name + "?",
                "STL", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            string id = currentTheme.Id;
            string fallback = currentTheme.IsDark ? "dark" : "light";
            settings.CustomThemes.RemoveAll(t => t.Id == id);
            SetTheme(settings.AllThemes().First(t => t.Id == fallback));
            RefreshThemeMenu();
        }

        private bool ShowThemeEditor(EditorTheme draft)
        {
            using (var form = new Form { Text = T("Редактор теми", "Theme editor", "Редактор темы"), ClientSize = new Size(760, 490),
                MinimumSize = new Size(600, 420), StartPosition = FormStartPosition.CenterParent,
                AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi, ShowInTaskbar = false,
                MinimizeBox = false, MaximizeBox = false })
            {
                Color dialogPanel = currentTheme[ThemeColor.Panel], dialogBackground = currentTheme[ThemeColor.Background],
                    dialogText = currentTheme[ThemeColor.Foreground];
                form.BackColor = dialogPanel; form.ForeColor = dialogText;
                form.HandleCreated += (sender, args) => EditorChrome.ApplyCaption(form, currentTheme);
                var name = new TextBox { Text = draft.Name, MaxLength = 60, Dock = DockStyle.Fill,
                    BorderStyle = BorderStyle.None, BackColor = dialogBackground, ForeColor = dialogText };
                var nameLabel = new Label { Text = T("Назва", "Name", "Название"), AutoSize = true, Anchor = AnchorStyles.Left };
                var roles = (ThemeColor[])Enum.GetValues(typeof(ThemeColor));
                var colors = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.None,
                    BackColor = dialogBackground, ForeColor = dialogText };
                string[] names = {
                    T("Фон редактора", "Editor background"), T("Основний текст", "Text"), T("Панелі", "Panels"),
                    T("Неактивна вкладка", "Inactive tab"), T("Акцент", "Accent"), T("Виділення", "Selection"),
                    T("Фон номерів рядків", "Line number background"), T("Номери рядків", "Line number text"),
                    T("Наведення", "Hover"), T("Межі", "Borders"), T("Ключові слова", "Keywords"),
                    T("Числа", "Numbers"), T("Рядки", "Strings"), T("Коментарі", "Comments"),
                    T("Оператори", "Operators"), T("Типи та регістри", "Types and registers"), T("Вбудовані функції", "Built-in functions")
                };
                colors.Items.AddRange(names);
                var choose = new Button { Dock = DockStyle.Fill, Height = 34, TextAlign = ContentAlignment.MiddleCenter, FlatStyle = FlatStyle.Flat,
                    UseVisualStyleBackColor = false };
                choose.FlatAppearance.BorderSize = 0;
                var preview = new Scintilla { Dock = DockStyle.Fill, Lexer = ScintillaNET.Lexer.Null, TabWidth = 4,
                    Text = "// STL\r\nfunction sum(a b) {\r\n    n = int32 42\r\n    writeln \"Hello STL\"\r\n    writeln len(\"text\")\r\n    :eax = n + 5\r\n    return a + b\r\n}\r\n", ReadOnly = true };
                preview.Margins[0].Type = MarginType.Number;
                preview.Margins[0].Width = 40;
                var previewHeader = new Label { Text = T("Попередній перегляд", "Preview", "Предпросмотр"), TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill };
                var ok = new SmoothButton { Text = T("Зберегти", "Save", "Сохранить"), AutoSize = true, MinimumSize = new Size(88, 30) };
                var cancel = new SmoothButton { Text = T("Скасувати", "Cancel", "Отмена"), AutoSize = true, MinimumSize = new Size(88, 30), DialogResult = DialogResult.Cancel };
                ok.SetTheme(currentTheme); cancel.SetTheme(currentTheme);
                var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
                buttons.Controls.Add(cancel); buttons.Controls.Add(ok);
                var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, Padding = new Padding(12) };
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(nameLabel, 0, 0); layout.Controls.Add(name, 1, 0);
                var colorLabel = new Label { Text = T("Кольори", "Colors", "Цвета"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
                layout.Controls.Add(colorLabel, 0, 1); layout.Controls.Add(previewHeader, 1, 1);
                layout.Controls.Add(colors, 0, 2); layout.Controls.Add(preview, 1, 2); layout.SetRowSpan(preview, 2);
                layout.Controls.Add(choose, 0, 3); layout.Controls.Add(buttons, 0, 4); layout.SetColumnSpan(buttons, 2);
                form.Controls.Add(layout);
                form.AcceptButton = ok; form.CancelButton = cancel;
                ApplyNativeTheme(name); ApplyNativeTheme(colors);

                Action refresh = () =>
                {
                    if (colors.SelectedIndex >= 0)
                    {
                        Color c = draft[roles[colors.SelectedIndex]];
                        choose.BackColor = c;
                        choose.ForeColor = c.GetBrightness() < .5f ? Color.White : Color.Black;
                        choose.FlatAppearance.MouseOverBackColor = EditorChrome.Mix(c, choose.ForeColor, .12f);
                        choose.FlatAppearance.MouseDownBackColor = EditorChrome.Mix(c, choose.ForeColor, .20f);
                        choose.Text = T("Змінити: ", "Change: ", "Изменить: ") + EditorTheme.ToHex(c);
                    }
                    previewHeader.BackColor = draft[ThemeColor.Panel];
                    previewHeader.ForeColor = draft[ThemeColor.Foreground];
                    ConfigureStyles(preview, draft);
                    Highlight(preview);
                    preview.Invalidate();
                };
                colors.SelectedIndexChanged += (sender, args) => refresh();
                choose.Click += (sender, args) =>
                {
                    if (colors.SelectedIndex < 0) return;
                    ThemeColor role = roles[colors.SelectedIndex];
                    using (var picker = new ColorDialog { Color = draft[role], FullOpen = true })
                        if (picker.ShowDialog(form) == DialogResult.OK) { draft[role] = picker.Color; refresh(); }
                };
                ok.Click += (sender, args) =>
                {
                    string proposed = name.Text.Trim();
                    if (!EditorTheme.ValidName(proposed) || ThemeNameTaken(proposed, draft.Id))
                    {
                        MessageBox.Show(form, T("Введіть унікальну назву теми (1–60 символів).", "Enter a unique theme name (1–60 characters)."),
                            "STL", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        name.Focus();
                        return;
                    }
                    draft.Name = proposed;
                    form.DialogResult = DialogResult.OK;
                };
                colors.SelectedIndex = 0;
                return form.ShowDialog(this) == DialogResult.OK;
            }
        }
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string appName, string idList);

        private void ApplyNativeTheme(Control control)
        { ApplyNativeTheme(control, currentTheme); }

        private void ApplyNativeTheme(Control control, EditorTheme theme)
        {
            // Windows may ignore the dark theme class on older versions.
            SetWindowTheme(control.Handle, theme.IsDark ? "DarkMode_Explorer" : null, null);
        }

        private void PaintStrip(ToolStrip strip)
        {
            strip.Renderer = new SmoothStripRenderer(currentTheme);
            strip.BackColor = currentTheme[ThemeColor.Panel];
            strip.ForeColor = currentTheme[ThemeColor.Foreground];
            foreach (ToolStripItem item in strip.Items)
            {
                item.BackColor = strip.BackColor; item.ForeColor = strip.ForeColor;
                var drop = item as ToolStripDropDownItem;
                if (drop != null) PaintStrip(drop.DropDown);
            }
        }
        private void ConfigureStyles(Scintilla c, EditorTheme theme)
        {
            Color bg = theme[ThemeColor.Background], fg = theme[ThemeColor.Foreground];
            c.Styles[Style.Default].BackColor = bg; c.Styles[Style.Default].ForeColor = fg;
            c.Styles[Style.Default].Font = "Consolas"; c.Styles[Style.Default].Size = 11; c.StyleClearAll();
            ThemeColor[] tokenColors = { ThemeColor.Foreground, ThemeColor.Keyword, ThemeColor.Number, ThemeColor.String,
                ThemeColor.Comment, ThemeColor.Operator, ThemeColor.Type, ThemeColor.Builtin };
            for (int i = 0; i < tokenColors.Length; i++) { c.Styles[i].ForeColor = theme[tokenColors[i]]; c.Styles[i].BackColor = bg; }
            c.BorderStyle = BorderStyle.None;
            ApplyNativeTheme(c, theme);
            c.CaretForeColor = fg;
            c.SetSelectionBackColor(true, theme[ThemeColor.Selection]);
            c.Styles[Style.LineNumber].BackColor = theme[ThemeColor.LineNumberBackground];
            c.Styles[Style.LineNumber].ForeColor = theme[ThemeColor.LineNumberText];
            c.Styles[Style.CallTip].BackColor = theme[ThemeColor.Panel];
            c.Styles[Style.CallTip].ForeColor = fg;
            c.Styles[Style.CallTip].Font = "Consolas";
            c.Styles[Style.CallTip].Size = 10;
            c.CallTipSetForeHlt(theme[ThemeColor.Keyword]);
        }
    }
}

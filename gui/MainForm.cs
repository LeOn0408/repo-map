using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text;
using static RepoMap.Theme;

namespace RepoMap;

internal sealed class MainForm : Form
{
    private readonly DataGridView _projects = new();
    private readonly DataGridView _files = new();
    private readonly DataGridView _search = new();
    private readonly DataGridView _notes = new();

    private readonly List<ProjectRow> _allProjects = new();
    private readonly SortableBindingList<ProjectRow> _projectRows = new();
    private readonly SortableBindingList<FileRow> _fileRows = new();
    private readonly BindingList<SearchRow> _searchRows = new();
    private readonly BindingList<NoteRow> _noteRows = new();

    private readonly SearchField _projectFilter = new("фильтр проектов");
    private readonly SearchField _searchField = new("имя символа, можно фрагмент — Enter", IcCode, new Font("Cascadia Mono", 10.5f));
    private readonly SearchField _notePathField = new("путь файла относительно корня проекта", IcFile, Mono);
    private readonly TextBox _noteBody = new();
    private TextBox _searchBox => _searchField.Box;
    private TextBox _notePath => _notePathField.Box;

    private readonly ToolStripStatusLabel _status = new();
    private readonly ToolStripStatusLabel _busy = new();
    private readonly StatChip _chipProjects = new("проектов", Accent);
    private readonly StatChip _chipFiles = new("файлов", Violet);
    private readonly StatChip _chipSymbols = new("символов", Green);
    private readonly Label _projectsCount = new();
    private readonly TabStrip _tabs = new();

    private readonly PillButton _btnRefresh = new("Обновить все", IcSync) { Primary = true };
    private readonly PillButton _btnRefreshOne = new("Обновить выбранный", IcRefresh);
    private readonly PillButton _btnAdd = new("Добавить проект", IcAdd);
    private readonly PillButton _btnForget = new("Убрать", IcDelete) { Tint = Red };
    private readonly PillButton _btnPrune = new("Убрать отсутствующие", IcBroom) { Tint = Amber };
    private readonly PillButton _btnIndexing = new("Индексации", IcPulse);
    private readonly PillButton _btnTheme = new(IsDark ? "Светлая тема" : "Тёмная тема", IsDark ? IcSun : IcMoon);
    private readonly System.Windows.Forms.Timer _watchTimer = new() { Interval = 5000 };
    private static readonly Bitmap Logo = AppIcon.Render(88);
    private Process? _proc;

    private int _currentRepoId;

    public MainForm()
    {
        Text = "repo-map — индекс кода";
        BackColor = Bg;
        ForeColor = Fg;
        Width = 1440;
        Height = 880;
        MinimumSize = new Size(1100, 640);
        StartPosition = FormStartPosition.CenterScreen;
        Font = Ui;
        DoubleBuffered = true;

        BuildLayout();      // Fill
        BuildActions();     // Top
        BuildHeader();      // Top, выше действий
        BuildStatus();      // Bottom

        Icon = AppIcon.Create();
        HandleCreated += (_, _) => DarkTitleBar(this);
        Load += async (_, _) => await LoadProjectsAsync();
        // фоновые индексации: счётчик на кнопке, раз в 5 с
        _watchTimer.Tick += async (_, _) => await UpdateIndexingBadgeAsync();
        Shown += async (_, _) => { await UpdateIndexingBadgeAsync(); _watchTimer.Start(); };
        FormClosed += (_, _) => _watchTimer.Dispose();
        Shown += (_, _) =>
        {
            if (!Config.UseSqlite && Config.ConnectionString.Length == 0)
                SetStatus("Не найден config.env с REPOMAP_DSN или REPOMAP_SQLITE");
        };
    }

    // ------------------------------------------------------------ шапка

    private void BuildHeader()
    {
        var header = new Panel { Dock = DockStyle.Top, Height = 76, BackColor = Bg, Padding = new Padding(20, 16, 20, 14) };
        DoubleBuffer(header);
        header.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(Logo, new Rectangle(20, 16, 44, 44));   // та же картинка, что и иконка приложения
            TextRenderer.DrawText(g, "repo-map", Title, new Point(74, 14), Fg);
            TextRenderer.DrawText(g, "индекс кода для агентов  ·  " + Config.ProjectsRoot, UiSmall, new Point(77, 44), Muted);
        };

        var chips = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            BackColor = Bg,
            Padding = new Padding(0, 2, 0, 0),
        };
        _btnTheme.Margin = new Padding(0, 6, 12, 0);
        _btnTheme.Click += (_, _) =>
        {
            SaveDark(!IsDark);
            Apply(!IsDark);
            Program.Reopen = true;      // окно пересоздаётся в новых цветах
            Close();
        };
        chips.Controls.Add(_btnTheme);
        chips.Controls.Add(_chipProjects);
        chips.Controls.Add(_chipFiles);
        chips.Controls.Add(_chipSymbols);
        header.Controls.Add(chips);
        Controls.Add(header);
    }

    // ------------------------------------------------------------ действия

    private void BuildActions()
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 52,
            BackColor = Bg,
            Padding = new Padding(20, 6, 20, 10),
            WrapContents = false,
        };
        DoubleBuffer(bar);
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Border);
            e.Graphics.DrawLine(pen, 20, bar.Height - 1, bar.Width - 20, bar.Height - 1);
        };
        foreach (var b in new Control[] { _btnRefresh, _btnRefreshOne, _btnAdd })
            bar.Controls.Add(b);
        bar.Controls.Add(new Panel { Width = 14, Height = 32, BackColor = Bg, Margin = new Padding(0) });
        bar.Controls.Add(_btnForget);
        bar.Controls.Add(_btnPrune);
        bar.Controls.Add(new Panel { Width = 14, Height = 32, BackColor = Bg, Margin = new Padding(0) });
        bar.Controls.Add(_btnIndexing);
        _btnIndexing.Click += async (_, _) =>
        {
            using (var f = new IndexingForm(SetStatus)) f.ShowDialog(this);
            await UpdateIndexingBadgeAsync();
            await LoadProjectsAsync();
        };

        _btnRefresh.Click += async (_, _) => await RunPythonAsync($"scan \"{Config.ProjectsRoot}\"");
        _btnRefreshOne.Click += async (_, _) =>
        {
            if (CurrentProject() is { } p) await RunPythonAsync($"index \"{p.Root}\"");
        };
        _btnAdd.Click += async (_, _) => await AddProjectAsync();
        _btnForget.Click += async (_, _) => await ForgetAsync();
        _btnPrune.Click += async (_, _) => await RunPythonAsync("prune");

        Controls.Add(bar);
    }

    // ------------------------------------------------------------ компоновка

    private void BuildLayout()
    {
        var body = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Padding = new Padding(20, 14, 20, 12) };
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            BackColor = Bg,
            SplitterWidth = 14,
            FixedPanel = FixedPanel.Panel1,
        };
        split.Panel1.BackColor = Surface;
        split.Panel2.BackColor = Surface;
        body.Controls.Add(split);
        Controls.Add(body);
        Load += (_, _) => { split.Panel1MinSize = 520; split.SplitterDistance = 720; };

        // ---- проекты (левая карточка)
        var left = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(0) };
        var leftHead = new Panel { Dock = DockStyle.Top, Height = 92, BackColor = Surface, Padding = new Padding(14, 48, 14, 10) };
        DoubleBuffer(leftHead);
        leftHead.Paint += (_, e) =>
        {
            TextRenderer.DrawText(e.Graphics, IcFolder, Icons, new Rectangle(14, 12, 20, 26), Accent,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(e.Graphics, "Проекты", UiSemi, new Rectangle(40, 12, 200, 26), Fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        };
        _projectsCount.AutoSize = false;
        _projectsCount.Size = new Size(240, 26);
        _projectsCount.Location = new Point(120, 12);
        _projectsCount.ForeColor = Muted;
        _projectsCount.Font = UiSmall;
        _projectsCount.TextAlign = ContentAlignment.MiddleLeft;
        leftHead.Controls.Add(_projectsCount);
        _projectFilter.Dock = DockStyle.Fill;
        _projectFilter.Box.TextChanged += (_, _) => ApplyProjectFilter();
        leftHead.Controls.Add(_projectFilter);

        ConfigureGrid(_projects);
        _projects.DataSource = _projectRows;
        _projects.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Проект", DataPropertyName = "Name", Name = "Name" });
        _projects.Columns.Add(Num("Файлы", "Files"));
        _projects.Columns.Add(Num("Символы", "Symbols"));
        _projects.Columns.Add(Num("Заметки", "Notes"));
        _projects.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Обновлён", DataPropertyName = "Indexed", Name = "Indexed" });
        _projects.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Путь", DataPropertyName = "Root", Name = "Root" });
        _projects.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _projects.Columns[0].Width = 190;
        _projects.Columns[1].Width = 78;
        _projects.Columns[2].Width = 96;
        _projects.Columns[3].Width = 94;
        _projects.Columns[4].Width = 104;
        _projects.Columns[5].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        _projects.CellPainting += PaintProjectCell;
        _projects.CellToolTipTextNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _projectRows.Count) return;
            var p = _projectRows[e.RowIndex];
            e.ToolTipText = p.Partial ? $"{p.Root}\nчастичный проект: в индексе только добавленные части" : p.Root;
        };
        _projects.SelectionChanged += async (_, _) => await LoadFilesAndNotesAsync();
        _projects.CellMouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
            {
                _projects.ClearSelection();
                _projects.Rows[e.RowIndex].Selected = true;
            }
        };
        _projects.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || CurrentProject() is not { } p) return;
            var link = FolderLink(p.Root);
            Clipboard.SetText(link);
            SetStatus("Ссылка скопирована: " + link);
        };
        _projects.ContextMenuStrip = BuildProjectMenu();
        left.Controls.Add(_projects);
        left.Controls.Add(leftHead);
        split.Panel1.Controls.Add(left);

        // ---- вкладки (правая карточка)
        // Файлы
        ConfigureGrid(_files);
        _files.DataSource = _fileRows;
        _files.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Путь", DataPropertyName = "Path", Name = "Path", FillWeight = 46 });
        _files.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Язык", DataPropertyName = "Lang", Name = "Lang", FillWeight = 13, MinimumWidth = 120 });
        _files.Columns.Add(Num("Строк", "Lines", 8, 78));
        _files.Columns.Add(Num("Симв.", "Symbols", 8, 78));
        _files.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Роль", DataPropertyName = "Role", Name = "Role", FillWeight = 25 });
        _files.CellPainting += PaintFileCell;
        _files.CellDoubleClick += (_, e) => OpenFileFromGrid(e.RowIndex);
        _tabs.Add("Файлы", IcFile, Wrap(_files));

        // Поиск
        var searchBar = new Panel { Dock = DockStyle.Top, Height = 58, BackColor = Surface, Padding = new Padding(14, 12, 14, 10) };
        _searchField.Dock = DockStyle.Fill;
        _searchField.Height = 36;
        _searchBox.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await SearchAsync();
            }
        };
        var searchBtn = new PillButton("Найти", IcSearch) { Primary = true, Dock = DockStyle.Right, Height = 36 };
        searchBtn.Click += async (_, _) => await SearchAsync();
        searchBar.Controls.Add(_searchField);
        searchBar.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 10, BackColor = Surface });
        searchBar.Controls.Add(searchBtn);

        ConfigureGrid(_search);
        _search.DataSource = _searchRows;
        _search.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Проект", DataPropertyName = "Repo", Name = "Repo", FillWeight = 13 });
        _search.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Символ", DataPropertyName = "Name", Name = "Name", FillWeight = 18 });
        _search.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Вид", DataPropertyName = "Kind", Name = "Kind", FillWeight = 10 });
        _search.Columns.Add(Num("Строки", "Lines", 9));
        _search.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Файл", DataPropertyName = "Path", Name = "Path", FillWeight = 30 });
        _search.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Сигнатура", DataPropertyName = "Signature", Name = "Signature", FillWeight = 34 });
        _search.CellPainting += PaintSearchCell;
        _search.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _searchRows.Count) return;
            var row = _searchRows[e.RowIndex];
            Clipboard.SetText($"{row.Path}:{row.Start}");
            SetStatus($"Скопировано: {row.Path}:{row.Start}");
        };
        var searchHost = new Panel { Dock = DockStyle.Fill, BackColor = Surface };
        searchHost.Controls.Add(Wrap(_search));
        searchHost.Controls.Add(searchBar);
        _tabs.Add("Поиск символов", IcCode, searchHost);

        // Заметки
        var noteBar = new Panel { Dock = DockStyle.Top, Height = 150, BackColor = Surface, Padding = new Padding(14, 12, 14, 10) };
        var noteBtn = new PillButton("Добавить заметку", IcAdd) { Primary = true, Dock = DockStyle.Right, Height = 32 };
        noteBtn.Click += async (_, _) => await AddNoteAsync();
        var noteBtnRow = new Panel { Dock = DockStyle.Bottom, Height = 40, BackColor = Surface, Padding = new Padding(0, 8, 0, 0) };
        var noteHint = new Label
        {
            Text = "до 500 символов · Delete в списке — удалить заметку",
            Dock = DockStyle.Fill, ForeColor = Dim, Font = UiSmall, TextAlign = ContentAlignment.MiddleLeft,
        };
        noteBtnRow.Controls.Add(noteHint);
        noteBtnRow.Controls.Add(noteBtn);

        _notePathField.Dock = DockStyle.Top;
        var bodyFrame = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(0, 8, 0, 0) };
        var bodyBox = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(12, 8, 10, 6) };
        DoubleBuffer(bodyBox);
        bodyBox.Paint += (_, e) =>
            FillRound(e.Graphics, new Rectangle(0, 0, bodyBox.Width - 1, bodyBox.Height - 1), 8, Bg,
                _noteBody.Focused ? AccentDeep : Border);
        _noteBody.Dock = DockStyle.Fill;
        _noteBody.BackColor = Bg;
        _noteBody.ForeColor = Fg;
        _noteBody.BorderStyle = BorderStyle.None;
        _noteBody.Multiline = true;
        _noteBody.Font = Ui;
        _noteBody.PlaceholderText = "что важно знать об этом файле: инварианты, подводные камни, связи";
        _noteBody.GotFocus += (_, _) => bodyBox.Invalidate();
        _noteBody.LostFocus += (_, _) => bodyBox.Invalidate();
        bodyBox.Controls.Add(_noteBody);
        bodyFrame.Controls.Add(bodyBox);

        noteBar.Controls.Add(bodyFrame);
        noteBar.Controls.Add(noteBtnRow);
        noteBar.Controls.Add(_notePathField);

        ConfigureGrid(_notes);
        _notes.DataSource = _noteRows;
        _notes.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Файл", DataPropertyName = "Path", Name = "Path", FillWeight = 28 });
        _notes.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Символ", DataPropertyName = "Symbol", Name = "Symbol", FillWeight = 13 });
        _notes.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Текст", DataPropertyName = "Body", Name = "Body", FillWeight = 47 });
        _notes.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Кто", DataPropertyName = "Source", Name = "Source", FillWeight = 8 });
        _notes.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Когда", DataPropertyName = "CreatedText", Name = "CreatedText", FillWeight = 10 });
        _notes.CellPainting += PaintNoteCell;
        _notes.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Delete || _notes.SelectedRows.Count == 0) return;
            var row = _noteRows[_notes.SelectedRows[0].Index];
            if (MessageBox.Show("Удалить заметку?", "repo-map", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            await DeleteNoteAsync(row.Id);
        };
        var noteHost = new Panel { Dock = DockStyle.Fill, BackColor = Surface };
        noteHost.Controls.Add(Wrap(_notes));
        noteHost.Controls.Add(noteBar);
        _tabs.Add("Заметки", IcNote, noteHost);

        split.Panel2.Controls.Add(_tabs);
    }

    /// <summary>Текст, обрезанный слева («…/projects/agents»), чтобы влез в ширину.</summary>
    private static string TailFit(Graphics g, string s, Font f, int width)
    {
        if (TextRenderer.MeasureText(g, s, f, Size.Empty, TextFormatFlags.NoPadding).Width <= width) return s;
        for (var i = 1; i < s.Length; i++)
        {
            var t = "…" + s[i..];
            if (TextRenderer.MeasureText(g, t, f, Size.Empty, TextFormatFlags.NoPadding).Width <= width) return t;
        }
        return "…";
    }

    private static DataGridViewTextBoxColumn Num(string header, string prop, float weight = 8, int minWidth = 5) => new()
    {
        HeaderText = header,
        DataPropertyName = prop,
        Name = prop,
        FillWeight = weight,
        MinimumWidth = minWidth,
        DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
        HeaderCell = { Style = { Alignment = DataGridViewContentAlignment.MiddleRight } },
    };

    /// <summary>Таблица с отступом внутри карточки.</summary>
    private static Panel Wrap(DataGridView g)
    {
        var p = new Panel { Dock = DockStyle.Fill, BackColor = Surface, Padding = new Padding(6, 4, 2, 0) };
        p.Controls.Add(g);
        return p;
    }

    private ContextMenuStrip BuildProjectMenu()
    {
        var menu = new ContextMenuStrip
        {
            BackColor = Surface2,
            ForeColor = Fg,
            Font = Ui,
            Renderer = new FlatMenuRenderer(),
            ShowImageMargin = false,
            Padding = new Padding(4),
        };

        menu.Items.Add("Открыть в OpenCode (десктоп)", null, (_, _) => OpenDesktop());
        menu.Items.Add("Открыть в терминале (CLI)", null, (_, _) => OpenTerminal());
        menu.Items.Add("Открыть папку в проводнике", null, (_, _) =>
        {
            if (CurrentProject() is { } p) Process.Start(new ProcessStartInfo(p.Root.Replace('/', '\\')) { UseShellExecute = true });
        });
        menu.Items.Add("Скопировать ссылку", null, (_, _) =>
        {
            if (CurrentProject() is { } p) { Clipboard.SetText(FolderLink(p.Root)); SetStatus("Ссылка: " + FolderLink(p.Root)); }
        });
        menu.Items.Add("Скопировать путь", null, (_, _) =>
        {
            if (CurrentProject() is { } p) { Clipboard.SetText(p.Root); SetStatus("Путь скопирован"); }
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Переиндексировать", null, async (_, _) =>
        {
            if (CurrentProject() is { } p) await RunPythonAsync($"index \"{p.Root}\"");
        });
        var forget = menu.Items.Add("Убрать из индекса", null, async (_, _) => await ForgetAsync());
        forget.ForeColor = Red;
        foreach (ToolStripItem it in menu.Items) it.Padding = new Padding(6, 4, 12, 4);
        return menu;
    }

    private void BuildStatus()
    {
        var strip = new StatusStrip
        {
            BackColor = Surface,
            ForeColor = Muted,
            SizingGrip = false,
            Padding = new Padding(16, 3, 16, 3),
            Renderer = new FlatMenuRenderer(),
            Font = UiSmall,
        };
        _status.Spring = true;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _status.Text = "Готово";
        _busy.ForeColor = Accent;
        _busy.Text = "";
        strip.Items.Add(_status);
        strip.Items.Add(_busy);
        Controls.Add(strip);
    }

    private static void ConfigureGrid(DataGridView g)
    {
        g.Dock = DockStyle.Fill;
        g.AutoGenerateColumns = false;
        g.BackgroundColor = Surface;
        g.BorderStyle = BorderStyle.None;
        g.GridColor = Surface;   // линии рисуем сами — системные только мешают
        g.EnableHeadersVisualStyles = false;
        g.CellBorderStyle = DataGridViewCellBorderStyle.None;
        g.AdvancedCellBorderStyle.All = DataGridViewAdvancedCellBorderStyle.None;
        g.AdvancedColumnHeadersBorderStyle.All = DataGridViewAdvancedCellBorderStyle.None;
        g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        g.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Surface,
            ForeColor = Dim,
            SelectionBackColor = Surface,
            SelectionForeColor = Dim,
            Font = UiSmallBold,
            Padding = new Padding(10, 0, 10, 0),
            Alignment = DataGridViewContentAlignment.MiddleLeft,
        };
        g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        g.ColumnHeadersHeight = 34;
        g.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Surface,
            ForeColor = Fg,
            SelectionBackColor = SelectBg,
            SelectionForeColor = Fg,
            Padding = new Padding(10, 0, 10, 0),
            Font = Ui,
        };
        g.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Mix(Surface, Surface2, .45f),
            ForeColor = Fg,
            SelectionBackColor = SelectBg,
            SelectionForeColor = Fg,
        };
        g.RowHeadersVisible = false;
        g.AllowUserToAddRows = false;
        g.AllowUserToDeleteRows = false;
        g.AllowUserToResizeRows = false;
        g.ReadOnly = true;
        g.MultiSelect = false;
        g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        g.RowTemplate.Height = 32;
        g.ShowCellToolTips = true;
        DoubleBuffer(g);
        DarkScrollBars(g);
        g.RowPostPaint += (_, e) =>
        {
            var sel = (e.State & DataGridViewElementStates.Selected) != 0;
            var bg = sel ? SelectBg : e.RowIndex % 2 == 1 ? Mix(Surface, Surface2, .45f) : Surface;
            CoverSystemEdges(g, e, bg, sel);
        };
        // заголовок: фон, чёткая сетка, подпись
        g.CellPainting += (_, e) =>
        {
            if (e.RowIndex != -1 || e.ColumnIndex < 0 || e.Graphics is null) return;
            using (var b = new SolidBrush(Surface2)) e.Graphics.FillRectangle(b, e.CellBounds);
            CellGrid(e.Graphics, e.CellBounds, header: true, lastColumn: IsLastColumn(g, e.ColumnIndex));
            var right = g.Columns[e.ColumnIndex].HeaderCell.Style.Alignment == DataGridViewContentAlignment.MiddleRight;
            var text = (e.FormattedValue?.ToString() ?? "").ToUpperInvariant();
            var glyph = g.Columns[e.ColumnIndex].HeaderCell.SortGlyphDirection switch
            {
                SortOrder.Ascending => " ↑",
                SortOrder.Descending => " ↓",
                _ => "",
            };
            TextRenderer.DrawText(e.Graphics, text + glyph, UiSmallBold,
                Rectangle.Inflate(e.CellBounds, -10, 0), glyph.Length > 0 ? Accent : Dim,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                (right ? TextFormatFlags.Right : TextFormatFlags.Left));
            e.Handled = true;
        };
    }

    // ------------------------------------------------------------ отрисовка ячеек

    private const TextFormatFlags CellFlags =
        TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

    private static bool IsLastColumn(DataGridView g, int col) =>
        g.Columns.GetLastColumn(DataGridViewElementStates.Visible, DataGridViewElementStates.None)?.Index == col;

    /// <summary>Фон ячейки + полоска-акцент у выделенной строки; возвращает область текста.</summary>
    private static Rectangle CellBase(DataGridView g, DataGridViewCellPaintingEventArgs e, out bool selected)
    {
        selected = (e.State & DataGridViewElementStates.Selected) != 0;
        var bg = selected ? SelectBg : e.RowIndex % 2 == 1 ? Mix(Surface, Surface2, .45f) : Surface;
        using (var b = new SolidBrush(bg))
            e.Graphics!.FillRectangle(b, e.CellBounds);
        CellGrid(e.Graphics!, e.CellBounds, header: false, lastColumn: IsLastColumn(g, e.ColumnIndex));
        if (selected && e.ColumnIndex == 0)
            using (var b = new SolidBrush(Accent))
                e.Graphics!.FillRectangle(b, e.CellBounds.Left, e.CellBounds.Top + 6, 3, e.CellBounds.Height - 12);
        return new Rectangle(e.CellBounds.Left + 10, e.CellBounds.Top, e.CellBounds.Width - 20, e.CellBounds.Height - 1);
    }

    private static void DrawNumber(Graphics gr, Rectangle r, object? value, bool selected)
    {
        var s = value switch
        {
            null => "—",
            int i => i.ToString("N0").Replace(' ', ' '),
            long l => l.ToString("N0").Replace(' ', ' '),
            _ => value.ToString() ?? "",
        };
        var zero = s is "0" or "—";
        TextRenderer.DrawText(gr, s, Mono, r, selected ? Fg : zero ? Dim : Muted, CellFlags | TextFormatFlags.Right);
    }

    /// <summary>Путь: каталог приглушённо, имя файла ярко.</summary>
    private static void DrawPath(Graphics gr, Rectangle r, string path, bool selected)
    {
        var i = path.LastIndexOf('/');
        var dir = i >= 0 ? path[..(i + 1)] : "";
        var name = i >= 0 ? path[(i + 1)..] : path;
        var nameW = TextRenderer.MeasureText(gr, name, UiSemi, Size.Empty, TextFormatFlags.NoPadding).Width;
        var dirW = Math.Max(0, r.Width - nameW - 2);
        if (dir.Length > 0 && dirW > 24)
        {
            TextRenderer.DrawText(gr, dir, Ui, new Rectangle(r.Left, r.Top, dirW, r.Height),
                selected ? Muted : Dim, CellFlags | TextFormatFlags.PathEllipsis | TextFormatFlags.NoPadding);
            var used = Math.Min(dirW, TextRenderer.MeasureText(gr, dir, Ui, Size.Empty, TextFormatFlags.NoPadding).Width);
            TextRenderer.DrawText(gr, name, UiSemi, new Rectangle(r.Left + used, r.Top, r.Width - used, r.Height),
                Fg, CellFlags | TextFormatFlags.NoPadding);
        }
        else
            TextRenderer.DrawText(gr, name, UiSemi, r, Fg, CellFlags | TextFormatFlags.NoPadding);
    }

    private static void DrawPill(Graphics gr, Rectangle r, string text, Color tint, bool left = true)
    {
        var w = TextRenderer.MeasureText(gr, text, UiSmallBold, Size.Empty, TextFormatFlags.NoPadding).Width + 14;
        var pr = new Rectangle(left ? r.Left : r.Right - w, r.Top + r.Height / 2 - 10, w, 20);
        FillRound(gr, pr, 10, Mix(Surface, tint, .16f), Mix(Surface, tint, .35f));
        TextRenderer.DrawText(gr, text, UiSmallBold, pr, tint,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
    }

    private static void DrawDotText(Graphics gr, Rectangle r, Color dot, string text, Color fg)
    {
        gr.SmoothingMode = SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(dot)) gr.FillEllipse(b, r.Left, r.Top + r.Height / 2 - 4, 8, 8);
        TextRenderer.DrawText(gr, text, Ui, new Rectangle(r.Left + 16, r.Top, r.Width - 16, r.Height), fg, CellFlags);
    }

    private void PaintProjectCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _projectRows.Count || e.ColumnIndex < 0 || e.Graphics is null) return;
        var p = _projectRows[e.RowIndex];
        var r = CellBase(_projects, e, out var sel);
        var gr = e.Graphics;
        switch (_projects.Columns[e.ColumnIndex].Name)
        {
            case "Name":
                var nw = TextRenderer.MeasureText(gr, p.Name, UiSemi, Size.Empty, TextFormatFlags.NoPadding).Width;
                var room = p.Partial ? r.Width - 74 : r.Width;
                TextRenderer.DrawText(gr, p.Name, UiSemi, new Rectangle(r.Left, r.Top, Math.Min(nw + 2, room), r.Height),
                    Fg, CellFlags | TextFormatFlags.NoPadding);
                if (p.Partial)
                    DrawPill(gr, new Rectangle(r.Left + Math.Min(nw + 2, room) + 6, r.Top, 70, r.Height), "частичный", Violet);
                break;
            case "Files": DrawNumber(gr, r, p.Files, sel); break;
            case "Symbols": DrawNumber(gr, r, p.Symbols, sel); break;
            case "Notes":
                if (p.Notes > 0)
                    TextRenderer.DrawText(gr, p.Notes.ToString(), Mono, r, Amber, CellFlags | TextFormatFlags.Right);
                else DrawNumber(gr, r, 0, sel);
                break;
            case "Indexed":
                var age = p.Indexed is { } d ? DateTime.Now - d.ToLocalTime() : (TimeSpan?)null;
                var dot = age is null ? Dim : age.Value.TotalHours < 1 ? Green : age.Value.TotalDays < 1 ? Accent : age.Value.TotalDays < 7 ? Amber : Dim;
                DrawDotText(gr, r, dot, Ago(p.Indexed), sel ? Fg : Muted);
                break;
            case "Root":
                TextRenderer.DrawText(gr, TailFit(gr, p.Root, Ui, r.Width - 2), Ui, r, sel ? Muted : Dim,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                break;
        }
        e.Handled = true;
    }

    private void PaintFileCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _fileRows.Count || e.ColumnIndex < 0 || e.Graphics is null) return;
        var f = _fileRows[e.RowIndex];
        var r = CellBase(_files, e, out var sel);
        var gr = e.Graphics;
        switch (_files.Columns[e.ColumnIndex].Name)
        {
            case "Path": DrawPath(gr, r, f.Path, sel); break;
            case "Lang": DrawDotText(gr, r, LangColor(f.Lang), f.Lang.Length > 0 ? f.Lang : "—", sel ? Fg : Muted); break;
            case "Lines": DrawNumber(gr, r, f.Lines, sel); break;
            case "Symbols": DrawNumber(gr, r, f.Symbols, sel); break;
            case "Role": TextRenderer.DrawText(gr, f.Role, Ui, r, sel ? Fg : Muted, CellFlags); break;
        }
        e.Handled = true;
    }

    private void PaintSearchCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _searchRows.Count || e.ColumnIndex < 0 || e.Graphics is null) return;
        var s = _searchRows[e.RowIndex];
        var r = CellBase(_search, e, out var sel);
        var gr = e.Graphics;
        switch (_search.Columns[e.ColumnIndex].Name)
        {
            case "Repo": TextRenderer.DrawText(gr, s.Repo, UiSemi, r, Accent, CellFlags); break;
            case "Name": TextRenderer.DrawText(gr, s.Name, MonoBold, r, Fg, CellFlags); break;
            case "Kind":
                var tint = s.Kind switch { "class" or "type" or "impl" => Violet, "method" => Accent, "function" => Green, _ => Muted };
                DrawPill(gr, r, s.Kind, tint);
                break;
            case "Lines": TextRenderer.DrawText(gr, s.Lines, Mono, r, sel ? Fg : Muted, CellFlags | TextFormatFlags.Right); break;
            case "Path": DrawPath(gr, r, s.Path, sel); break;
            case "Signature": TextRenderer.DrawText(gr, s.Signature, Mono, r, sel ? Muted : Dim, CellFlags); break;
        }
        e.Handled = true;
    }

    private void PaintNoteCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _noteRows.Count || e.ColumnIndex < 0 || e.Graphics is null) return;
        var n = _noteRows[e.RowIndex];
        var r = CellBase(_notes, e, out var sel);
        var gr = e.Graphics;
        switch (_notes.Columns[e.ColumnIndex].Name)
        {
            case "Path": DrawPath(gr, r, n.Path, sel); break;
            case "Symbol": TextRenderer.DrawText(gr, n.Symbol ?? "", Mono, r, Accent, CellFlags); break;
            case "Body": TextRenderer.DrawText(gr, n.Body, Ui, r, Fg, CellFlags); break;
            case "Source": DrawPill(gr, r, n.Source, n.Source == "human" ? Amber : Violet); break;
            case "CreatedText": TextRenderer.DrawText(gr, n.CreatedText, Mono, r, sel ? Fg : Muted, CellFlags); break;
        }
        e.Handled = true;
    }

    private sealed class FlatMenuRenderer : ToolStripProfessionalRenderer
    {
        public FlatMenuRenderer() : base(new Colors()) { RoundedEdges = false; }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is ToolStripDropDown)
                using (var pen = new Pen(Border))
                    e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected) return;
            FillRound(e.Graphics, new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2), 6, Hover);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item.Owner is ToolStripDropDown && e.Item.ForeColor != Red) e.TextColor = Fg;
            base.OnRenderItemText(e);
        }

        private sealed class Colors : ProfessionalColorTable
        {
            public override Color MenuItemSelected => Hover;
            public override Color MenuItemBorder => Hover;
            public override Color MenuBorder => Border;
            public override Color ToolStripDropDownBackground => Surface2;
            public override Color ImageMarginGradientBegin => Surface2;
            public override Color ImageMarginGradientMiddle => Surface2;
            public override Color ImageMarginGradientEnd => Surface2;
            public override Color SeparatorDark => Border;
            public override Color SeparatorLight => Border;
            public override Color StatusStripGradientBegin => Surface;
            public override Color StatusStripGradientEnd => Surface;
        }
    }

    private void ApplyProjectFilter()
    {
        var q = _projectFilter.Box.Text.Trim();
        var keep = CurrentProject()?.Id ?? 0;
        _projectRows.RaiseListChangedEvents = false;
        _projectRows.Clear();
        foreach (var p in _allProjects)
            if (q.Length == 0 || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Root.Contains(q, StringComparison.OrdinalIgnoreCase))
                _projectRows.Add(p);
        _projectRows.RaiseListChangedEvents = true;
        _projectRows.ResetBindings();
        for (var i = 0; i < _projectRows.Count; i++)
            if (_projectRows[i].Id == keep) { _projects.Rows[i].Selected = true; break; }
        _projectsCount.Text = q.Length == 0 ? $"{_allProjects.Count}" : $"{_projectRows.Count} из {_allProjects.Count}";
    }

    private static string Fmt(long n) => n.ToString("N0").Replace(' ', ' ');

    // ------------------------------------------------------------ данные

    private static string FolderLink(string root)
    {
        var win = root.Replace('/', '\\');
        if (!win.EndsWith('\\')) win += "\\";
        return new Uri(win).AbsoluteUri;
    }

    private static string Ago(DateTime? dt)
    {
        if (dt is null) return "—";
        var d = DateTime.Now - dt.Value.ToLocalTime();
        if (d.TotalMinutes < 2) return "сейчас";
        if (d.TotalHours < 2) return $"{(int)d.TotalMinutes} мин";
        if (d.TotalDays < 2) return $"{(int)d.TotalHours} ч";
        return $"{(int)d.TotalDays} дн";
    }

    private ProjectRow? CurrentProject() =>
        _projects.SelectedRows.Count > 0 && _projects.SelectedRows[0].Index < _projectRows.Count
            ? _projectRows[_projects.SelectedRows[0].Index]
            : null;

    private async Task LoadProjectsAsync()
    {
        try
        {
            await using var c = await Db.OpenAsync();
            await using var cmd = Db.Command(c,
                """
                select r.id, r.name, r.root,
                       (select count(*) from repomap.file f where f.repo_id = r.id),
                       (select count(*) from repomap.symbol s join repomap.file f on f.id = s.file_id where f.repo_id = r.id),
                       (select count(*) from repomap.note n where n.repo_id = r.id),
                       r.indexed_at,
                       (r.parts is not null)
                from repomap.repo r
                order by r.name
                """);
            await using var rd = await cmd.ExecuteReaderAsync();

            _allProjects.Clear();
            while (await rd.ReadAsync())
            {
                _allProjects.Add(new ProjectRow(
                    Db.Int(rd, 0), rd.GetString(1), rd.GetString(2),
                    Db.Int(rd, 3), Db.Int(rd, 4), Db.Long(rd, 5),
                    rd.IsDBNull(6) ? null : Db.ReadDate(rd, 6),
                    Db.Bool(rd, 7)));
            }
            ApplyProjectFilter();
            if (_projects.SelectedRows.Count == 0 && _projectRows.Count > 0) _projects.Rows[0].Selected = true;
            if (_projects.SelectedRows.Count > 0) _projects.FirstDisplayedScrollingRowIndex = Math.Max(0, _projects.SelectedRows[0].Index - 3);

            var files = _allProjects.Sum(p => p.Files);
            var syms = _allProjects.Sum(p => (long)p.Symbols);
            _chipProjects.Value = Fmt(_allProjects.Count);
            _chipFiles.Value = Fmt(files);
            _chipSymbols.Value = Fmt(syms);
            SetStatus($"Загружено: {_allProjects.Count} проектов · {Fmt(files)} файлов · {Fmt(syms)} символов");
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка БД: " + ex.Message);
            _chipProjects.Value = _chipFiles.Value = _chipSymbols.Value = "—";
        }
    }

    private async Task LoadFilesAndNotesAsync()
    {
        var p = CurrentProject();
        if (p == null) return;
        _currentRepoId = p.Id;

        try
        {
            await using var c = await Db.OpenAsync();

            await using (var cmd = Db.Command(c,
                """
                select f.path, coalesce(f.lang,''), f.n_lines, coalesce(f.role,''),
                       (select count(*) from repomap.symbol s where s.file_id = f.id)
                from repomap.file f where f.repo_id = @id order by f.path
                """, ("id", p.Id)))
            {
                await using var rd = await cmd.ExecuteReaderAsync();
                _fileRows.Clear();
                while (await rd.ReadAsync())
                    _fileRows.Add(new FileRow(
                        rd.GetString(0), rd.GetString(1),
                        rd.IsDBNull(2) ? null : Db.Int(rd, 2),
                        rd.GetString(3), Db.Int(rd, 4)));
            }

            await using (var cmd = Db.Command(c,
                """
                select n.id, n.path, n.symbol, n.body, n.source, n.created_at
                from repomap.note n where n.repo_id = @id
                order by n.path, n.created_at
                """, ("id", p.Id)))
            {
                await using var rd = await cmd.ExecuteReaderAsync();
                _noteRows.Clear();
                while (await rd.ReadAsync())
                    _noteRows.Add(new NoteRow(
                        Db.Long(rd, 0), rd.GetString(1),
                        rd.IsDBNull(2) ? null : rd.GetString(2),
                        rd.GetString(3), rd.GetString(4), Db.ReadDate(rd, 5)));
            }

            _tabs.SetBadge(0, Fmt(_fileRows.Count));
            _tabs.SetBadge(2, _noteRows.Count > 0 ? Fmt(_noteRows.Count) : null);
            SetStatus($"{p.Name}: {_fileRows.Count} файлов, {_noteRows.Count} заметок · {p.Root}");
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка БД: " + ex.Message);
        }
    }

    private async Task SearchAsync()
    {
        var q = _searchBox.Text.Trim();
        if (q.Length == 0) return;
        try
        {
            await using var c = await Db.OpenAsync();
            // Postgres: ilike идёт через trigram-индекс symbol_name_trgm,
            // lower(name) like — полный перебор таблицы. В SQLite ilike нет.
            var match = Config.UseSqlite ? "lower(s.name) like lower(@q)" : "s.name ilike @q";
            await using var cmd = Db.Command(c,
                $"""
                select r.name, f.path, s.name, s.kind, s.start_l, coalesce(s.end_l, s.start_l),
                       coalesce(s.signature,'')
                from repomap.symbol s
                join repomap.file f on f.id = s.file_id
                join repomap.repo r on r.id = f.repo_id
                where {match}
                order by (lower(s.name) = lower(@exact)) desc, length(s.name), r.name, f.path, s.start_l
                limit 300
                """, ("q", "%" + q + "%"), ("exact", q));
            await using var rd = await cmd.ExecuteReaderAsync();
            _searchRows.Clear();
            while (await rd.ReadAsync())
                _searchRows.Add(new SearchRow(
                    rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.GetString(3),
                    Db.Int(rd, 4), Db.Int(rd, 5), rd.GetString(6)));
            SetStatus($"«{q}»: {_searchRows.Count} совпадений");
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка поиска: " + ex.Message);
        }
    }

    private async Task AddNoteAsync()
    {
        var p = CurrentProject();
        if (p == null) { SetStatus("Сначала выбери проект слева"); return; }
        var path = _notePath.Text.Trim();
        var body = _noteBody.Text.Trim();
        if (path.Length == 0 || body.Length == 0) { SetStatus("Нужны путь файла и текст"); return; }
        if (body.Length > 500) body = body[..500];

        try
        {
            await using var c = await Db.OpenAsync();
            await using var cmd = Db.Command(c,
                """
                insert into repomap.note (repo_id, path, body, source, author, sha1_at_write)
                select p.id, f.path, @body, 'human', 'gui', f.sha1
                from repomap.repo p join repomap.file f on f.repo_id = p.id
                where p.id = @rid and lower(f.path) = lower(@path)
                returning id
                """, ("rid", p.Id), ("path", path.Replace('\\', '/')), ("body", body));
            var id = await cmd.ExecuteScalarAsync();
            if (id == null) { SetStatus("Файл не найден в индексе: " + path); return; }
            _noteBody.Clear();
            await LoadFilesAndNotesAsync();
            SetStatus("Заметка сохранена");
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка: " + ex.Message);
        }
    }

    private async Task DeleteNoteAsync(long id)
    {
        try
        {
            await using var c = await Db.OpenAsync();
            await using var cmd = Db.Command(c, "delete from repomap.note where id = @id", ("id", id));
            await cmd.ExecuteNonQueryAsync();
            await LoadFilesAndNotesAsync();
            SetStatus("Заметка удалена");
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка: " + ex.Message);
        }
    }

    private async Task AddProjectAsync()
    {
        using var dlg = new FolderBrowserDialog { Description = "Папка проекта" };
        if (dlg.ShowDialog() != DialogResult.OK) return;
        await RunPythonAsync($"index \"{dlg.SelectedPath}\"");
    }

    private async Task ForgetAsync()
    {
        var p = CurrentProject();
        if (p == null) return;
        if (MessageBox.Show($"Убрать «{p.Name}» из индекса?", "repo-map",
                MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        await RunPythonAsync($"forget \"{p.Root}\"");
    }

    // ------------------------------------------------------------ запуск

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>Десктопный OpenCode не принимает путь аргументом (deep link только для
    /// авторизации), поэтому поднимаем окно и кладём путь в буфер обмена.</summary>
    private void OpenDesktop()
    {
        if (CurrentProject() is not { } p) return;
        var dir = p.Root.Replace('/', '\\');

        try
        {
            var running = Process.GetProcessesByName("OpenCode")
                .FirstOrDefault(x => x.MainWindowHandle != IntPtr.Zero);

            if (running != null)
                SetForegroundWindow(running.MainWindowHandle);
            else if (File.Exists(Config.OpenCodeApp))
                Process.Start(new ProcessStartInfo(Config.OpenCodeApp) { UseShellExecute = true });
            else
            {
                SetStatus("Не найден OpenCode.exe — пропиши OPENCODE_APP в config.env");
                return;
            }

            Clipboard.SetText(dir);
            SetStatus($"OpenCode: путь скопирован → «Open Project…» (Ctrl+V): {dir}");
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось открыть OpenCode: " + ex.Message);
        }
    }

    private void OpenTerminal()
    {
        if (CurrentProject() is not { } p) return;

        var cli = Config.OpenCodeCli;
        if (!File.Exists(cli))
        {
            SetStatus("Не найден opencode-cli.exe — пропиши OPENCODE_CLI в config.env");
            return;
        }

        var dir = p.Root.Replace('/', '\\');
        try
        {
            if (File.Exists(Config.TerminalExe))
            {
                Process.Start(new ProcessStartInfo(Config.TerminalExe,
                    $"-d \"{dir}\" \"{cli}\" \"{dir}\"") { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("cmd.exe",
                    $"/c start \"OpenCode {p.Name}\" \"{cli}\" \"{dir}\"")
                { UseShellExecute = true, WorkingDirectory = dir });
            }
            SetStatus($"Терминал OpenCode: {p.Name}");
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось запустить OpenCode: " + ex.Message);
        }
    }

    private void OpenFileFromGrid(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _fileRows.Count) return;
        if (CurrentProject() is not { } p) return;
        var full = Path.Combine(p.Root.Replace('/', '\\'), _fileRows[rowIndex].Path.Replace('/', '\\'));
        if (!File.Exists(full)) { SetStatus("Нет файла: " + full); return; }
        try
        {
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetStatus("Не открылось: " + ex.Message);
        }
    }

    private async Task RunPythonAsync(string args)
    {
        if (!File.Exists(Config.PythonExe) || !File.Exists(Config.ScriptPath))
        {
            SetStatus("Не найден python или repomap.py");
            return;
        }

        SetBusy(true);
        SetStatus("Работаю…");
        var log = new StringBuilder();
        try
        {
            var psi = new ProcessStartInfo(Config.PythonExe, $"\"{Config.ScriptPath}\" {args}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(Config.ScriptPath)!,
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            using var proc = Process.Start(psi)!;
            _proc = proc;
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (log) log.AppendLine(e.Data); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync();

            var text = log.ToString().Trim();
            var last = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "Готово";
            SetStatus(last.Length > 180 ? last[..180] : last);
            await LoadProjectsAsync();
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка запуска: " + ex.Message);
        }
        finally
        {
            _proc = null;
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _btnRefresh.Enabled = _btnRefreshOne.Enabled = _btnAdd.Enabled =
            _btnForget.Enabled = _btnPrune.Enabled = !busy;
        Cursor = busy ? Cursors.AppStarting : Cursors.Default;
        _busy.Text = busy ? "● индексация… (остановить — «Индексации»)" : "";
    }

    private bool _watching;

    /// <summary>Счётчик активных фоновых индексаций на кнопке «Индексации».</summary>
    private async Task UpdateIndexingBadgeAsync()
    {
        if (_watching || IsDisposed) return;
        _watching = true;
        try
        {
            var snap = await IndexWatch.SnapshotAsync();
            var busy = snap.Count(i => i.Busy && i.Pid > 0);
            _btnIndexing.Text = busy > 0 ? $"Индексации · {busy}" : "Индексации";
            _btnIndexing.Tint = busy > 0 ? Amber : Fg;
            _btnIndexing.Invalidate();
            if (busy > 0 && _proc == null)
                _busy.Text = $"● фоновых индексаций: {busy} — посмотреть и остановить: «Индексации»";
            else if (busy == 0 && _proc == null)
                _busy.Text = "";
        }
        catch { /* мониторинг не должен мешать работе */ }
        finally { _watching = false; }
    }

    private void SetStatus(string text) => _status.Text = text;

    // ------------------------------------------------------------ строки

    internal sealed record ProjectRow(int Id, string Name, string Root, int Files, int Symbols, long Notes,
        DateTime? Indexed, bool Partial);

    internal sealed record FileRow(string Path, string Lang, int? Lines, string Role, int Symbols);

    internal sealed record SearchRow(string Repo, string Path, string Name, string Kind, int Start, int End, string Signature)
    {
        public string Lines => $"{Start}-{End}";
    }

    internal sealed record NoteRow(long Id, string Path, string? Symbol, string Body, string Source, DateTime Created)
    {
        public string CreatedText => Created.ToLocalTime().ToString("dd.MM HH:mm");
    }
}


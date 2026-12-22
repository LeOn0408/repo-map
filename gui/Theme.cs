using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace RepoMap;

/// <summary>Палитра (тёмная и светлая темы) и общие приёмы оформления.</summary>
internal static class Theme
{
    public static bool IsDark { get; private set; } = true;
    public static Color Bg { get; private set; }
    public static Color Surface { get; private set; }
    public static Color Surface2 { get; private set; }
    public static Color Hover { get; private set; }
    public static Color Border { get; private set; }
    public static Color Fg { get; private set; }
    public static Color Muted { get; private set; }
    public static Color Dim { get; private set; }
    public static Color Accent { get; private set; }
    public static Color AccentDeep { get; private set; }
    /// <summary>Текст на акцентной (залитой) кнопке.</summary>
    public static Color OnAccent { get; private set; }
    public static Color Violet { get; private set; }
    public static Color Green { get; private set; }
    public static Color Amber { get; private set; }
    public static Color Red { get; private set; }
    public static Color SelectBg { get; private set; }

    static Theme() => Apply(LoadDark());

    public static void Apply(bool dark)
    {
        IsDark = dark;
        if (dark)
        {
            // нейтральные тёмно-серые, без синевы
            Bg = Color.FromArgb(30, 30, 32);
            Surface = Color.FromArgb(39, 39, 42);
            Surface2 = Color.FromArgb(46, 46, 50);
            Hover = Color.FromArgb(58, 58, 63);
            Border = Color.FromArgb(63, 63, 68);
            Fg = Color.FromArgb(232, 232, 234);
            Muted = Color.FromArgb(166, 166, 173);
            Dim = Color.FromArgb(118, 118, 126);
            Accent = Color.FromArgb(34, 211, 238);
            AccentDeep = Color.FromArgb(8, 145, 178);
            OnAccent = Color.FromArgb(24, 24, 27);
            Violet = Color.FromArgb(167, 139, 250);
            Green = Color.FromArgb(52, 211, 153);
            Amber = Color.FromArgb(251, 191, 36);
            Red = Color.FromArgb(248, 113, 113);
            SelectBg = Color.FromArgb(32, 66, 76);
        }
        else
        {
            Bg = Color.FromArgb(241, 244, 249);
            Surface = Color.FromArgb(255, 255, 255);
            Surface2 = Color.FromArgb(246, 248, 251);
            Hover = Color.FromArgb(234, 239, 246);
            Border = Color.FromArgb(212, 218, 228);
            // контрастнее: на белом светло-серый текст читается плохо
            Fg = Color.FromArgb(10, 12, 18);
            Muted = Color.FromArgb(45, 52, 64);
            Dim = Color.FromArgb(92, 102, 118);
            Accent = Color.FromArgb(8, 145, 178);
            AccentDeep = Color.FromArgb(14, 116, 144);
            OnAccent = Color.White;
            Violet = Color.FromArgb(124, 58, 237);
            Green = Color.FromArgb(5, 150, 105);
            Amber = Color.FromArgb(217, 119, 6);
            Red = Color.FromArgb(220, 38, 38);
            SelectBg = Color.FromArgb(220, 243, 249);
        }
    }

    // ---- выбор темы: файл настроек, иначе — как в Windows
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "repo-map", "theme.txt");

    private static bool LoadDark()
    {
        try
        {
            if (File.Exists(SettingsPath)) return File.ReadAllText(SettingsPath).Trim() != "light";
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is not int v || v == 0;
        }
        catch { return true; }
    }

    public static void SaveDark(bool dark)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, dark ? "dark" : "light");
        }
        catch { /* не критично */ }
    }

    public static readonly Font Ui = new("Segoe UI", 9.5f);
    public static readonly Font UiSemi = new("Segoe UI Semibold", 9.5f);
    public static readonly Font UiSmall = new("Segoe UI", 8.5f);
    public static readonly Font UiSmallBold = new("Segoe UI Semibold", 8f);
    public static readonly Font Mono = new("Cascadia Mono", 9f);
    public static readonly Font MonoBold = new("Cascadia Mono", 9.5f, FontStyle.Bold);
    public static readonly Font Title = new("Segoe UI Semibold", 15f);
    public static readonly Font Icons = new(IconFontName(), 10f);

    public const string IcStop = "", IcSun = "", IcMoon = "", IcPulse = "";

    /// <summary>Иконки: Segoe Fluent Icons (Win11) или Segoe MDL2 Assets (Win10).</summary>
    public const string IcRefresh = "", IcSync = "", IcAdd = "",
        IcDelete = "", IcBroom = "", IcSearch = "", IcFolder = "",
        IcNote = "", IcCode = "", IcFile = "";

    private static string IconFontName()
    {
        using var fonts = new InstalledFontCollection();
        return fonts.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
    }

    /// <summary>Чёткая сетка ячейки: линия справа и снизу, ровно 1 px, без сглаживания.
    /// Заголовок — линия снизу толще и темнее.</summary>
    public static void CellGrid(Graphics g, Rectangle cell, bool header, bool lastColumn)
    {
        var sm = g.SmoothingMode;
        var po = g.PixelOffsetMode;
        g.SmoothingMode = SmoothingMode.None;
        g.PixelOffsetMode = PixelOffsetMode.None;
        using (var b = new SolidBrush(GridLine))
        {
            if (!lastColumn)
                g.FillRectangle(b, cell.Right - 1, cell.Top, 1, cell.Height);
            if (!header)
                g.FillRectangle(b, cell.Left, cell.Bottom - 1, cell.Width, 1);
        }
        if (header)
            using (var hb = new SolidBrush(HeaderLine))
                g.FillRectangle(hb, cell.Left, cell.Bottom - 2, cell.Width, 2);
        g.SmoothingMode = sm;
        g.PixelOffsetMode = po;
    }

    /// <summary>DataGridView после наших CellPainting всё равно рисует серую линию по левому и
    /// верхнему краю ячеек — рядом с нашей сеткой получается двойная размытая граница.
    /// Закрашиваем её фоном строки (RowPostPaint идёт последним).</summary>
    public static void CoverSystemEdges(DataGridView g, DataGridViewRowPostPaintEventArgs e, Color bg, bool accent)
    {
        var gr = e.Graphics;
        var sm = gr.SmoothingMode;
        gr.SmoothingMode = SmoothingMode.None;
        var rb = e.RowBounds;
        using (var b = new SolidBrush(bg))
        {
            gr.FillRectangle(b, rb.Left, rb.Top, rb.Width, 1);
            foreach (DataGridViewColumn c in g.Columns)
            {
                if (!c.Visible || !c.Displayed) continue;
                var r = g.GetColumnDisplayRectangle(c.Index, false);
                if (r.Width > 0) gr.FillRectangle(b, r.X, rb.Top, 1, rb.Height - 1);
            }
        }
        if (accent)
        {
            var first = g.Columns.GetFirstColumn(DataGridViewElementStates.Visible);
            if (first != null && first.Displayed)
            {
                var r = g.GetColumnDisplayRectangle(first.Index, false);
                using var ab = new SolidBrush(Accent);
                gr.FillRectangle(ab, r.X, rb.Top + 6, 3, rb.Height - 12);
            }
        }
        gr.SmoothingMode = sm;
    }

    /// <summary>Линии сетки таблиц и нижняя линия заголовка.</summary>
    public static Color GridLine => IsDark ? Color.FromArgb(78, 78, 86) : Color.FromArgb(192, 200, 212);
    public static Color HeaderLine => IsDark ? Color.FromArgb(110, 110, 120) : Color.FromArgb(140, 150, 168);

    public static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    public static GraphicsPath Round(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, Rectangle r, int radius, Color fill, Color? border = null)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = Round(r, radius);
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        if (border is { } bc)
        {
            using var pen = new Pen(bc);
            g.DrawPath(pen, path);
        }
    }

    /// <summary>Цвет языка — точка в списке файлов.</summary>
    public static Color LangColor(string lang) => lang switch
    {
        "php" => Color.FromArgb(129, 140, 248),
        "javascript" or "jsx" => Color.FromArgb(250, 204, 21),
        "typescript" or "tsx" => Color.FromArgb(56, 189, 248),
        "python" => Color.FromArgb(74, 222, 128),
        "csharp" => Color.FromArgb(192, 132, 252),
        "markdown" => Color.FromArgb(148, 163, 184),
        "sql" => Color.FromArgb(251, 146, 60),
        "cpp" => Color.FromArgb(244, 114, 182),
        "go" => Color.FromArgb(45, 212, 191),
        "rust" => Color.FromArgb(251, 113, 133),
        "java" or "kotlin" => Color.FromArgb(253, 186, 116),
        "powershell" or "bash" => Color.FromArgb(163, 230, 53),
        "" => Dim,
        _ => Muted,
    };

    // ---------------------------------------------------------------- native

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? app, string? idList);

    /// <summary>Тёмный заголовок окна (Win10 20H1+/Win11) и цвет рамки.</summary>
    public static void DarkTitleBar(Form f)
    {
        try
        {
            var on = IsDark ? 1 : 0;
            DwmSetWindowAttribute(f.Handle, 20, ref on, sizeof(int));          // IMMERSIVE_DARK_MODE
            var caption = ColorTranslator.ToWin32(Bg);
            DwmSetWindowAttribute(f.Handle, 35, ref caption, sizeof(int));     // CAPTION_COLOR (Win11)
            var border = ColorTranslator.ToWin32(Border);
            DwmSetWindowAttribute(f.Handle, 34, ref border, sizeof(int));      // BORDER_COLOR (Win11)
        }
        catch { /* старая Windows — оставляем системный заголовок */ }
    }

    /// <summary>Тёмные полосы прокрутки у таблицы и других контролов.</summary>
    public static void DarkScrollBars(Control c)
    {
        void apply(Control x)
        {
            try { SetWindowTheme(x.Handle, IsDark ? "DarkMode_Explorer" : "Explorer", null); } catch { }
        }
        if (c.IsHandleCreated) apply(c); else c.HandleCreated += (_, _) => apply(c);
        foreach (Control child in c.Controls)
            if (child is ScrollBar) DarkScrollBars(child);
    }

    public static void DoubleBuffer(Control c) =>
        typeof(Control).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(c, true);
}

/// <summary>Кнопка-«таблетка»: иконка + текст, скругление, ховер.</summary>
internal sealed class PillButton : Control
{
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Icon { get; set; } = "";
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color Tint { get; set; } = Theme.Fg;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Primary { get; set; }
    private bool _hover, _down;

    public PillButton(string text, string icon)
    {
        Text = text;
        Icon = icon;
        Cursor = Cursors.Hand;
        Font = Theme.UiSemi;
        Height = 32;
        Margin = new Padding(0, 0, 8, 0);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Width = MeasureWidth();
    }

    private int MeasureWidth()
    {
        var t = TextRenderer.MeasureText(Text, Theme.UiSemi);
        return t.Width + (Icon.Length > 0 ? 30 : 12) + 14;
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Width = MeasureWidth(); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        Color fill, border, fg;
        if (Primary)
        {
            fill = _down ? Theme.AccentDeep : _hover ? Theme.Mix(Theme.Accent, Theme.IsDark ? Color.White : Color.Black, .12f) : Theme.Accent;
            border = fill;
            fg = Theme.OnAccent;
        }
        else
        {
            fill = _down ? Theme.SelectBg : _hover ? Theme.Hover : Theme.Surface2;
            border = _hover ? Theme.Mix(Theme.Border, Tint, .35f) : Theme.Border;
            fg = Tint;
        }
        if (!Enabled) { fill = Theme.Surface; border = Theme.Border; fg = Theme.Dim; }

        Theme.FillRound(g, r, 8, fill, border);
        var x = 12;
        if (Icon.Length > 0)
        {
            TextRenderer.DrawText(g, Icon, Theme.Icons, new Rectangle(x, 0, 18, Height), fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            x += 24;
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x - 8, Height), fg,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
    }
}

/// <summary>Плашка-счётчик в шапке: крупное число + подпись.</summary>
internal sealed class StatChip : Control
{
    private string _value = "—";
    public string Caption { get; }
    public Color Tint { get; }

    public StatChip(string caption, Color tint)
    {
        Caption = caption;
        Tint = tint;
        Size = new Size(132, 44);
        Margin = new Padding(8, 0, 0, 0);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Value { get => _value; set { _value = value; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.FillRound(g, new Rectangle(0, 0, Width - 1, Height - 1), 10, Theme.Surface2, Theme.Border);
        using (var b = new SolidBrush(Tint))
            g.FillEllipse(b, 12, Height / 2 - 4, 8, 8);
        TextRenderer.DrawText(g, _value, Theme.UiSemi, new Rectangle(28, 4, Width - 34, 20), Theme.Fg,
            TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, Caption, Theme.UiSmall, new Rectangle(28, 22, Width - 34, 16), Theme.Muted,
            TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
    }
}

/// <summary>Плоские вкладки с подчёркиванием активной; содержимое — панели.</summary>
internal sealed class TabStrip : Panel
{
    private readonly Panel _bar = new() { Dock = DockStyle.Top, Height = 42 };
    private readonly Panel _body = new() { Dock = DockStyle.Fill };
    private readonly List<(string Title, string Icon, Control Page)> _tabs = new();
    private readonly List<Rectangle> _hit = new();
    private int _active, _hover = -1;
    private readonly Dictionary<int, string> _badges = new();

    public TabStrip()
    {
        Dock = DockStyle.Fill;
        BackColor = Theme.Surface;
        _bar.BackColor = Theme.Surface;
        _body.BackColor = Theme.Surface;
        Theme.DoubleBuffer(_bar);
        _bar.Paint += PaintBar;
        _bar.MouseMove += (_, e) =>
        {
            var i = _hit.FindIndex(r => r.Contains(e.Location));
            if (i != _hover) { _hover = i; _bar.Cursor = i >= 0 ? Cursors.Hand : Cursors.Default; _bar.Invalidate(); }
        };
        _bar.MouseLeave += (_, _) => { _hover = -1; _bar.Invalidate(); };
        _bar.MouseClick += (_, e) =>
        {
            var i = _hit.FindIndex(r => r.Contains(e.Location));
            if (i >= 0) Select(i);
        };
        Controls.Add(_body);
        Controls.Add(_bar);
    }

    public void Add(string title, string icon, Control page)
    {
        page.Dock = DockStyle.Fill;
        page.Visible = _tabs.Count == 0;
        _tabs.Add((title, icon, page));
        _body.Controls.Add(page);
        _bar.Invalidate();
    }

    public void SetBadge(int index, string? text)
    {
        if (string.IsNullOrEmpty(text)) _badges.Remove(index); else _badges[index] = text;
        _bar.Invalidate();
    }

    public void Select(int i)
    {
        if (i == _active || i < 0 || i >= _tabs.Count) return;
        _tabs[_active].Page.Visible = false;
        _active = i;
        _tabs[_active].Page.Visible = true;
        _bar.Invalidate();
    }

    private void PaintBar(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using (var pen = new Pen(Theme.Border))
            g.DrawLine(pen, 0, _bar.Height - 1, _bar.Width, _bar.Height - 1);

        _hit.Clear();
        var x = 14;
        for (var i = 0; i < _tabs.Count; i++)
        {
            var (title, icon, _) = _tabs[i];
            var active = i == _active;
            var fg = active ? Theme.Fg : i == _hover ? Theme.Fg : Theme.Muted;
            var tw = TextRenderer.MeasureText(title, Theme.UiSemi).Width;
            var badge = _badges.GetValueOrDefault(i);
            var bw = badge != null ? TextRenderer.MeasureText(badge, Theme.UiSmallBold).Width + 12 : 0;
            var w = 22 + tw + (bw > 0 ? bw + 6 : 0) + 16;
            var r = new Rectangle(x, 0, w, _bar.Height);
            _hit.Add(r);

            if (i == _hover && !active)
                Theme.FillRound(g, new Rectangle(x, 6, w, _bar.Height - 12), 7, Theme.Surface2);

            TextRenderer.DrawText(g, icon, Theme.Icons, new Rectangle(x + 8, 0, 16, _bar.Height),
                active ? Theme.Accent : fg, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, title, Theme.UiSemi, new Rectangle(x + 30, 0, tw + 4, _bar.Height), fg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
            if (badge != null)
            {
                var br = new Rectangle(x + 30 + tw + 6, _bar.Height / 2 - 9, bw, 18);
                Theme.FillRound(g, br, 9, active ? Theme.SelectBg : Theme.Surface2);
                TextRenderer.DrawText(g, badge, Theme.UiSmallBold, br, active ? Theme.Accent : Theme.Muted,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            }
            if (active)
            {
                using var b = new SolidBrush(Theme.Accent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var path = Theme.Round(new Rectangle(x + 8, _bar.Height - 3, w - 16, 3), 1);
                g.FillPath(b, path);
            }
            x += w + 4;
        }
    }
}

/// <summary>Поле ввода в скруглённой рамке с иконкой слева.</summary>
internal sealed class SearchField : Panel
{
    public TextBox Box { get; } = new();
    private readonly string _icon;
    private bool _focus;

    public SearchField(string placeholder, string icon = Theme.IcSearch, Font? font = null)
    {
        _icon = icon;
        Height = 34;
        Padding = new Padding(icon.Length > 0 ? 32 : 12, 8, 10, 6);
        BackColor = Theme.Surface;
        Theme.DoubleBuffer(this);
        Box.BorderStyle = BorderStyle.None;
        Box.BackColor = Theme.Bg;
        Box.ForeColor = Theme.Fg;
        Box.Font = font ?? Theme.Ui;
        Box.PlaceholderText = placeholder;
        Box.Dock = DockStyle.Fill;
        Box.GotFocus += (_, _) => { _focus = true; Invalidate(); };
        Box.LostFocus += (_, _) => { _focus = false; Invalidate(); };
        Controls.Add(Box);
        Click += (_, _) => Box.Focus();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.FillRound(g, new Rectangle(0, 0, Width - 1, Height - 1), 8, Theme.Bg, _focus ? Theme.AccentDeep : Theme.Border);
        if (_icon.Length > 0)
            TextRenderer.DrawText(g, _icon, Theme.Icons, new Rectangle(8, 0, 18, Height),
                _focus ? Theme.Accent : Theme.Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
    }
}

using System.ComponentModel;
using static RepoMap.Theme;

namespace RepoMap;

/// <summary>Окно «Фоновые индексации»: что сейчас работает с индексом и кнопки остановки.</summary>
internal sealed class IndexingForm : Form
{
    private readonly DataGridView _grid = new();
    private readonly BindingList<IndexWatch.Item> _rows = new();
    private readonly Label _summary = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private readonly PillButton _stopSel = new("Остановить выбранное", IcStop) { Tint = Red };
    private readonly PillButton _stopBusy = new("Остановить все активные", IcStop) { Primary = true };
    private readonly Action<string> _report;

    public IndexingForm(Action<string> report)
    {
        _report = report;
        Text = "Фоновые индексации — repo-map";
        BackColor = Bg;
        ForeColor = Fg;
        Font = Ui;
        Size = new Size(1040, 520);
        MinimumSize = new Size(760, 360);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        HandleCreated += (_, _) => DarkTitleBar(this);

        var head = new Panel { Dock = DockStyle.Top, Height = 74, BackColor = Bg, Padding = new Padding(18, 14, 18, 8) };
        head.Controls.Add(new Label
        {
            Text = "Процессы repomap.py (MCP-серверы агентов, запуски из GUI) и транзакции индекса в базе. " +
                   "«Активен» — сейчас читает диск или пишет в индекс. Остановка процесса MCP-сервера отключит repomap " +
                   "в той сессии агента — её нужно будет перезапустить.",
            Dock = DockStyle.Fill, ForeColor = Muted, Font = UiSmall,
        });

        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 56, BackColor = Bg, Padding = new Padding(18, 10, 18, 12),
            FlowDirection = FlowDirection.RightToLeft,
        };
        var close = new PillButton("Закрыть", "");
        close.Click += (_, _) => Close();
        bar.Controls.Add(close);
        bar.Controls.Add(_stopBusy);
        bar.Controls.Add(_stopSel);
        _summary.AutoSize = true;
        _summary.ForeColor = Muted;
        _summary.Margin = new Padding(0, 8, 16, 0);
        bar.Controls.Add(_summary);

        _grid.Dock = DockStyle.Fill;
        _grid.AutoGenerateColumns = false;
        _grid.BackgroundColor = Surface;
        _grid.BorderStyle = BorderStyle.None;
        _grid.EnableHeadersVisualStyles = false;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.None;
        _grid.AdvancedCellBorderStyle.All = DataGridViewAdvancedCellBorderStyle.None;
        _grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        _grid.GridColor = Surface;
        _grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Surface, ForeColor = Dim, SelectionBackColor = Surface, Font = UiSmallBold,
            Padding = new Padding(10, 0, 10, 0),
        };
        _grid.ColumnHeadersHeight = 34;
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Surface, ForeColor = Fg, SelectionBackColor = SelectBg, SelectionForeColor = Fg,
            Padding = new Padding(10, 0, 10, 0),
        };
        _grid.RowHeadersVisible = false;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.ReadOnly = true;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = true;
        _grid.RowTemplate.Height = 32;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _grid.DataSource = _rows;
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "СОСТОЯНИЕ", Name = "Busy", DataPropertyName = "Busy", FillWeight = 13 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "ЧТО", Name = "Kind", DataPropertyName = "Kind", FillWeight = 10 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "PID", Name = "Pid", DataPropertyName = "Pid", FillWeight = 8 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "ЗАПУСТИЛ", Name = "Owner", DataPropertyName = "Owner", FillWeight = 12 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "С", Name = "Started", DataPropertyName = "Started", FillWeight = 10 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "ОП/С", Name = "OpsPerSec", DataPropertyName = "OpsPerSec", FillWeight = 8 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "ПОДРОБНОСТИ", Name = "Details", DataPropertyName = "Details", FillWeight = 39 });
        Theme.DoubleBuffer(_grid);
        DarkScrollBars(_grid);
        _grid.CellPainting += PaintCell;
        _grid.RowPostPaint += (_, e) =>
        {
            var sel = (e.State & DataGridViewElementStates.Selected) != 0;
            CoverSystemEdges(_grid, e, sel ? SelectBg : Surface, false);
        };

        var card = new Panel { Dock = DockStyle.Fill, BackColor = Bg, Padding = new Padding(18, 0, 18, 0) };
        card.Controls.Add(_grid);
        Controls.Add(card);
        Controls.Add(bar);
        Controls.Add(head);

        _stopSel.Click += async (_, _) =>
        {
            var sel = _grid.SelectedRows.Cast<DataGridViewRow>().Select(r => _rows[r.Index]).Where(x => x.Pid > 0).ToList();
            await StopAsync(sel);
        };
        _stopBusy.Click += async (_, _) => await StopAsync(_rows.Where(x => x.Busy && x.Pid > 0).ToList());

        _timer.Tick += async (_, _) => await RefreshAsync();
        Shown += async (_, _) => { await RefreshAsync(); _timer.Start(); };
        FormClosed += (_, _) => _timer.Dispose();
    }

    private async Task StopAsync(List<IndexWatch.Item> items)
    {
        if (items.Count == 0) { _summary.Text = "нечего останавливать"; return; }
        var list = string.Join("\n", items.Select(i => $"• {(i.Kind == "db" ? "транзакция" : "процесс")} {i.Pid} ({i.Owner}) — {i.Details}"));
        if (MessageBox.Show(this, "Остановить?\n\n" + list + "\n\nНезавершённая индексация откатится; заметки не пострадают.",
                "repo-map", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        // сначала транзакции (откат), потом процессы
        var msgs = new List<string>();
        foreach (var it in items.OrderBy(i => i.Kind == "db" ? 0 : 1))
            msgs.Add(await IndexWatch.StopAsync(it));
        var text = string.Join("; ", msgs);
        _summary.Text = text;
        _report(text);
        await RefreshAsync();
    }

    private bool _refreshing;

    private async Task RefreshAsync()
    {
        if (_refreshing || IsDisposed) return;
        _refreshing = true;
        try
        {
            var keep = _grid.SelectedRows.Cast<DataGridViewRow>().Select(r => (_rows[r.Index].Kind, _rows[r.Index].Pid)).ToHashSet();
            var snap = await IndexWatch.SnapshotAsync();
            if (IsDisposed) return;
            _rows.RaiseListChangedEvents = false;
            _rows.Clear();
            foreach (var it in snap.OrderByDescending(i => i.Busy).ThenBy(i => i.Kind).ThenBy(i => i.Started)) _rows.Add(it);
            _rows.RaiseListChangedEvents = true;
            _rows.ResetBindings();
            _grid.ClearSelection();
            for (var i = 0; i < _rows.Count; i++)
                if (keep.Contains((_rows[i].Kind, _rows[i].Pid))) _grid.Rows[i].Selected = true;
            var busy = snap.Count(i => i.Busy);
            _summary.Text = busy == 0 ? $"активных индексаций нет · процессов: {snap.Count(i => i.Kind == "process")}"
                                      : $"активно: {busy}";
            _stopBusy.Enabled = busy > 0;
        }
        finally { _refreshing = false; }
    }

    private void PaintCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.Graphics is null || e.ColumnIndex < 0) return;
        var g = e.Graphics;
        if (e.RowIndex == -1)
        {
            using (var b = new SolidBrush(Surface2)) g.FillRectangle(b, e.CellBounds);
            CellGrid(g, e.CellBounds, header: true, lastColumn: e.ColumnIndex == _grid.Columns.Count - 1);
            TextRenderer.DrawText(g, e.FormattedValue?.ToString(), UiSmallBold, Rectangle.Inflate(e.CellBounds, -10, 0), Dim,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            e.Handled = true;
            return;
        }
        if (e.RowIndex >= _rows.Count) return;
        var it = _rows[e.RowIndex];
        var sel = (e.State & DataGridViewElementStates.Selected) != 0;
        using (var b = new SolidBrush(sel ? SelectBg : Surface)) g.FillRectangle(b, e.CellBounds);
        CellGrid(g, e.CellBounds, header: false, lastColumn: e.ColumnIndex == _grid.Columns.Count - 1);
        var r = new Rectangle(e.CellBounds.Left + 10, e.CellBounds.Top, e.CellBounds.Width - 20, e.CellBounds.Height);
        const TextFormatFlags f = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        switch (_grid.Columns[e.ColumnIndex].Name)
        {
            case "Busy":
                var c = it.Busy ? Amber : Green;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(c)) g.FillEllipse(b, r.Left, r.Top + r.Height / 2 - 4, 8, 8);
                TextRenderer.DrawText(g, it.Busy ? "активен" : "простаивает", UiSemi,
                    new Rectangle(r.Left + 16, r.Top, r.Width - 16, r.Height), it.Busy ? Amber : Muted, f);
                break;
            case "Kind": TextRenderer.DrawText(g, it.Kind == "db" ? "транзакция" : "процесс", Ui, r, Fg, f); break;
            case "Pid": TextRenderer.DrawText(g, it.Pid.ToString(), Mono, r, Muted, f); break;
            case "Owner": TextRenderer.DrawText(g, it.Owner, UiSemi, r, Accent, f); break;
            case "Started":
                var s = it.Started is { } d ? (DateTime.Now - d).TotalMinutes < 60
                    ? $"{(int)(DateTime.Now - d).TotalMinutes} мин назад" : d.ToString("dd.MM HH:mm") : "—";
                TextRenderer.DrawText(g, s, Ui, r, Muted, f); break;
            case "OpsPerSec": TextRenderer.DrawText(g, it.Kind == "db" ? "—" : it.OpsPerSec.ToString("0"), Mono, r, Muted, f); break;
            case "Details": TextRenderer.DrawText(g, it.Details, Ui, r, Muted, f); break;
        }
        e.Handled = true;
    }
}

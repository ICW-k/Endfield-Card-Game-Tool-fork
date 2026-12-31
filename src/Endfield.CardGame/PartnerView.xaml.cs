// SPDX-License-Identifier: AGPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame;

// Partner hand memo: a no-activate floating window (same Surface mechanism as the
// dock) so clicking it never steals focus from the game. All controls are buttons
// and a drag grip; there is no text box. The notes only drive its own derivation
// and never change the automatic engine.
public partial class PartnerView : UserControl
{
    private readonly MainWindow? _host;
    private readonly Overlay? _parent;
    private readonly PartnerMemo _memo = new();
    private readonly Style _flat;
    private TableDisplay? _lastM;
    private Preferences? _lastOpt;
    private MemoView? _lastView;
    private VersionKey? _version;
    private bool _folded;
    private bool _dirty = true;
    private Point? _anchor;
    private Point? _tileAnchor;
    private Point? _tileOrigin;
    private bool _tileMoved;
    private bool _english;

    internal double ContentWidth { get; private set; } = 288;
    internal double ContentHeight { get; private set; } = 200;

    private static readonly Brush Bg = Frozen(0xF2, 0x1A, 0x1B, 0x1E);
    private static readonly Brush TextB = Frozen(0xFA, 0xFA, 0xF8);
    private static readonly Brush Subtle = Frozen(0xC1, 0xC2, 0xC6);
    private static readonly Brush Accent = Frozen(0xFF, 0xF2, 0x00);
    private static readonly Brush Ink = Frozen(0x19, 0x1A, 0x1D);
    private static readonly Brush Warn = Frozen(0xFF, 0xB0, 0x20);
    private static readonly Brush Dim = Frozen(0x7E, 0x81, 0x87);
    private static readonly Brush Faint = Frozen(0x8F, 0x92, 0x98);
    private static readonly Brush FootDim = Frozen(0x83, 0x86, 0x8C);
    private static readonly Brush StepBg = Frozen(0x0E, 0xFF, 0xFF, 0xFF);
    private static readonly Brush StepBorder = Frozen(0x1A, 0xFF, 0xFF, 0xFF);
    private static readonly Brush RuleSoft = Frozen(0x1F, 0xFF, 0xFF, 0xFF);
    private static readonly Brush BtnFg = Frozen(0xB9, 0xBC, 0xC2);
    private static readonly Brush RemFg = Frozen(0xA9, 0xAC, 0xB2);
    private static readonly Brush SummaryBg = Frozen(0x13, 0xFF, 0xF2, 0x00);
    private static readonly Brush SummaryRed = Frozen(0x29, 0xDC, 0x46, 0x32);
    private static readonly Brush RedBorder = Frozen(0xE0, 0x6A, 0x55);
    private static readonly Brush RedText = Frozen(0xFF, 0xB3, 0xA5);
    private static readonly Brush DerivedBg = Frozen(0x21, 0xFF, 0xF2, 0x00);
    private static readonly Brush DerivedBorder = Frozen(0xD9, 0xFF, 0xF2, 0x00);
    private static readonly Brush BoundMinBg = Frozen(0x14, 0xFF, 0xF2, 0x00);
    private static readonly Brush BoundMinBorder = Frozen(0xBF, 0xFF, 0xF2, 0x00);
    private static readonly Brush RowRed = Frozen(0x29, 0xDC, 0x46, 0x32);
    private static readonly Brush ChipBorder = Frozen(0x2E, 0xFF, 0xFF, 0xFF);
    private static readonly Brush MutedLine = Frozen(0x9F, 0xA2, 0xA8);
    private static readonly Brush TitleText = Frozen(0xE7, 0xE8, 0xEA);

    private static Brush Frozen(byte r, byte g, byte b) => Frozen(0xFF, r, g, b);
    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public PartnerView()
    {
        InitializeComponent();
        _flat = (Style)FindResource("PvFlat");
        // Design-time / standalone fallback.
        if (System.ComponentModel.DesignerProperties.GetIsInDesignMode(this)) RebuildEmpty();
    }

    internal PartnerView(MainWindow host, Overlay parent) : this()
    {
        _host = host;
        _parent = parent;
    }

    private void RebuildEmpty()
    {
        Root.Width = 288;
        Root.Padding = new Thickness(8, 8, 11, 7);
        Root.Height = double.NaN;
        Root.Child = new StackPanel { Children = { Text("搭档手牌", 16.5, TextB, FontWeights.Bold) } };
    }

    // Called from Overlay.Render every tick while the window should be visible.
    internal void Update(TableDisplay m, Preferences options)
    {
        if (m.Playing is not { } p || p.Outside is not { } outside) return;
        var partner = p.Landlord == Seat.Left ? Seat.Right : Seat.Left;
        bool changed = _memo.Sync(p, partner);
        _lastM = m;
        _lastOpt = options;
        bool folded = !options.PartnerOpen;
        if (changed || _dirty || p.Version != _version || folded != _folded || _english != English)
        {
            _version = p.Version;
            _folded = folded;
            _english = English;
            _dirty = false;
            Rebuild(m, options, p, outside, partner);
        }
    }

    internal void RefreshNow()
    {
        _dirty = true;
    }

    private void Rebuild(TableDisplay m, Preferences options, Position p, Cards outside, Seat partner)
    {
        var view = _memo.Compute(outside, p.Counts.Get(partner), p.Counts.Get(p.Landlord));
        _lastView = view;
        if (!options.PartnerOpen)
        {
            BuildTile(p.Counts.Get(partner));
            MeasureContent(48, 48);
            return;
        }
        BuildExpanded(p, view, partner);
        MeasureContent(288, double.NaN);
    }

    private void MeasureContent(double width, double? height)
    {
        double? fixedHeight = height is { } h && !double.IsNaN(h) ? h : null;
        Root.Width = width;
        Root.Padding = width <= 48 ? new Thickness(0) : new Thickness(8, 8, 11, 7);
        Root.Height = fixedHeight ?? double.NaN;
        Root.Measure(new Size(width, double.PositiveInfinity));
        ContentWidth = width;
        ContentHeight = fixedHeight ?? Math.Max(40, Root.DesiredSize.Height);
    }

    /* ---------------- folded 1:1 tile ---------------- */
    private void BuildTile(int partnerRemaining)
    {
        var grid = new Grid();
        grid.Children.Add(new Rectangle { Fill = Accent, Width = 3, HorizontalAlignment = HorizontalAlignment.Left });
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(Text(Tr("搭", "P"), 15, TextB, FontWeights.Bold, cn: true));
        var n = Text(partnerRemaining.ToString(), 9, Subtle, FontWeights.SemiBold, display: true);
        n.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(n);
        grid.Children.Add(stack);
        if (_memo.HasData)
        {
            var dot = new Ellipse { Width = 5, Height = 5, Fill = Accent, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 6, 0) };
            grid.Children.Add(dot);
        }
        var tile = new Border
        {
            Width = 48, Height = 48, Background = Bg, Cursor = Cursors.Hand, Child = grid,
            ToolTip = Tr("搭档手牌 · 拖动移动 / 点击展开", "Partner notes · drag to move / click to expand")
        };
        tile.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;
            _tileAnchor = _tileOrigin = PointToScreen(e.GetPosition(this));
            _tileMoved = false;
            tile.CaptureMouse();
            e.Handled = true;
        };
        tile.PreviewMouseMove += (_, e) =>
        {
            if (_tileAnchor is not { } last || _tileOrigin is not { } origin || e.LeftButton != MouseButtonState.Pressed) return;
            var current = PointToScreen(e.GetPosition(this));
            if (!_tileMoved && (Math.Abs(current.X - origin.X) > 3 || Math.Abs(current.Y - origin.Y) > 3)) _tileMoved = true;
            if (_tileMoved) _parent?.MovePartner(current - last);
            _tileAnchor = current;
        };
        tile.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;
            bool moved = _tileMoved;
            _tileAnchor = null;
            _tileOrigin = null;
            tile.ReleaseMouseCapture();
            if (moved) _parent?.CommitPartnerMove();
            else _host?.ApplyPartnerOpen(true);
            e.Handled = true;
        };
        tile.LostMouseCapture += (_, _) =>
        {
            if (_tileAnchor.HasValue)
            {
                _tileAnchor = null;
                _tileOrigin = null;
                _parent?.CommitPartnerMove();
            }
        };
        Root.Child = tile;
    }

    /* ---------------- expanded ---------------- */
    private void BuildExpanded(Position p, MemoView view, Seat partner)
    {
        bool dense = view.Rows.Length > 10;
        double rowH = dense ? 17.5 : 21, stepH = dense ? 15 : 18;
        int partnerRemaining = p.Counts.Get(partner);
        var body = new StackPanel();

        // header
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var grip = new Border
        {
            Width = 12, Height = 34, Background = Brushes.Transparent, Cursor = Cursors.SizeAll, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 7, 0), ToolTip = Tr("拖动（不抢焦点）", "Drag (does not steal focus)")
        };
        var gripPath = new Path
        {
            Fill = Frozen(0xFF, 0x98, 0x9A, 0x9C), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            Data = Geometry.Parse("M0,0 H2 V3 H0 Z M6,0 H8 V3 H6 Z M0,7 H2 V10 H0 Z M6,7 H8 V10 H6 Z M0,14 H2 V17 H0 Z M6,14 H8 V17 H6 Z")
        };
        grip.Child = gripPath;
        grip.MouseLeftButtonDown += StartMove;
        grip.MouseMove += MoveDrag;
        grip.MouseLeftButtonUp += EndDrag;
        grip.LostMouseCapture += LostDrag;
        header.Children.Add(grip);

        var titles = new StackPanel { Margin = new Thickness(0, 1, 0, 0) };
        var over = Text("//  P A R T N E R", 9.5, Subtle, FontWeights.SemiBold, display: true);
        titles.Children.Add(over);
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        titleRow.Children.Add(Text(Tr("搭档手牌", "Partner hand"), 16.5, TextB, FontWeights.Bold));
        var scope = new Border
        {
            BorderBrush = ChipBorder, BorderThickness = new Thickness(1), Padding = new Thickness(4, 0, 4, 0),
            Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = Text(Tr("仅拓荒者", "Pioneer"), 9, Subtle, FontWeights.SemiBold)
        };
        titleRow.Children.Add(scope);
        titles.Children.Add(titleRow);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);

        var rem = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        var remTop = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        remTop.Children.Add(Text(Tr("余", "Left"), 10, Subtle));
        remTop.Children.Add(new TextBlock { Text = partnerRemaining.ToString(), FontFamily = DisplayFont, FontSize = 21, FontWeight = FontWeights.Bold, Foreground = TextB, Margin = new Thickness(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Bottom });
        rem.Children.Add(remTop);
        var known = Text(view.Conflict != null ? Tr("已定 —", "Known —") : Tr($"已定 {view.PartnerKnown}/{partnerRemaining}", $"Known {view.PartnerKnown}/{partnerRemaining}"), 9, Faint, display: true);
        known.HorizontalAlignment = HorizontalAlignment.Right;
        known.Margin = new Thickness(0, 3, 0, 0);
        rem.Children.Add(known);
        Grid.SetColumn(rem, 2);
        header.Children.Add(rem);

        var fold = new Button
        {
            Style = _flat, Width = 21, Height = 21, Background = Brushes.Transparent, BorderBrush = Frozen(0x2E, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1), Foreground = Subtle, Content = "⊡", FontSize = 11, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(5, 1, 0, 0), ToolTip = Tr("折叠为 1:1 小方块", "Collapse to a 1:1 tile")
        };
        fold.Click += (_, _) => _host?.ApplyPartnerOpen(false);
        Grid.SetColumn(fold, 3);
        header.Children.Add(fold);
        body.Children.Add(header);

        // quick max-card chips (single line, top ranks down to 9 only)
        var quick = new Border { BorderBrush = RuleSoft, BorderThickness = new Thickness(0, 1, 0, 1), Padding = new Thickness(0, dense ? 3 : 4, 0, dense ? 3 : 4), Margin = new Thickness(0, dense ? 4 : 4, 0, 0) };
        var quickGrid = new Grid();
        quickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        quickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var qLabel = Text(Tr("最大牌", "Max"), 10.5, Subtle);
        qLabel.VerticalAlignment = VerticalAlignment.Center;
        qLabel.Margin = new Thickness(0, 0, 6, 0);
        qLabel.ToolTip = Tr("搭档最大牌：选中的点数至少 1 张，以上点数搭档为 0；只列出余牌中不小于 9 的点数", "Partner max card: at least one of the chosen rank, all higher ranks belong to the landlord");
        quickGrid.Children.Add(qLabel);
        var chips = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        chips.Children.Add(Chip("—", null, _memo.MaxBound == null, dense, Tr("清除搭档最大牌约束（手填的值保留；要全部恢复默认点『清空』）", "Clear the max-card rule (manual entries stay; use Clear to reset everything)")));
        foreach (int r in view.AvailableQuickRanks)
        {
            string label = r == 14 ? Tr("大", "BJ") : r == 13 ? Tr("小", "SJ") : Cards.Names[r];
            chips.Children.Add(Chip(label, r, _memo.MaxBound == r, dense,
                Tr($"搭档最大牌 = {Cards.Label(r)}（至少 1 张；以上点数搭档为 0）", $"Partner max = {Cards.Label(r)} (at least one; higher ranks are zero)")));
        }
        Grid.SetColumn(chips, 1);
        quickGrid.Children.Add(chips);
        quick.Child = quickGrid;
        body.Children.Add(quick);

        // column headers
        var cols = new Grid { Height = 18, Margin = new Thickness(0, 0, 0, 0) };
        AddColumns(cols);
        AddColText(cols, 0, Tr("点数", "Rank"), TextAlignment.Left, 2);
        AddColText(cols, 1, Tr("余", "Left"), TextAlignment.Center, 0);
        AddColText(cols, 2, Tr("地主", "Warlord"), TextAlignment.Center, 0);
        AddColText(cols, 3, Tr("搭档", "Partner"), TextAlignment.Center, 0);
        body.Children.Add(cols);

        // rows
        foreach (var row in view.Rows)
        {
            var g = new Grid { Height = rowH, Background = row.Conflict != null ? RowRed : Brushes.Transparent };
            AddColumns(g);
            var name = Text(Cards.Label(row.Rank), row.Rank >= 13 ? (dense ? 10 : 10.5) : (dense ? 11.5 : 12.5), TextB, FontWeights.Bold, display: true);
            name.VerticalAlignment = VerticalAlignment.Center;
            name.Margin = new Thickness(2, 0, 0, 0);
            Grid.SetColumn(name, 0);
            g.Children.Add(name);
            var remCell = Text(row.Total.ToString(), dense ? 10.5 : 11.5, RemFg, FontWeights.SemiBold, display: true);
            remCell.HorizontalAlignment = HorizontalAlignment.Center;
            remCell.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(remCell, 1);
            g.Children.Add(remCell);
            var l = Step(row, false, dense, stepH);
            l.Margin = new Thickness(0, 0, 3, 0);
            Grid.SetColumn(l, 2);
            g.Children.Add(l);
            var prt = Step(row, true, dense, stepH);
            Grid.SetColumn(prt, 3);
            g.Children.Add(prt);
            body.Children.Add(g);
        }

        // summary
        body.Children.Add(BuildSummary(p, view, partnerRemaining, dense));

        // footer
        var foot = new Grid { Margin = new Thickness(0, dense ? 4 : 6, 0, 0) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var footL = Text(Tr("仅记录推算 · 不改自动出牌", "Notes only · auto play unchanged"), 9.5, FootDim);
        footL.VerticalAlignment = VerticalAlignment.Center;
        footL.ToolTip = Tr("小窗只做记录与推算，不改变自动出牌引擎（当前仍为 HyperDou-Net）", "The notes only help your own reading; the auto engine is unchanged");
        foot.Children.Add(footL);
        var footR = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var clear = new Button
        {
            Style = _flat, Background = Brushes.Transparent, Padding = new Thickness(0, 0, 2, 0),
            Content = new TextBlock { Text = Tr("清空", "Clear") + "  ", FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = RemFg, TextDecorations = TextDecorations.Underline },
            ToolTip = Tr("清空所有手填数值与最大牌约束，全部恢复为默认未知", "Clear all manual counts and the max-card rule")
        };
        clear.Click += (_, _) =>
        {
            _memo.ClearAll();
            Log("clear");
            RefreshUi();
        };
        footR.Children.Add(clear);
        var help = new Border
        {
            Width = 12, Height = 12, CornerRadius = new CornerRadius(6), BorderBrush = FootDim, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 0, 0),
            ToolTip = Tr("＋：未知→至少1，逐步增加；达到余牌数自动确定。−：未知→确定0，之后减少。点数字：至少 ⇄ 确定。两侧合计 = 余；一侧确定会推出另一侧并锁定。『—』只清除最大牌约束，手填数值保留；『清空』恢复全部默认。",
                "+: unknown -> at least 1; -: unknown -> exact 0; tap the number to switch at-least / exact. One exact side derives the other. — only clears the max rule; Clear resets everything."),
            Child = new TextBlock { Text = "?", FontSize = 8.5, Foreground = FootDim, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        footR.Children.Add(help);
        Grid.SetColumn(footR, 1);
        foot.Children.Add(footR);
        body.Children.Add(foot);

        Root.Child = body;
        Root.Background = Bg;
    }

    private static readonly FontFamily DisplayFont = new("Bahnschrift, Microsoft YaHei UI");
    private static readonly FontFamily CnFont = new("Microsoft YaHei UI, Segoe UI");

    private TextBlock Text(string text, double size, Brush fg, FontWeight? weight = null, bool display = false, bool cn = false)
    {
        return new TextBlock
        {
            Text = text, FontSize = size, Foreground = fg, FontWeight = weight ?? FontWeights.Normal,
            FontFamily = display ? DisplayFont : CnFont, VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static void AddColumns(Grid g)
    {
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
    }

    private void AddColText(Grid g, int col, string text, TextAlignment align, double leftPad)
    {
        var t = Text(text, 10, Faint);
        t.HorizontalAlignment = col == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        t.TextAlignment = align;
        t.VerticalAlignment = VerticalAlignment.Center;
        t.Margin = new Thickness(leftPad, 0, 0, 0);
        Grid.SetColumn(t, col);
        g.Children.Add(t);
    }

    private Button Chip(string label, int? rank, bool on, bool dense, string tip)
    {
        var btn = new Button
        {
            Style = _flat, Content = label, Height = dense ? 17 : 18, MinWidth = dense ? 17 : 18, Padding = new Thickness(dense ? 2 : 3, 0, dense ? 2 : 3, 0),
            Margin = new Thickness(0, 0, 2, 0), FontFamily = DisplayFont, FontSize = dense ? 10 : 10.5, FontWeight = FontWeights.SemiBold,
            Background = on ? Accent : Brushes.Transparent, Foreground = on ? Ink : Subtle,
            BorderBrush = on ? Accent : ChipBorder, BorderThickness = new Thickness(1), ToolTip = tip
        };
        btn.Click += (_, _) =>
        {
            if (rank is { } r) _memo.SetBound(r); else _memo.ClearBound();
            Log(rank is null ? "clearBound" : "bound", rank);
            RefreshUi();
        };
        return btn;
    }

    private Grid Step(MemoCellView row, bool partnerSide, bool dense, double stepH)
    {
        var mode = partnerSide ? row.PartnerMode : row.LandlordMode;
        var val = partnerSide ? row.PartnerVal : row.LandlordVal;
        var from = partnerSide ? row.PartnerFrom : row.LandlordFrom;
        int? upper = partnerSide ? row.PartnerUpper : row.LandlordUpper;
        bool locked = partnerSide ? row.PartnerLocked : row.LandlordLocked;
        bool conflict = row.Conflict != null;
        string selfName = partnerSide ? Tr("搭档", "Partner") : Tr("地主", "Warlord");
        string otherName = partnerSide ? Tr("地主", "Warlord") : Tr("搭档", "Partner");
        string rankName = Cards.Label(row.Rank);

        string valueText, tip;
        Brush bg, border, fg;
        if (conflict)
        {
            valueText = mode == MemoMode.Exact ? "=" + val : mode == MemoMode.Min ? "≥" + val : "?";
            tip = row.Conflict!;
            bg = SummaryRed; border = RedBorder; fg = RedText;
        }
        else if (mode == MemoMode.Unknown)
        {
            valueText = "?";
            tip = Tr("未知：＋ 设为至少 1；− 设为确定 0；点数字设为确定 0", "Unknown: + sets at least 1; - sets exact 0; tap the number for exact 0");
            if (upper != null && upper < row.Total)
                tip += Tr($"，推算{selfName}最多 {upper} 张", $" (at most {upper})");
            bg = Brushes.Transparent; border = Brushes.Transparent; fg = Dim;
        }
        else if (mode == MemoMode.Min)
        {
            valueText = "≥" + val;
            if (from == MemoFrom.Bound)
            {
                bg = BoundMinBg; border = BoundMinBorder; fg = Accent;
                tip = Tr($"推算：搭档最大牌 = {Cards.Label(_memo.MaxBound ?? 0)}，至少 1 张；点数字可改为确定，＋ 可加到更多", "Derived from the partner max rule; tap to confirm exact");
            }
            else
            {
                bg = Brushes.Transparent; border = Brushes.Transparent; fg = TextB;
                tip = Tr($"至少 {val} 张：点数字改为确定 {val}；＋ 增加；− 减少", $"At least {val}: tap for exact {val}; + / - adjust");
            }
        }
        else
        {
            valueText = "=" + val;
            if (from == MemoFrom.User)
            {
                bg = Accent; border = Accent; fg = Ink;
                tip = Tr($"确定 {val} 张：点数字改为至少 {val}；＋ / − 调整", $"Exact {val}: tap to switch to at least {val}; + / - adjust");
            }
            else
            {
                bg = DerivedBg; border = DerivedBorder; fg = Accent;
                tip = from switch
                {
                    MemoFrom.Bound => Tr("推算：搭档最大牌约束", "Derived from the partner max rule"),
                    MemoFrom.Opp => Tr($"推算：由{otherName}确定张数推出", $"Derived from {otherName}'s exact count"),
                    _ => Tr($"推算：{selfName}余牌已全部确定", $"Derived: {selfName}'s cards are fully known")
                };
            }
        }

        var g = new Grid { Height = stepH, Background = StepBg };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });

        Button Mini(string glyph, string miniTip, Action onClick, bool disabled)
        {
            var b = new Button
            {
                Style = _flat, Content = glyph, Background = Brushes.Transparent, Foreground = BtnFg, FontFamily = DisplayFont,
                FontSize = dense ? 12 : 13, FontWeight = FontWeights.SemiBold, ToolTip = miniTip, IsHitTestVisible = !disabled,
                Opacity = disabled ? .4 : 1
            };
            b.Click += (_, _) => onClick();
            return b;
        }

        var dec = Mini("−", Tr("−：减少 / 未知时设为确定 0", "-: decrease / exact 0 when unknown"), () => Click(row.Rank, partnerSide, MemoAction.Dec), locked);
        Grid.SetColumn(dec, 0);
        g.Children.Add(dec);

        var content = new TextBlock { FontFamily = DisplayFont, FontSize = dense ? 11 : 12, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        if (mode == MemoMode.Unknown && !conflict && upper != null && upper < row.Total)
        {
            content.Inlines.Add(new Run("?"));
            content.Inlines.Add(new Run("≤" + upper) { FontSize = 8.5, FontWeight = FontWeights.SemiBold, Foreground = RemFg, BaselineAlignment = BaselineAlignment.Baseline });
        }
        else content.Text = valueText;
        content.Foreground = fg;
        var valBtn = new Button
        {
            Style = _flat, Content = content, Background = bg, BorderBrush = border, BorderThickness = new Thickness(1),
            ToolTip = tip, IsHitTestVisible = !locked, Opacity = locked && from == MemoFrom.User ? .55 : 1,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch
        };
        valBtn.Click += (_, _) => Click(row.Rank, partnerSide, MemoAction.Toggle);
        Grid.SetColumn(valBtn, 1);
        g.Children.Add(valBtn);

        var inc = Mini("+", Tr("＋：增加 / 未知时设为至少 1", "+: increase / at least 1 when unknown"), () => Click(row.Rank, partnerSide, MemoAction.Inc), locked);
        Grid.SetColumn(inc, 2);
        g.Children.Add(inc);
        g.ToolTip = null;
        return g;
    }

    private Border BuildSummary(Position p, MemoView view, int partnerRemaining, bool dense)
    {
        var stack = new StackPanel();
        bool conflict = view.Conflict != null;
        Brush bg = conflict ? SummaryRed : SummaryBg;
        Brush bar = conflict ? RedBorder : Accent;
        void Label(string text)
        {
            var t = Text(text, 11, conflict ? RedText : Accent, FontWeights.Bold);
            t.Margin = new Thickness(0, 0, 0, 2);
            stack.Children.Add(t);
        }
        void Line(string text, bool muted)
        {
            var t = muted ? Text(text, 10.5, MutedLine) : Text(text, 11.8, TitleText, FontWeights.Normal, display: true);
            t.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(t);
        }
        if (conflict)
        {
            Label(Tr("约束冲突", "Conflict"));
            Line(view.Conflict!, true);
        }
        else
        {
            var active = view.Rows.Where(r => r.Total > 0).ToArray();
            bool allLExact = active.Length > 0 && active.All(r => r.LandlordMode == MemoMode.Exact);
            int lSum = active.Sum(r => r.LandlordVal);
            if (allLExact && lSum == view.LandlordRemaining)
            {
                Label(Tr("地主手牌已确定", "Warlord hand known"));
                var items = active.Where(r => r.LandlordVal > 0).Select(r => $"{Cards.Label(r.Rank)}×{r.LandlordVal}").ToArray();
                Line(items.Length > 0 ? string.Join("  ", items) : Tr("（无牌）", "(none)"), false);
            }
            else
            {
                var items = new List<string>();
                foreach (var r in active)
                {
                    if (r.LandlordMode == MemoMode.Exact && r.LandlordVal > 0) items.Add($"{Cards.Label(r.Rank)}×{r.LandlordVal}");
                    else if (r.LandlordMode == MemoMode.Min && r.LandlordVal > 0) items.Add($"{Cards.Label(r.Rank)}≥{r.LandlordVal}");
                    else if (r.LandlordMode == MemoMode.Unknown && r.LandlordUpper == 0 && r.PartnerMode == MemoMode.Exact && r.PartnerVal == r.Total) items.Add($"{Cards.Label(r.Rank)}=0");
                }
                if (items.Count > 0)
                {
                    Label(Tr("推算地主必含", "Warlord must hold"));
                    Line(string.Join("  ", items), false);
                }
                else if (view.PartnerKnown == partnerRemaining && partnerRemaining > 0)
                {
                    Label(Tr("推算地主", "Warlord"));
                    Line(Tr($"搭档 {partnerRemaining} 张已填满", $"Partner's {partnerRemaining} cards are all filled"), false);
                }
                else
                {
                    Label(Tr("推算地主", "Warlord"));
                    Line(Tr("尚未填写搭档信息 — 点上方 − / ＋ 或选择“最大牌”快捷约束", "No partner notes yet — use − / ＋ above or the Max shortcuts"), true);
                }
            }
        }
        return new Border
        {
            Background = bg, BorderBrush = bar, BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(9, 4, 8, 5), Margin = new Thickness(0, dense ? 5 : 6, 0, 0),
            MinHeight = dense ? 37 : 44, Child = stack
        };
    }

    /* ---------------- interaction ---------------- */
    private void Click(int rank, bool partnerSide, MemoAction act)
    {
        if (_lastM?.Playing is not { } p || p.Outside is not { } outside || _lastOpt == null) return;
        var partner = p.Landlord == Seat.Left ? Seat.Right : Seat.Left;
        if (!_memo.Act(rank, partnerSide, act, outside, p.Counts.Get(partner), p.Counts.Get(p.Landlord))) return;
        Log("step", rank, partnerSide ? "partner" : "landlord");
        RefreshUi();
    }

    private void RefreshUi()
    {
        if (_lastM == null || _lastOpt == null || _lastM.Playing is not { } p || p.Outside is not { } outside) return;
        var partner = p.Landlord == Seat.Left ? Seat.Right : Seat.Left;
        // Rebuild immediately for a responsive click; Overlay.MarkPartnerDirty()
        // makes the next overlay tick resize/reposition the no-activate window.
        Rebuild(_lastM, _lastOpt, p, outside, partner);
        _dirty = false;
        _parent?.MarkPartnerDirty();
    }

    private void Log(string action, int? rank = null, string? side = null)
    {
        if (_host?.Config.LogEnabled != true) return;
        // Event metadata only: no card counts or values are written to the log.
        Preferences.Log("partnerMemo", new { action, rank, side, bound = _memo.MaxBound, conflict = _lastView?.Conflict != null });
    }

    private void StartMove(object sender, MouseButtonEventArgs e)
    {
        _anchor = PointToScreen(e.GetPosition(this));
        ((UIElement)sender).CaptureMouse();
    }
    private void MoveDrag(object sender, MouseEventArgs e)
    {
        if (_anchor is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var current = PointToScreen(e.GetPosition(this));
        _parent?.MovePartner(current - start);
        _anchor = current;
    }
    private void EndDrag(object sender, MouseButtonEventArgs e) => ((UIElement)sender).ReleaseMouseCapture();
    private void LostDrag(object sender, MouseEventArgs e)
    {
        if (_anchor.HasValue) _parent?.CommitPartnerMove();
        _anchor = null;
    }
}

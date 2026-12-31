// SPDX-License-Identifier: AGPL-3.0-only
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Endfield.CardGame.Core;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Vision;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame;

public partial class HudView : System.Windows.Controls.UserControl
{
    private bool? _dark;
    private VersionKey? _displayed;
    private bool _unplayed, _english, _watchOption = true;
    private readonly List<Path> _arrows = [];
    private static readonly Brush AccentFill = Frozen(0xFF, 0xF2, 0x00);
    private static readonly Brush ActiveBorder = Frozen(0x8C, 0xFF, 0xF2, 0x00);
    private static readonly Brush MutedBorder = Frozen(0x38, 0xFF, 0xFF, 0xFF);
    private static readonly Brush MutedDot = Frozen(0x8E, 0x92, 0x98);
    private static readonly Brush WhiteText = Frozen(0xFA, 0xFA, 0xF8);
    private static readonly Brush MutedText = Frozen(0xC9, 0xCB, 0xD0);
    private static readonly Brush SubText = Frozen(0xB9, 0xBC, 0xC2);

    private static Brush Frozen(byte r, byte g, byte b) => Frozen(r, g, b, 0xFF);
    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public HudView() => InitializeComponent();

    internal void Refresh(TableDisplay m, bool folded, double physicalWidth)
    {
        if (m.Options.Dark != _dark)
        {
            _dark = m.Options.Dark;
            var colors = _dark == true ? new[] { "#F21A1B1E","#FAFAF8","#C1C2C6","#48FFFFFF" } :
                ["#F5F6F5EF","#16171A","#55565B","#40000000"];
            foreach (var (name,color) in new[] { "Surface","Text","Subtle","Rule" }.Zip(colors))
                Resources[name] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        }
        Opacity = m.Options.Opacity;
        var p = m.Playing;
        var stage = m.Frame?.Stage;
        TopBar.Visibility = stage is Stage.Lobby or Stage.Result ? Visibility.Collapsed : Visibility.Visible;
        TopMode.Text = m.State?.Paused == true ? Tr("已暂停", "Paused") : m.Mode;
        TopState.Text = m.Engine + "   /   " + m.Title;
        TopTimer.Text = m.Timer;
        Layout layout = m.Options.Layout;
        var frame = layout.Get(Area.Frame);
        Canvas.SetLeft(TopBar, (frame.X + .105 * frame.Width)*1600);
        Canvas.SetTop(TopBar, (frame.Y + .02 * frame.Height)*900);
        bool show = p != null && !folded && !m.Options.Compact && stage == Stage.Playing;
        bool left = show && physicalWidth >= 1150 && p!.History.Length > 0;
        bool details = physicalWidth >= 1050;
        Place(LeftPanel,layout, true, left,202);
        Place(RightPanel,layout,false,show,details ? 202 : 70);
        Ranks.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        bool farmer = p != null && p.Landlord != Seat.Self;
        bool playing = stage == Stage.Playing && p != null && !p.Finished;
        bool showWarn = playing && !folded && !m.Options.Compact && m.Options.PartnerWatch && farmer && m.Watch is { Triggered: true };
        TopWarn.Visibility = showWarn ? Visibility.Visible : Visibility.Collapsed;
        if (showWarn)
        {
            var w = m.Watch!;
            TopWarnText.Text = Tr($"弱搭档 ×{w.Count}", $"Weak partner ×{w.Count}");
            var turns = string.Join(English ? ", " : "、", w.Events.Select(e => e.TurnNumber));
            TopWarn.ToolTip = Tr($"搭档疑似弱搭档 · 已 {w.Count} 次给地主递小牌（第 {turns} 手）· 仅提示，不自动接管",
                $"Partner looks weak · led small cards into the landlord {w.Count}× (turns {turns}) · hint only");
        }
        if (p?.Version != _displayed || m.Options.ShowUnplayed != _unplayed || _english != English || _watchOption != m.Options.PartnerWatch)
        {
            _english = English;
            _watchOption = m.Options.PartnerWatch;
            _displayed = p?.Version;
            _unplayed = m.Options.ShowUnplayed;
            CountsTitle.Text = p is { Full: false } ? Tr("记录不全", "Incomplete") :
                _unplayed ? Tr("全场未出", "Unplayed") : Tr("两家余牌", "Other hands");
            Total.Text = m.Total ?? "—";
            LeftStatus.Text = p == null ? "" : !p.Full ? Tr("记录不全", "Incomplete") : (English ? $"Warlord · {p.Landlord.Label()}" : $"军阀 · {p.Landlord.Label()}");
            var flagged = farmer && m.Options.PartnerWatch && m.Watch is { } watch
                ? watch.Events.Select(e => e.TurnNumber).ToHashSet() : [];
            History.ItemsSource = p?.History.Reverse().Take(4).Select(t =>
            {
                bool flag = flagged.Contains(t.Number);
                return new
                {
                    t.Number, Player = t.Seat.Label(), Passed = t.Cards.Empty, Move = t.Cards.Display(t.Cards.Count < 5 ? "  " : ""),
                    Flagged = flag, Note = flag ? Tr("搭档领出小牌 · 地主为下家（给地主递牌）", "Partner led small into the landlord") : null
                };
            }).ToList();
            var counts = _unplayed ? p?.Unplayed : p?.Outside;
            Ranks.ItemsSource = Enumerable.Range(0,15).Reverse().Select(r => new
            {
                Rank = Cards.Label(r), Count = counts?[r].ToString() ?? "?", Opacity = counts?[r] == 0 ? .42 : 1d
            }).ToArray();
        }
        int visible = 0;
        if (m.Pick is { Move.Cards.Empty: false } pick && m.Frame is { } o && pick.Move.Cards.Contains(o.Selected))
        {
            var slots = TurnExecution.Map(pick.Move.Cards - o.Selected,o.Slots).Concat(o.Slots.Where(s => s.Raised)).ToArray();
            if (slots.Length == pick.Move.Cards.Count)
                foreach (var slot in slots)
                {
                    if (visible == _arrows.Count)
                    {
                        var marker = new Path
                        {
                            Data = Geometry.Parse("M0,0 H29 V9 L14.5,20 0,9 Z"),
                            Fill = (Brush)FindResource("Accent"), Stroke = (Brush)FindResource("Ink"), StrokeThickness = 2
                        };
                        Marks.Children.Add(marker);
                        _arrows.Add(marker);
                    }
                    var arrow = _arrows[visible++];
                    arrow.Visibility = Visibility.Visible;
                    Canvas.SetLeft(arrow,slot.Center.X * 1600 - 14.5);
                    Canvas.SetTop(arrow,slot.Center.Y * 900 - 26);
                }
        }
        for (int i=visible;i<_arrows.Count;i++) _arrows[i].Visibility = Visibility.Collapsed;
        UpdateHintTag(m, p, stage, folded);
    }

    private void UpdateHintTag(TableDisplay m, Position? p, Stage? stage, bool folded)
    {
        // Active-play hints now live in the strip directly above the bottom toolbar.
        HintTag.Visibility = Visibility.Collapsed;
    }

    // Top edge of the right-hand remaining panel as a fraction of the client
    // height (1 when that panel would be hidden); lets the partner panel avoid it.
    internal static double RightPanelTop(Layout layout, bool details)
    {
        var frame = layout.Get(Area.Frame);
        var info = layout.Get(Area.RightInfo);
        var button = layout.Get(Area.Play);
        var hand = layout.Get(Area.Hand);
        double height = details ? 202 : 70;
        double low = (info.Y + info.Height)*900 + 13, high = button.Y*900 - 10;
        double width = (frame.X + frame.Width - hand.X - hand.Width)*1600;
        double scale = Math.Min(1, Math.Min((high-low)/height, (width-32)/244));
        if (scale <= .6) return 1;
        return Math.Clamp((low + high - height*scale)/2 / 900, 0, 1);
    }

    private static void Place(Border panel, Layout layout, bool left, bool visible, double height)
    {
        var frame = layout.Get(Area.Frame);
        var info = layout.Get(left ? Area.LeftInfo : Area.RightInfo);
        var button = layout.Get(left ? Area.Pass : Area.Play);
        var hand = layout.Get(Area.Hand);
        double low = (info.Y + info.Height)*900 + 13, high = button.Y*900 - 10;
        double width = left ? (hand.X-frame.X)*1600 : (frame.X + frame.Width - hand.X - hand.Width)*1600;
        double scale = Math.Min(1, Math.Min((high-low)/height, (width-32)/244));
        panel.Visibility = visible && scale > .6 ? Visibility.Visible : Visibility.Collapsed;
        if (panel.Visibility != Visibility.Visible) return;
        panel.Height = height;
        if (panel.RenderTransform is not ScaleTransform prior || Math.Abs(prior.ScaleX - scale) > .001)
            panel.RenderTransform = new ScaleTransform(scale, scale);
        Canvas.SetLeft(panel,left ? frame.X*1600 + 22 : (frame.X + frame.Width)*1600 - 22 - 244*scale);
        Canvas.SetTop(panel,(low + high - height*scale)/2);
    }
}

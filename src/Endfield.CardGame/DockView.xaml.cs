// SPDX-License-Identifier: AGPL-3.0-only
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Endfield.CardGame.Core;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame;

public partial class DockView : System.Windows.Controls.UserControl
{
    private readonly MainWindow? _host;
    private readonly Overlay? _parent;
    private Point? _anchor;
    private bool _paused;
    private static readonly Brush WarnBrush = Frozen(0xFF, 0xB0, 0x20);
    private static readonly Brush InkBrush = Frozen(0x19, 0x1A, 0x1D);
    private static readonly Brush RibbonHintsBg = Frozen(0x22, 0x24, 0x2A);
    private static readonly Brush RibbonHintsText = Frozen(0xE8, 0xE9, 0xEB);
    private static readonly Brush RibbonActiveBg = Frozen(0x2A, 0x24, 0x13);
    private static readonly Brush RibbonActiveText = Frozen(0xFF, 0xE9, 0xB8);
    private static readonly Brush AccentBrush = Frozen(0xFF, 0xF2, 0x00);
    private static readonly Brush SubText = Frozen(0x9A, 0x9D, 0xA2);
    private static readonly Brush BadgeWarn = Frozen(0xFF, 0xB0, 0x20);

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public DockView() => InitializeComponent();

    internal DockView(MainWindow host, Overlay parent) : this()
    {
        _host = host;
        _parent = parent;
    }
    internal bool Folded { get; private set; }
    internal bool ShowRibbon { get; private set; }
    internal bool ShowNote { get; private set; }
    internal const double NoteDesignHeight = 26;

    // The caller may suppress a strip when it does not fit inside the 16:9 stage;
    // the main bar stays anchored instead of jumping when the strip appears.
    internal void ConstrainExtensions(bool note, bool ribbon)
    {
        ModelNote.Visibility = note ? Visibility.Visible : Visibility.Collapsed;
        Ribbon.Visibility = ribbon ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Refresh(TableDisplay m, Session session, string? alert, bool compact)
    {
        bool paused = session.Paused;
        BarPanel.Width = compact ? 300 : 556;
        Opacity = m.Options.Opacity;
        Highlight.Visibility = Hint.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Recommendation.Text = m.Pick != null ? m.Proposal : paused ? Tr("暂停", "Pause") :
            m.Frame?.Clock is { } actor ? actor.Label() : m.Frame?.Stage == Stage.Result ? Tr("结算", "Results") : Tr("等待", "Waiting");
        string engine = m.Options.AI.Cloud ? "C L O U D" : "L O C A L";
        Source.Text = $"{engine}    /    " + (paused ? Tr("手动接管", "Manual") :
            m.Pick?.Move.Name ?? (m.Frame?.Seconds is { } t ? $"{t} s" : m.Mode));
        var why = alert ?? m.State?.Alert ?? (m.State?.Series?.Complete == true && m.Frame?.Stage == Stage.Result ?
            m.State.Series.Label : m.Pick != null && m.Playing != null ? m.Pick.Explanation(m.Playing) :
            m.Playing?.Leader != null ? (English ? $"To beat   {m.Target}" : $"待压   {m.Target}") : m.Title);
        Reason.Text = why;

        // Active-play / hints sub note: show the model's own tendency next to the suggestion.
        // The "model leaned pass" line now lives in a strip above the dock window
        // (ModelNote) so it never covers the arrows and follows the dock when moved.
        SubNote.Visibility = Visibility.Collapsed;
        SubNote.Foreground = SubText;
        string? modelNote = null;
        ShowNote = !compact && !paused && m.ActiveHints && m.Pick != null;
        ModelNote.Visibility = ShowNote ? Visibility.Visible : Visibility.Collapsed;
        if (ShowNote)
        {
            var pick = m.Pick!;
            if (pick.ActiveHint && pick.PassPreferred && pick.Ranked.Length > 0)
            {
                var a0 = pick.Ranked[0];
                modelNote = Tr($"主动出牌 ① {HintLabels.Short(a0.Move)} · {a0.Probability * 100:0}%",
                    $"Active ① {HintLabels.Short(a0.Move)} · {a0.Probability * 100:0}%");
            }
            else if (!pick.Move.Cards.Empty)
                modelNote = Tr($"主动出牌：{HintLabels.Short(pick.Move)} {pick.MoveProbability * 100:0}%",
                    $"Active: {HintLabels.Short(pick.Move)} {pick.MoveProbability * 100:0}%");
            else
                modelNote = Tr("主动出牌：不出", "Active: pass");
            if (m.ActiveOverride)
                modelNote += Tr($"　·　模型本意：不出 {pick.PassProbability * 100:0}% · 出不出由你决定",
                    $"  ·  Model leaned pass {pick.PassProbability * 100:0}% · you decide");
            ModelNoteText.Text = modelNote;
        }
        if (!paused && m.ActiveOverride && m.Pick != null)
        {
            Source.Text = "A C T I V E    /    " + Tr("主动出牌", "Active play");
            Reason.Text = m.ActiveReason;
        }
        else if (!paused && m.State?.Automatic != true && m.Pick is { MoveProbability: > 0 } pick)
        {
            string tail = m.ActiveHints ? Tr("出不出由你决定", "you decide") : Tr("手动接管", "manual");
            SubNote.Text = Tr($"模型建议 {HintLabels.Short(pick.Move)} {pick.MoveProbability * 100:0}% · {tail}",
                $"Model hint {HintLabels.Short(pick.Move)} {pick.MoveProbability * 100:0}% · {(m.ActiveHints ? "you decide" : "manual")}");
            SubNote.Visibility = Visibility.Visible;
        }
        Hint.ToolTip = modelNote != null ? Reason.Text + "  " + modelNote : why;

        bool active = m.ActiveHints && !session.Automatic;
        Mode.Content = active ? Tr("主动出牌", "Active") : session.Automatic ? session.Series?.Label ?? Tr("本局自动", "Auto") : Tr("仅提示", "Hints");
        Mode.FontSize = Mode.Content.ToString()!.Length > 8 ? 11 : active ? 13.5 : 15;
        Mode.ToolTip = active ? Tr("主动出牌（仅提示·手动）· 点击切回本局自动", "Active play (hints only) · click to return to auto play") :
            session.Series is { Complete: false } ? Tr("停止连打并切回仅提示", "Stop the series and return to hints") : Tr("切换仅提示或本局自动", "Switch between hints and auto play for this game");
        Mode.Background = session.Automatic || active ? (Brush)FindResource("Accent") : Brushes.DimGray;
        Mode.Foreground = session.Automatic || active ? (Brush)FindResource("Ink") : Brushes.White;
        PauseText.Text = paused ? Tr("恢复", "Resume") : Tr("暂停", "Pause");
        if (_paused != paused)
        {
            _paused = paused;
            PauseSymbol.Data = Geometry.Parse(paused ? "M0,0 L13,8 0,16Z" : "M0,0 H5 V15 H0 Z M9,0 H14 V15 H9 Z");
        }
        RefreshRibbon(m, paused, active, compact);
    }

    private void RefreshRibbon(TableDisplay m, bool paused, bool active, bool compact)
    {
        bool show = !compact && m.Options.PartnerWatch && m.Watch is { Triggered: true } &&
            m.Frame?.Stage == Stage.Playing && m.Playing != null;
        ShowRibbon = show;
        Ribbon.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;
        var w = m.Watch!;
        var turns = string.Join(English ? ", " : "、", w.Events.Select(e => e.TurnNumber));
        Ribbon.ToolTip = Tr($"搭档疑似弱搭档：已 {w.Count} 次给地主递小牌（第 {turns} 手）。只提示，不自动接管。",
            $"Partner looks weak: led small cards into the landlord {w.Count} time(s) (turns {turns}). Hint only, no auto takeover.");
        bool automatic = m.State?.Automatic == true;
        RibbonBadge.Visibility = Visibility.Collapsed;
        if (automatic)
        {
            Ribbon.Background = WarnBrush;
            Ribbon.BorderThickness = new Thickness(0);
            RibbonText.Foreground = InkBrush;
            RibbonGlyph.Fill = InkBrush;
            RibbonText.Text = Tr($"搭档疑似弱搭档 · 已 {w.Count} 次给地主递小牌", $"Partner looks weak · led small into landlord {w.Count}×");
            RibbonAction.Content = Tr("转主动出牌 ›", "Active hints ›");
            RibbonAction.Background = InkBrush;
            RibbonAction.Foreground = WarnBrush;
        }
        else if (!active)
        {
            Ribbon.Background = RibbonHintsBg;
            Ribbon.BorderBrush = WarnBrush;
            Ribbon.BorderThickness = new Thickness(3, 0, 0, 0);
            RibbonText.Foreground = RibbonHintsText;
            RibbonGlyph.Fill = WarnBrush;
            RibbonText.Text = Tr($"搭档疑似弱搭档 · 已 {w.Count} 次递小牌", $"Partner looks weak · {w.Count}× small leads");
            RibbonBadge.Visibility = Visibility.Visible;
            RibbonBadge.BorderBrush = BadgeWarn;
            RibbonBadgeText.Foreground = BadgeWarn;
            RibbonBadgeText.Text = paused ? Tr("已暂停", "Paused") : m.Pick == null ? Tr("仅提示", "Hints") :
                m.Pick.Move.Cards.Empty ? Tr("仅提示 · 当前建议不出", "Hints · suggests pass") : Tr("仅提示 · 当前建议出牌", "Hints · suggests play");
            RibbonAction.Content = Tr("开启主动出牌 ›", "Start active hints ›");
            RibbonAction.Background = InkBrush;
            RibbonAction.Foreground = WarnBrush;
        }
        else
        {
            Ribbon.Background = RibbonActiveBg;
            Ribbon.BorderBrush = AccentBrush;
            Ribbon.BorderThickness = new Thickness(3, 0, 0, 0);
            RibbonText.Foreground = RibbonActiveText;
            RibbonGlyph.Fill = AccentBrush;
            RibbonText.Text = Tr("主动出牌已开启 · 可压时优先提示出牌顺序", "Active hints on · lists plays first when you can beat");
            RibbonBadge.Visibility = Visibility.Visible;
            RibbonBadge.BorderBrush = BadgeWarn;
            RibbonBadgeText.Foreground = BadgeWarn;
            RibbonBadgeText.Text = paused ? Tr("已暂停", "Paused") :
                m.ActiveOverride && m.Pick != null ? Tr($"模型本意 不出 {m.Pick.PassProbability * 100:0}%", $"Model leaned pass {m.Pick.PassProbability * 100:0}%") : Tr("仅提示 · 手动决定", "Hints · your call");
            RibbonAction.Content = Tr("关闭 ›", "Off ›");
            RibbonAction.Background = AccentBrush;
            RibbonAction.Foreground = InkBrush;
        }
    }

    private void TogglePause(object sender, RoutedEventArgs e) => _host?.TogglePause(sender,e);
    private void ToggleAuto(object sender, RoutedEventArgs e) => _host?.ToggleAuto(sender,e);
    private void RibbonClick(object sender, RoutedEventArgs e) => _host?.ToggleRibbonActive();
    private void OpenPanel(object sender, RoutedEventArgs e) => _host?.GoTo(0);
    private void ToggleFold(object sender, RoutedEventArgs e)
    {
        Folded = !Folded;
        Fold.Content = Folded ? "\uE76C" : "\uE76B";
    }
    private void StartMove(object sender, MouseButtonEventArgs e)
    {
        if (_host?.Current is { Automatic: true }) _host?.Current.Pause(Tr("正在移动操作条，自动暂停", "Paused while moving the toolbar"));
        _anchor = PointToScreen(e.GetPosition(this));
        ((UIElement)sender).CaptureMouse();
    }
    private void MoveBar(object sender, MouseEventArgs e)
    {
        if (_anchor is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        Point current = PointToScreen(e.GetPosition(this));
        _parent?.Move(current - start);
        _anchor = current;
    }
    private void EndMove(object sender, MouseButtonEventArgs e) => ((UIElement)sender).ReleaseMouseCapture();
    private void LostGrip(object sender, MouseEventArgs e)
    {
        if (_anchor.HasValue) _parent?.CommitMove();
        _anchor = null;
    }
}

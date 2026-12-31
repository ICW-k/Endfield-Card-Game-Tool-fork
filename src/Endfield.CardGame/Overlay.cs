// SPDX-License-Identifier: AGPL-3.0-only
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using Endfield.CardGame.Vision;
using Rectangle = System.Drawing.Rectangle;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame;

internal sealed class Overlay(MainWindow host) : IDisposable
{
    private Surface? _ui, _data, _partner;
    private DockView? _dock;
    private PartnerView? _partnerView;
    private ScreenState? _last;
    private Preferences? _options;
    private Preferences? _fitted;
    private bool _folded, _ribbon, _note, _partnerDirty;
    private Vector _offset, _partnerOffset;
    private Rectangle _partnerRect, _partnerArea;

    public void Hide()
    {
        _ui?.Hide();
        _data?.Hide();
        _partner?.Hide();
        _last = null;
    }

    internal void MarkPartnerDirty() => _partnerDirty = true;

    public void Render(Session session, ScreenState screen, Preferences options)
    {
        if (session.Window is not { Active: true } win || screen.Geometry != win.Geometry())
        {
            Hide();
            return;
        }
        // Window capture may fall back to desktop pixels even when UseScreen is off.
        bool record = options.RecordOverlay && screen.Source == "窗口采集";
        if (_data != null && _data.Recordable != record)
        {
            Dispose();
            _data = _ui = _partner = null;
            _partnerView = null;
            _last = null;
        }
        _data ??= new Surface(new HudView(), true, record);
        _ui ??= new Surface(new DockView(host,this), false, record);
        if (screen.Source == "可见区域" && (!_data.Excluded || !_ui.Excluded || _partner is { Excluded: false }))
        {
            if (!session.Paused) session.Pause(Tr("无法在截屏中排除助手，请改用窗口采集", "Cannot hide the overlay from screenshots. Switch to window capture."));
            Hide();
            return;
        }
        var dock = (DockView)_ui.Window.Content;
        var hud = (HudView)_data.Window.Content;
        var area = screen.Geometry.Client;
        // The overlay covers the whole client area; the layout maps the 16:9 table inside it.
        var fitted = Fit(options, area, screen.Content);
        if (screen == _last && fitted == _fitted && _folded == dock.Folded && _offset == default &&
            !_partnerDirty && ReferenceEquals(options, _options) && _partnerOffset == default) return;
        _last = screen;
        _options = options;
        _fitted = fitted;
        _folded = dock.Folded;
        _partnerDirty = false;
        var m = new TableDisplay(screen.Table,fitted);
        bool compact = _folded || area.Width < 1024;
        hud.Refresh(m, _folded,area.Width);
        string? notice = options.RecordOverlay && !record && m.State?.Alert == null ? Tr("可见区域截屏中，悬浮层不入镜", "Screen capture hides the overlay from recordings") : null;
        dock.Refresh(m,session,screen.Message ?? notice,compact);
        _ribbon = dock.ShowRibbon && !compact;
        _note = dock.ShowNote && !compact;
        _dock = dock;
        _data.Place(area, fitted.Topmost);
        var bar = BarBounds(area,fitted,compact,_offset);
        bool note = _note, ribbon = _ribbon;
        var extended = ExtendBar(bar, area, ref note, ref ribbon, fitted.Layout.Get(Area.Frame));
        dock.ConstrainExtensions(note, ribbon);
        _note = note;
        _ribbon = ribbon;
        _ui.Place(extended, fitted.Topmost);
        RenderPartner(session, screen, options, m, area, fitted, compact, record);
    }

    private void RenderPartner(Session session, ScreenState screen, Preferences options, TableDisplay m, Rectangle area, Preferences fitted, bool compact, bool record)
    {
        bool show = !compact && options.PartnerMemo && m.Frame?.Stage == Stage.Playing &&
            m.Playing is { } p && p.Landlord != Seat.Self && p.Outside != null && !p.Finished;
        if (!show)
        {
            _partner?.Hide();
            return;
        }
        _partner ??= new Surface(new PartnerView(host, this), false, record);
        _partnerView ??= (PartnerView)_partner.Window.Content;
        _partnerView.Update(m, options);
        // Anchor to the 16:9 stage inside the client (a 1920x1200 client has
        // black bars top/bottom); the panel must move/scale with the stage.
        var frame = fitted.Layout.Get(Endfield.CardGame.Vision.Area.Frame);
        var stage = new Rectangle(
            area.Left + (int)Math.Round(frame.X * area.Width), area.Top + (int)Math.Round(frame.Y * area.Height),
            Math.Max(1, (int)Math.Round(frame.Width * area.Width)), Math.Max(1, (int)Math.Round(frame.Height * area.Height)));
        double sx = stage.Width / 1600d;
        int w = Math.Max(24, (int)Math.Round(_partnerView.ContentWidth * sx));
        int h = Math.Max(24, (int)Math.Round(_partnerView.ContentHeight * sx));
        int x, y;
        if (_partnerOffset != default)
        {
            // While dragging, keep the dragged size (the default-spot shrink may
            // differ from the nominal size). The nominal size returns on release.
            w = _partnerRect.Width;
            h = _partnerRect.Height;
            x = _partnerRect.X;
            y = _partnerRect.Y;
        }
        else
        {
            x = stage.Left + (int)Math.Round(options.PartnerX * stage.Width);
            y = stage.Top + (int)Math.Round(options.PartnerY * stage.Height);
            // The untouched default sits at the upper right; keep its expanded
            // bottom clear of the HUD's right-hand remaining panel.
            bool defaultSpot = Math.Abs(options.PartnerX - .8125) < 1e-9 && Math.Abs(options.PartnerY - .16) < 1e-9;
            if (defaultSpot && !options.Compact)
            {
                double rightTop = HudView.RightPanelTop(fitted.Layout, area.Width >= 1050);
                if (rightTop < 1)
                {
                    int gap = (int)Math.Round(8 * sx);
                    int limit = area.Top + (int)Math.Floor(rightTop * area.Height) - gap;
                    int room = limit - stage.Top;
                    if (room >= 24 && h > room)
                    {
                        // Not enough vertical space even at the stage top: shrink
                        // the panel (keeping its 288:height aspect) to fit above
                        // the right-hand remaining panel.
                        double shrink = room / (double)h;
                        h = room;
                        w = Math.Max(24, (int)Math.Round(w * shrink));
                    }
                    if (y + h > limit) y = Math.Max(stage.Top, limit - h);
                }
            }
        }
        x = (int)Math.Clamp(x, stage.Left, Math.Max(stage.Left, stage.Right - w));
        y = (int)Math.Clamp(y, stage.Top, Math.Max(stage.Top, stage.Bottom - h));
        _partnerRect = new Rectangle(x, y, w, h);
        _partnerArea = stage;
        _partner.Place(_partnerRect, fitted.Topmost);
    }

    internal void MovePartner(Vector delta)
    {
        if (_partner == null) return;
        _partnerOffset += delta;
        int x = _partnerRect.X + (int)Math.Round(delta.X);
        int y = _partnerRect.Y + (int)Math.Round(delta.Y);
        var area = _partnerArea;
        x = (int)Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - _partnerRect.Width));
        y = (int)Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - _partnerRect.Height));
        _partnerRect = new Rectangle(x, y, _partnerRect.Width, _partnerRect.Height);
        _partner.Place(_partnerRect, _fitted?.Topmost ?? true);
    }

    internal void CommitPartnerMove()
    {
        if (_partnerOffset == default)
        {
            _partnerOffset = default;
            return;
        }
        _partnerOffset = default;
        if (_partnerArea.Width <= 0 || _partnerArea.Height <= 0 || _options == null) return;
        double x = Math.Clamp((double)(_partnerRect.X - _partnerArea.Left) / _partnerArea.Width, 0, 1);
        double y = Math.Clamp((double)(_partnerRect.Y - _partnerArea.Top) / _partnerArea.Height, 0, 1);
        host.Apply(_options with { PartnerX = x, PartnerY = y });
    }

    internal static Preferences Fit(Preferences options, Rectangle area, Region? content = null) =>
        area.Width > 0 && area.Height > 0
            ? options with { Layout = options.Layout with { Aspect = (double)area.Width / area.Height, Content = content } }
            : options;

    internal static Rectangle BarBounds(Rectangle area, Preferences config, bool compact, Vector offset = default)
    {
        var layout = config.Layout;
        var game = layout.Get(Area.Frame);
        var left = layout.Get(Area.Pass);
        var right = layout.Get(Area.Play);
        var hand = layout.Get(Area.SelfInfo);
        // Leave the native emote and lightbulb to either side of the central strip.
        var minX = left.X + left.Width + .067 * game.Width;
        var maxX = right.X - .067 * game.Width;
        var room = (maxX - minX)*area.Width;
        var desired = (compact ? 300d : 556) * game.Width * area.Width/1600;
        var width = Math.Clamp(Math.Min(room,desired),Math.Min(210,area.Width),area.Width);
        var height = Math.Min(area.Height,Math.Max(32,width * 72 / (compact ? 300d : 556)));
        // Custom dock positions are saved relative to the 16:9 stage (the game
        // content inside the client, excluding letterbox bars). Older settings
        // without BarNormalized stay client-relative until the next drag.
        bool normalized = config.BarNormalized == true;
        bool byDefault = config is { BarX: .5, BarY: .913 };
        double xRel = normalized
            ? game.X * area.Width + config.BarX * game.Width * area.Width
            : config.BarX * area.Width;
        double yRel = normalized
            ? game.Y * area.Height + config.BarY * game.Height * area.Height
            : config.BarY * area.Height;
        if (byDefault)
        {
            if (room >= width) xRel = (minX + maxX)*area.Width/2;
            yRel = Math.Max((hand.Y + hand.Height) * area.Height + height/2 + 4,
                (game.Y + game.Height * config.BarY)*area.Height);
        }
        // The default position and normalized coordinates are clamped to the
        // stage; legacy client-relative coordinates keep the old client clamp.
        bool stageClamp = normalized || byDefault;
        double originX = stageClamp ? game.X * area.Width : 0;
        double originY = stageClamp ? game.Y * area.Height : 0;
        double spanX = stageClamp ? game.Width * area.Width : area.Width;
        double spanY = stageClamp ? game.Height * area.Height : area.Height;
        double x = Math.Clamp(xRel + offset.X, originX + width/2, Math.Max(originX + width/2, originX + spanX - width/2));
        double y = Math.Clamp(yRel + offset.Y, originY + height/2, Math.Max(originY + height/2, originY + spanY - height/2));
        return new(area.Left+(int)Math.Round(x-width/2),area.Top+(int)Math.Round(y-height/2),
            (int)Math.Round(width),(int)Math.Round(height));
    }

    // The model-note strip (26 px) extends the dock window upwards and the warning
    // ribbon (29 px) extends it downwards while the bar itself keeps its position.
    // Inside a 16:9 stage, a strip that would leave the stage is dropped (flags
    // cleared) instead of moving the bar, so showing/hiding never shifts it.
    internal static Rectangle ExtendBar(Rectangle bar, Rectangle area, ref bool note, ref bool ribbon,
        Region? stage = null)
    {
        int top = note ? (int)Math.Round(bar.Width * DockView.NoteDesignHeight / 556d) : 0;
        int bottom = ribbon ? (int)Math.Round(bar.Width * 29d / 556d) : 0;
        if (stage is { Valid: true } region)
        {
            int upper = area.Top + (int)Math.Round(region.Y * area.Height);
            int lower = area.Top + (int)Math.Round((region.Y + region.Height) * area.Height);
            if (note && bar.Y - top < upper) note = false;
            if (ribbon && bar.Y + bar.Height + bottom > lower) ribbon = false;
            top = note ? top : 0;
            bottom = ribbon ? bottom : 0;
        }
        if (top == 0 && bottom == 0) return bar;
        return new(bar.X, bar.Y - top, bar.Width, bar.Height + top + bottom);
    }

    public void Move(Vector delta)
    {
        _offset += delta;
        if (_last?.Geometry.Client is { } area && _fitted != null)
        {
            bool compact = _folded || area.Width < 1024;
            var bar = BarBounds(area,_fitted,compact,_offset);
            // Use the dock's desired strips, not the last clipped flags, so a strip
            // that fits again while dragging reappears immediately.
            bool note = _dock?.ShowNote == true && !compact;
            bool ribbon = _dock?.ShowRibbon == true && !compact;
            var extended = ExtendBar(bar, area, ref note, ref ribbon, _fitted.Layout.Get(Area.Frame));
            _dock?.ConstrainExtensions(note, ribbon);
            _note = note;
            _ribbon = ribbon;
            _ui?.Place(extended, _fitted.Topmost);
        }
    }

    public void CommitMove()
    {
        if (_last?.Geometry.Client is { } area && _fitted != null && _options != null && _offset != default)
        {
            var bounds = BarBounds(area,_fitted,_folded || area.Width < 1024,_offset);
            var frame = _fitted.Layout.Get(Area.Frame);
            double stageX = area.Left + frame.X * area.Width, stageY = area.Top + frame.Y * area.Height;
            double stageW = Math.Max(1, frame.Width * area.Width), stageH = Math.Max(1, frame.Height * area.Height);
            host.Apply(_options with
            {
                BarX = Math.Clamp((bounds.X + bounds.Width/2d - stageX)/stageW, 0, 1),
                BarY = Math.Clamp((bounds.Y + bounds.Height/2d - stageY)/stageH, 0, 1),
                BarNormalized = true
            });
        }
        _offset = default;
    }

    public void Dispose()
    {
        _fitted = null;
        _ui?.Window.Close();
        _data?.Window.Close();
        _partner?.Window.Close();
        _partner = null;
        _partnerView = null;
    }

    private sealed class Surface
    {
        public Window Window { get; }
        public bool Excluded { get; }
        public bool Recordable { get; }
        private readonly nint _hwnd;
        private readonly bool _passThrough;
        private Rectangle _bounds;
        private bool _top;

        public Surface(FrameworkElement content, bool passThrough, bool recordable)
        {
            Window = new Window
            {
                Content = content, WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
                Focusable = false, IsHitTestVisible = !passThrough, ResizeMode = ResizeMode.NoResize,
                Background = System.Windows.Media.Brushes.Transparent, AllowsTransparency = true,
                WindowStartupLocation = WindowStartupLocation.Manual, Width = 1, Height = 1
            };
            Window.SetResourceReference(Window.TitleProperty, passThrough ? "Ui.OverlayData" : "Ui.OverlayControls");
            _passThrough = passThrough;
            _hwnd = new WindowInteropHelper(Window).EnsureHandle();
            const int ExStyle = -20, NoActivate = 0x08000000, ToolWindow = 0x80, Transparent = 0x20;
            var styles = (int)GetWindowLongPtrW(_hwnd,ExStyle);
            SetWindowLongPtrW(_hwnd,ExStyle,styles | NoActivate | ToolWindow | (passThrough ? Transparent : 0));
            HwndSource.FromHwnd(_hwnd)?.AddHook(Filter);
            Recordable = recordable;
            Excluded = !recordable && GameWindow.ExcludeOverlay(_hwnd);
        }

        private nint Filter(nint handle, int message, nint wp, nint lp, ref bool handled)
        {
            if (message == 0x0021) { handled = true; return 3; } // WM_MOUSEACTIVATE, MA_NOACTIVATE
            if (message == 0x0084 && _passThrough) { handled = true; return -1; } // HTTRANSPARENT
            if (message == 0x02E0) _bounds = default; // WM_DPICHANGED
            return 0;
        }

        public void Place(Rectangle area,bool top)
        {
            if (Window.IsVisible && _bounds == area && _top == top) return;
            _top = top;
            _bounds = area;
            Window.Topmost = top;
            if (!Window.IsVisible)
            {
                Window.Show();
                if (App.Animate && _passThrough)
                    Window.BeginAnimation(UIElement.OpacityProperty,new DoubleAnimation(0,Window.Opacity,
                        TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
            }
            SetWindowPos(_hwnd,top ? -1 : 0, area.X, area.Y, area.Width, area.Height, 0x10 | 0x200);
        }

        public void Hide()
        {
            if (Window.IsVisible) Window.Hide();
        }
        [DllImport("user32", ExactSpelling=true)] private static extern nint GetWindowLongPtrW(nint hwnd, int index);
        [DllImport("user32", ExactSpelling=true)] private static extern nint SetWindowLongPtrW(nint hwnd, int index, nint value);
        [DllImport("user32")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    }
}

// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using Endfield.CardGame.Vision;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame;

public partial class SettingsPanel : UserControl
{
    private MainWindow Host => (MainWindow)Window.GetWindow(this);
    private bool _resetBar;
    private bool _loading;
    private Layout _layout = new();
    private CancellationTokenSource? _test;

    public SettingsPanel() => InitializeComponent();

    internal void Load(Preferences p)
    {
        _loading = true;
        _layout = p.Layout with { Aspect = Layout.ReferenceAspect, Content = null, Overrides = new(p.Layout.Overrides) };
        var ai = p.AI;
        Source.SelectedIndex = ai.Cloud ? 1 : 0;
        LocalMode.SelectedIndex = Math.Clamp(ai.LocalMode, 0, 5);
        Endpoint.Text = ai.Remote.Endpoint;
        Model.Text = ai.Remote.Model;
        Protocol.SelectedIndex = (int)ai.Remote.Protocol;
        Timeout.Text = ai.Remote.TimeoutMs.ToString();
        Reserve.Text = ai.ReserveSeconds.ToString("0.##");
        DelayMin.Text = ai.MinDelayMs.ToString();
        DelayMax.Text = ai.MaxDelayMs.ToString();
        Greet.IsChecked = p.Emotes.Greet;
        Urge.IsChecked = p.Emotes.Urge;
        React.IsChecked = p.Emotes.React;
        WaitTime.Value = p.Emotes.WaitSeconds;
        ReactionRate.Value = p.Emotes.ReactionPercent;
        Interval.Value = p.Emotes.IntervalSeconds;
        Secret.Password = KeyStore.Read(ai.Remote) ?? "";
        OpacityLevel.Value = p.Opacity;
        Theme.SelectedIndex = p.Dark ? 0 : 1;
        Top.IsChecked = p.Topmost;
        Motion.IsChecked = p.Motion;
        Compact.IsChecked = p.Compact;
        Unplayed.IsChecked = p.ShowUnplayed;
        Screen.IsChecked = p.UseScreen;
        RecordOverlay.IsChecked = p.RecordOverlay;
        Logs.IsChecked = p.LogEnabled;
        PartnerWatch.IsChecked = p.PartnerWatch;
        PartnerMemo.IsChecked = p.PartnerMemo;
        RegionMode.SelectedIndex = _layout.Overrides.TryGetValue(Area.Frame, out var frame) && frame.Valid ? 1 : 0;
        _resetBar = false;
        _loading = false;
        UpdateRegion();
        UpdateModeStatus();
    }

    private void LocalModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateModeStatus();
    }

    private void UpdateModeStatus()
    {
        if (MaxStatus == null) return;
        if (LocalMode.SelectedIndex is not (4 or 5))
        {
            MaxStatus.Visibility = Visibility.Collapsed;
            return;
        }
        MaxStatus.Visibility = Visibility.Visible;
        var folder = Path.Combine(AppContext.BaseDirectory, "Models");
        MaxStatus.Text = MaxPolicy.Available(folder, out var reason)
            ? Tr("已检测到 HyperDou-Max 运行环境（Python + torch）。首次切换需加载约 10 秒；超时或出错会自动回退到 HyperDou-Net。",
                 "HyperDou-Max runtime (Python + torch) detected. The first switch loads for about 10 s; timeouts or errors fall back to HyperDou-Net.")
            : Tr("缺少 HyperDou-Max 运行环境：", "HyperDou-Max runtime unavailable: ") + reason;
    }

    private void UpdateRegion()
    {
        if (RegionStatus == null) return;
        RegionStatus.Text = RegionMode.SelectedIndex == 1
            ? (_layout.Overrides.TryGetValue(Area.Frame, out var r) && r.Valid
                ? Tr($"当前手动区域：X {r.X:P0}  Y {r.Y:P0}  宽 {r.Width:P0}  高 {r.Height:P0}（占整窗）", $"Manual area: X {r.X:P0}  Y {r.Y:P0}  W {r.Width:P0}  H {r.Height:P0} of the window")
                : Tr("尚未框选：点“框选识别区域…”，在画面校准里拖出牌桌范围。", "Not picked yet. Use Pick recognition area and drag the table in calibration."))
            : Tr("当前：自动（检测黑边并居中 16:9）", "Automatic: black bars are detected and the table is centered in 16:9.");
    }

    private void RegionModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateRegion();
    }

    private void PickRegion(object sender, RoutedEventArgs e) => Host.EditRegion();

    private void ClearRegion(object sender, RoutedEventArgs e)
    {
        _layout.Overrides.Remove(Area.Frame);
        RegionMode.SelectedIndex = 0;
        UpdateRegion();
        Feedback.Text = Tr("已设为自动，保存后生效。", "Set to automatic. Save to apply.");
    }

    private void Reload(object sender, RoutedEventArgs e)
    {
        Load(Host.Config);
        Feedback.Text = Tr("已还原为当前设置。", "Saved settings restored.");
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs e) => UpdateSource();

    internal void RefreshLanguage()
    {
        UpdateSource();
        TestButton.Content = _test == null ? Tr("测试云端接口", "Test API") : Tr("取消测试", "Cancel test");
        Feedback.SetResourceReference(TextBlock.TextProperty, "Ui.SettingsHint");
        UpdateRegion();
        UpdateModeStatus();
    }

    private void UpdateSource()
    {
        bool cloud = Source.SelectedIndex == 1;
        SourceHelp.Text = cloud ? Tr("仅发送本人手牌、公开牌局和合法动作。超时或响应无效时暂停，交由你接管。", "Only your hand, public game data and legal moves are sent. A timeout or invalid reply pauses play for you to take over.") :
            Tr("离线运行，使用安装包内的模型。", "Uses the bundled model offline.");
        RemotePanel.Visibility = TestRow.Visibility = cloud ? Visibility.Visible : Visibility.Collapsed;
        LocalPanel.Visibility = cloud ? Visibility.Collapsed : Visibility.Visible;
        Timeout.IsEnabled = cloud;
    }

    private void AddressChanged(object sender, TextChangedEventArgs e)
    {
        _test?.Cancel();
        Secret.Password = KeyStore.Read(new CloudOptions(Endpoint.Text, "", CloudProtocol.Responses)) ?? "";
    }

    private void ResetBar(object sender, RoutedEventArgs e)
    {
        _resetBar = true;
        Feedback.Text = Tr("保存后操作条会返回手牌下方。", "Save to move the toolbar back below your hand.");
    }

    private void ClearKey(object sender, RoutedEventArgs e)
    {
        Secret.Clear();
        Feedback.Text = Tr("保存后将删除此地址对应的密钥。", "Save to remove the key for this endpoint.");
    }

    private DecisionOptions ReadAI()
    {
        bool cloud = Source.SelectedIndex == 1;
        if (!double.TryParse(Reserve.Text, out var seconds) || !double.IsFinite(seconds) || seconds < 0)
            throw new FormatException(Tr("安全余量应为非负秒数。", "Enter a nonnegative time buffer in seconds."));
        if (!int.TryParse(DelayMin.Text,out var min) || !int.TryParse(DelayMax.Text,out var max) || min < 0 || max < min)
            throw new FormatException(Tr("延迟范围请填非负整数毫秒，下限不能大于上限。", "Enter whole milliseconds from 0 up. The minimum cannot exceed the maximum."));
        var settings = Host.Config.AI with { Cloud = cloud, ReserveSeconds = seconds, MinDelayMs = min, MaxDelayMs = max,
            LocalMode = Math.Max(0, LocalMode.SelectedIndex) };
        if (!cloud) return settings;
        if (!int.TryParse(Timeout.Text, out var timeout) || timeout <= 0)
            throw new FormatException(Tr("云端超时应为正整数毫秒。", "Enter a positive whole number of milliseconds for the timeout."));
        if (!Uri.TryCreate(Endpoint.Text.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new FormatException(Tr("请填写 HTTP 或 HTTPS 服务地址，勿在地址内放入凭据或查询参数。", "Enter an HTTP or HTTPS endpoint without credentials or query parameters."));
        if (Model.Text.Trim().Length == 0) throw new FormatException(Tr("请填写模型名称。", "Enter a model name."));
        return settings with { Remote = new(Endpoint.Text.Trim(), Model.Text.Trim(), (CloudProtocol)Protocol.SelectedIndex, timeout) };
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            var p = Host.Config;
            var ai = ReadAI();
            var layout = _layout with { Aspect = Layout.ReferenceAspect, Content = null, Overrides = new(_layout.Overrides) };
            if (RegionMode.SelectedIndex == 0) layout.Overrides.Remove(Area.Frame);
            else if (!layout.Overrides.TryGetValue(Area.Frame, out var frame) || !frame.Valid)
                throw new FormatException(Tr("请先点“框选识别区域…”选中牌桌，或把识别区域设为自动。", "Pick the recognition area first, or set it back to automatic."));
            bool keyChanged = ai.Cloud && Secret.Password != (KeyStore.Read(ai.Remote) ?? "");
            if (keyChanged) KeyStore.Store(ai.Remote, Secret.Password);
            var next = p with
            {
                AI = ai, Layout = layout, Dark = Theme.SelectedIndex == 0, Opacity = OpacityLevel.Value,
                Topmost = Top.IsChecked == true, Compact = Compact.IsChecked == true, Motion = Motion.IsChecked == true,
                ShowUnplayed = Unplayed.IsChecked == true, UseScreen = Screen.IsChecked == true, LogEnabled = Logs.IsChecked == true,
                RecordOverlay = RecordOverlay.IsChecked == true,
                PartnerWatch = PartnerWatch.IsChecked == true, PartnerMemo = PartnerMemo.IsChecked == true,
                Emotes = new(Greet.IsChecked == true, Urge.IsChecked == true, React.IsChecked == true,
                    (int)WaitTime.Value, (int)ReactionRate.Value, (int)Interval.Value),
                BarX = _resetBar ? .5 : p.BarX, BarY = _resetBar ? .913 : p.BarY,
                BarNormalized = _resetBar ? true : p.BarNormalized
            };
            Feedback.Text = Host.Apply(next, keyChanged);
            _resetBar = false;
        }
        catch (Exception ex) when (ex is FormatException or IOException) { Feedback.Text = ex.Message; }
    }

    private async void Test(object sender, RoutedEventArgs e)
    {
        if (_test != null) { _test.Cancel(); return; }
        using var cancel = new CancellationTokenSource();
        try
        {
            var remote = ReadAI().Remote;
            _test = cancel;
            TestButton.Content = Tr("取消测试", "Cancel test");
            Feedback.Text = Tr("正在验证严格结构化输出…", "Checking structured output…");
            var start = Stopwatch.GetTimestamp();
            await Host.Engine.TestAsync(remote, Secret.Password, cancel.Token);
            Feedback.Text = English ? $"Valid move ID received in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms." : $"接口返回了合法的动作编号，完整响应耗时 {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} 毫秒。";
        }
        catch (HttpRequestException ex) { Feedback.Text = ex.StatusCode is { } code ? (English ? $"Service returned HTTP {(int)code}. Check the key or model." : $"服务返回 HTTP {(int)code}，请检查密钥或模型。") : Tr("无法连接服务，请检查网络和地址。", "Cannot connect. Check your network and endpoint."); }
        catch (OperationCanceledException) { Feedback.Text = Tr("测试已取消。", "Test canceled."); }
        catch (Exception ex)
        {
            Feedback.Text = ex is InvalidDataException or TimeoutException or FormatException or InvalidOperationException
                ? ex.Message : Tr("测试未完成，请检查接口兼容性。", "Test failed. Check API compatibility.");
        }
        finally { _test = null; TestButton.Content = Tr("测试云端接口", "Test API"); }
    }
}

using System.ComponentModel;
using System.Globalization;
using System.Windows;
using CH_V03.Core.Airtightness;

namespace CH_V03.App.Views;

public partial class BominTimesWindow : Window
{
    private readonly BominSettings _settings;
    private readonly Action<string> _log;
    private LsStageTimes? _original;
    private bool _busy;
    private LsChannelLimits? _limits;

    private async void Channel_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_busy) await ExchangeAsync(ReadLimitsAsync);
    }

    private async Task ReadLimitsAsync(LsInstrument instrument)
    {
        _limits = await instrument.ReadLimitsAsync(Channel.SelectedIndex + 1, CancellationToken.None);
        var l = _limits;
        string[] units = ["kPa", "MPa", "mH₂O", "bar", "psi", "mbar", "kgf/cm²", "mmHg", "atm", "Pa"];
        UnitLabel.Text = $"程序 {l.Program} · 压力单位 {(l.Unit < units.Length ? units[l.Unit] : l.Unit.ToString())} · 泄漏速率按仪器单位";
        PressureLow.Text = l.PressureLow.ToString("R", CultureInfo.InvariantCulture);
        PressureHigh.Text = l.PressureHigh.ToString("R", CultureInfo.InvariantCulture);
        RateLow.Text = l.RateLow.ToString("R", CultureInfo.InvariantCulture);
        RateHigh.Text = l.RateHigh.ToString("R", CultureInfo.InvariantCulture);
        Status.Text = $"已读取 CH{l.Channel} 判定阈值。";
    }

    private async void SaveLimits_Click(object sender, RoutedEventArgs e)
    {
        if (_limits is not { } original) return;
        static float Number(string text) => float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        await ExchangeAsync(async instrument =>
        {
            var edited = original with { PressureLow = Number(PressureLow.Text), PressureHigh = Number(PressureHigh.Text),
                RateLow = Number(RateLow.Text), RateHigh = Number(RateHigh.Text) };
            await instrument.SaveLimitsAsync(original, edited, CancellationToken.None);
            _limits = edited;
            Status.Text = $"CH{edited.Channel} 压力和泄漏速率上下限已保存并回读一致。";
            _log(Status.Text);
        });
    }

    private readonly LsInstrument? _connected;
    private readonly Action<LsStageTimes>? _update;
    public BominTimesWindow(BominSettings settings, Action<string> log, LsInstrument? connected = null, Action<LsStageTimes>? update = null)
    {
        InitializeComponent();
        _settings = settings;
        _log = log;
        _connected = connected;
        _update = update;
    }

    private async void Read_Click(object sender, RoutedEventArgs e)
    {
        await ExchangeAsync(async instrument =>
        {
            var times = await instrument.ReadStageTimesAsync(CancellationToken.None);
            ProgramLabel.Text = $"当前程序 {times.Program}";
            Fill.Text = times.Fill.ToString();
            Balance.Text = times.Balance.ToString();
            TestTime.Text = times.Test.ToString();
            Exhaust.Text = times.Exhaust.ToString();
            Status.Text = "已从仪器读取，请按整秒设置。";
            _original = times;
            _update?.Invoke(times);
            await ReadLimitsAsync(instrument);
        });
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_original is not { } original) return;
        if (!TrySeconds(Fill.Text, out var fill) || !TrySeconds(Balance.Text, out var balance) ||
            !TrySeconds(TestTime.Text, out var test) || !TrySeconds(Exhaust.Text, out var exhaust))
        {
            Status.Text = "四项时间均需填写有效的非负整数秒。";
            return;
        }
        var edited = new LsStageTimes(original.Program, fill, balance, test, exhaust);
        await ExchangeAsync(async instrument =>
        {
            await instrument.SaveStageTimesAsync(original, edited, CancellationToken.None);
            _original = edited;
            _update?.Invoke(edited);
            Status.Text = $"程序 {edited.Program} 工艺时间已保存并回读一致：充气 {fill} 秒、稳压 {balance} 秒、测试 {test} 秒、排气 {exhaust} 秒。";
            _log(Status.Text);
        });
    }

    private static bool TrySeconds(string text, out ushort value) =>
        ushort.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= short.MaxValue;

    private async Task ExchangeAsync(Func<LsInstrument, Task> operation)
    {
        if (_busy) return;
        _busy = true;
        LimitPanel.IsEnabled = false;
        ReadButton.IsEnabled = SaveButton.IsEnabled = Fields.IsEnabled = false;
        Status.Text = "正在与 LS 气密仪通讯…";
        try
        {
            if (_connected is not null) { await operation(_connected); return; }
            using var instrument = new LsInstrument(_settings);
            await instrument.ConnectAsync(CancellationToken.None);
            await operation(instrument);
        }
        catch (Exception ex)
        {
            _original = null;
            _limits = null;
            Status.Text = $"参数未确认，请重新读取。{ex.Message}";
            _log(Status.Text);
        }
        finally
        {
            _busy = false;
            LimitPanel.IsEnabled = true;
            LimitFields.IsEnabled = SaveLimits.IsEnabled = _limits is not null;
            ReadButton.IsEnabled = true;
            Fields.IsEnabled = SaveButton.IsEnabled = _original is not null;
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = _busy;
}

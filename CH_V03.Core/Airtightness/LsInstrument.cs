using System.Buffers.Binary;
using System.IO.Ports;
using System.Net.Sockets;

namespace CH_V03.Core.Airtightness;

public sealed class BominSettings
{
    public bool UseTcp { get; set; }
    public string Host { get; set; } = "192.168.1.164";
    public int TcpPort { get; set; } = 502;
    public AirtightnessInstrumentConfiguration Instrument { get; set; } = new() { BaudRate = 19200 };
    public AirtightnessMotionConfiguration Motion { get; set; } = new();
    public int Channels { get; set; } = 1;
    public int CycleTimeoutSeconds { get; set; } = 120;
    public void Validate()
    {
        Instrument.Validate(!UseTcp);
        Motion.Validate();
        if (Channels is not (1 or 2) || CycleTimeoutSeconds is < 1 or > 3600 ||
            Instrument.StationAddress > 247 || Motion.StationAddress > 247)
            throw new InvalidDataException("通道数、超时或站号无效。");
        if (UseTcp && (string.IsNullOrWhiteSpace(Host) || TcpPort is < 1 or > 65535))
            throw new InvalidDataException("请填写有效的仪器 IP 和端口。");
        if (!UseTcp && string.Equals(Instrument.PortName.Trim(), Motion.PortName.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("仪器与继电器需要独立串口。");
    }
}

// One request at a time. The owner discards the connection after any protocol or transport fault.
public sealed record LsStageTimes(ushort Program, ushort Fill, ushort Balance, ushort Test, ushort Exhaust);

public sealed record LsChannelLimits(int Channel, ushort Program, ushort Unit, float RateHigh, float RateLow, float PressureHigh, float PressureLow);

public interface IAirtightnessInstrument : IAsyncDisposable
{
    bool IsConnected { get; }
    Task ConnectAsync(CancellationToken token = default);
    Task DisconnectAsync();
    Task ReconnectAsync(CancellationToken token = default);
    void AbortPendingExchange();
    Task<float> ReadChannelPressureAsync(int channel, CancellationToken cancellationToken = default);
}

public sealed class LsInstrument(BominSettings settings) : IDisposable, IAirtightnessInstrument
{
    private TcpClient? _tcp;
    private SerialPort? _serial;
    private ushort _transaction;
    private readonly SemaphoreSlim _exchangeGate = new(1, 1);

    public bool IsConnected => _tcp?.Connected == true || _serial?.IsOpen == true;
    public void AbortPendingExchange() { /* LS reads have bounded timeouts; keep transport available for stop commands. */ }
    public Task DisconnectAsync() { Dispose(); return Task.CompletedTask; }
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    public async Task ReconnectAsync(CancellationToken token = default)
    {
        Dispose();
        await ConnectAsync(token);
    }

    public async Task<float> ReadChannelPressureAsync(int channel, CancellationToken cancellationToken = default)
    {
        var data = await InputsAsync(25 + (channel - 1) * 30, 2, cancellationToken);
        return Float(data, 0) * PressureScale;
    }

    public float PressureScale { get; private set; } = 1;
    public async Task VerifyDualChannelAsync(CancellationToken token)
    {
        if (Word(await InputsAsync(201, 1, token)) is < 2 or > 4)
            throw new InvalidDataException("双通道工作站需要支持 CH1、CH2 的 LS 气密仪。");
        if (!await BitAsync(5, token)) throw new InvalidDataException("请将双通道气密仪设为异步模式。");
        PressureScale = Word(await InputsAsync(3, 1, token)) switch
        {
            0 => 1, 1 => 1000, 2 => 9.80665f, 3 => 100, 4 => 6.894757f,
            5 => 0.1f, 6 => 98.0665f, 7 => 0.133322f, 8 => 101.325f, 9 => 0.001f,
            _ => throw new InvalidDataException("LS 压力单位代码无效。")
        };
    }

    public async Task ConnectAsync(CancellationToken token = default)
    {
        var instrument = settings.Instrument;
        if (settings.UseTcp)
        {
            _tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(instrument.TimeoutMilliseconds);
            await _tcp.ConnectAsync(settings.Host, settings.TcpPort, timeout.Token);
        }
        else
        {
            _serial = new SerialPort(instrument.PortName.Trim(), instrument.BaudRate, Parity.None, 8, StopBits.One)
            {
                ReadTimeout = instrument.TimeoutMilliseconds, WriteTimeout = instrument.TimeoutMilliseconds
            };
            await Task.Run(_serial.Open, token);
        }
    }

    public async Task<byte[]> InputsAsync(int address, int count, CancellationToken token)
    {
        var data = await ExchangeAsync(4, address, count, token);
        if (data.Length != 2 + count * 2 || data[1] != count * 2)
            throw new InvalidDataException("LS 输入寄存器返回长度错误。");
        return data[2..];
    }

    public sealed record CycleStatus(int Channel, bool Busy, int Stage, int Done, int Code, ByzChannelMeasurement? Result);

    public async Task<ByzChannelMeasurement[]> RunDualCycleAsync(Action<float, float> sample, CancellationToken token,
        Action<CycleStatus>? status = null)
    {
        // An idle TCP session may have expired while waiting for the relay.
        // Recover only the read-only preflight, before sending either start command.
        try { await VerifyDualChannelAsync(token); }
        catch (Exception ex) when (settings.UseTcp && !token.IsCancellationRequested &&
            (ex is IOException or SocketException or OperationCanceledException || _tcp?.Connected == false))
        {
            await ReconnectAsync(token);
            await VerifyDualChannelAsync(token);
        }
        bool[] started = new bool[2], ran = new bool[2], incomplete = new bool[2], beforeEndStage = new bool[2];
        var final = new ByzChannelMeasurement[2];
        var baseline = new byte[2][];
        var baselineOrZero = new ushort[2];
        var reported = new byte[2][];
        for (int i = 0; i < 2; i++)
        {
            if (await BitAsync(i, token)) throw new InvalidOperationException($"CH{i + 1} 正在测试。");
            incomplete[i] = Word(await InputsAsync(37 + 30 * i, 1, token)) == 0;
            beforeEndStage[i] = Word(await InputsAsync(27 + 30 * i, 1, token)) != 18;
            baseline[i] = await InputsAsync(10 + 30 * i, 13, token);
            baselineOrZero[i] = Word(baseline[i]);
        }
        try
        {
            for (int i = 0; i < 2; i++)
            {
                started[i] = true;
                await PulseAsync(i * 2, token);
            }
            while (final.Any(r => r is null))
            {
                for (int i = 0; i < 2; i++)
                {
                    if (final[i] is not null) continue;
                    bool busy = await BitAsync(i, token);
                    int done = Word(await InputsAsync(37 + 30 * i, 1, token));
                    int stage = Word(await InputsAsync(27 + 30 * i, 1, token));
                    // Result, final measurements and production counters form one contiguous FC04 block.
                    var data = await InputsAsync(10 + 30 * i, 13, token);
                    var result = Word(data);
                    var rawResult = result;
                    // Some units may clear their result on returning to idle. Only reuse a
                    // captured sample if this channel's matching production count confirms it.
                    if (result is 1 or 2 && (busy || ran[i])) reported[i] = data;
                    if (result == 0 && !busy && ran[i] && (stage is 18 or 19 || done == 1) && reported[i] is { } captured)
                    {
                        var seen = Word(captured);
                        int matching = seen == 2 ? 18 : 22;
                        int other = seen == 2 ? 22 : 18;
                        if (Float(data, matching) - Float(baseline[i], matching) == 1 &&
                            Float(data, other) == Float(baseline[i], other))
                        {
                            result = seen;
                            data = captured;
                        }
                    }
                    if (rawResult == 0) baselineOrZero[i] = 0;
                    bool newVerdict = result != baselineOrZero[i];
                    if (result is 1 or 2)
                    {
                        int counterOffset = result == 2 ? 18 : 22;
                        newVerdict |= Float(data, counterOffset) > Float(baseline[i], counterOffset);
                    }
                    ran[i] |= busy;
                    incomplete[i] |= done == 0;
                    beforeEndStage[i] |= stage != 18;
                    bool completed = (done == 1 && (incomplete[i] || ran[i])) ||
                        (stage == 18 && (beforeEndStage[i] || ran[i])) ||
                        (stage == 19 && ran[i] && newVerdict);
                    if (busy || !completed)
                    {
                        status?.Invoke(new(i + 1, busy, stage, done, result, null));
                        continue;
                    }
                    if (result == 0)
                    {
                        status?.Invoke(new(i + 1, busy, stage, done, result, null));
                        continue;
                    }
                    var pressure = Float(data, 14) * PressureScale;
                    var leak = Float(data, 2);
                    if (result is not (1 or 2) || !float.IsFinite(pressure) || !float.IsFinite(leak))
                        throw new InvalidDataException($"CH{i + 1} 返回了无效的测试结果。");
                    final[i] = new(i + 1, pressure, leak, result);
                    started[i] = false;
                    status?.Invoke(new(i + 1, busy, stage, done, rawResult, final[i]));
                }
                sample(await ReadChannelPressureAsync(1, token), await ReadChannelPressureAsync(2, token));
                if (final.Any(r => r is null)) await Task.Delay(50, token);
            }
            return final;
        }
        finally
        {
            if (started.Any(active => active))
            {
                var errors = new List<string>();
                for (int i = 0; i < 2; i++)
                {
                    if (!started[i]) continue;
                    try
                    {
                        await ReconnectAsync();
                        await PulseAsync(2 * i + 1, CancellationToken.None);
                        if (await BitAsync(i, CancellationToken.None)) throw new IOException("设备仍报告运行");
                    }
                    catch (Exception ex) { errors.Add($"CH{i + 1} 停止未确认：{ex.Message}"); }
                }
                if (errors.Count != 0) throw new IOException(string.Join("；", errors));
            }
        }
    }

    public async Task<bool> BitAsync(int address, CancellationToken token)
    {
        var data = await ExchangeAsync(2, address, 1, token);
        if (data.Length != 3 || data[1] != 1) throw new InvalidDataException("LS 离散输入返回长度错误。");
        return (data[2] & 1) != 0;
    }

    public async Task PulseAsync(int address, CancellationToken token)
    {
        foreach (int value in new[] { 0, 0xff00, 0 })
        {
            var data = await ExchangeAsync(5, address, value, token);
            if (data.Length != 5 || Word(data, 1) != address || Word(data, 3) != value)
                throw new InvalidDataException($"LS 未确认线圈 {address} 写入。");
        }
    }

    public static ushort Word(byte[] data, int offset = 0) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
    public static float Float(byte[] data, int offset) => BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(offset));

    public async Task<LsStageTimes> ReadStageTimesAsync(CancellationToken token)
    {
        var data = await ExchangeAsync(3, 1, 9, token);
        if (data.Length != 20 || data[1] != 18)
            throw new InvalidDataException("LS 工艺参数返回长度错误。");
        return new(Word(data, 2), Word(data, 12), Word(data, 14), Word(data, 16), Word(data, 18));
    }

    public async Task SaveStageTimesAsync(LsStageTimes original, LsStageTimes edited, CancellationToken token)
    {
        if (edited.Program != original.Program || await ReadStageTimesAsync(token) != original)
            throw new InvalidOperationException("仪器程序号或工艺时间已改变，请重新读取后再修改。");
        await EnsureIdleAsync(token);
        byte[] payload = new byte[9];
        payload[0] = 8;
        ushort[] times = [edited.Fill, edited.Balance, edited.Test, edited.Exhaust];
        for (int i = 0; i < times.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(1 + i * 2), times[i]);
        var reply = await ExchangeAsync(0x10, 6, 4, token, payload);
        if (reply.Length != 5 || Word(reply, 1) != 6 || Word(reply, 3) != 4)
            throw new InvalidDataException("LS 未确认四项时间写入。");
        if (await ReadStageTimesAsync(token) != edited)
            throw new InvalidDataException("写入后回读不一致，未发送参数保存命令。");
        reply = await ExchangeAsync(6, 0, 1, token);
        if (reply.Length != 5 || Word(reply, 1) != 0 || Word(reply, 3) != 1)
            throw new InvalidDataException("LS 未确认参数保存命令。");
        if (await ReadStageTimesAsync(token) != edited)
            throw new InvalidDataException("保存后仪器参数与设定不一致。");
    }

    private async Task EnsureIdleAsync(CancellationToken token)
    {
        int channels = Word(await InputsAsync(201, 1, token));
        if (channels is < 1 or > 4) throw new InvalidDataException("LS 通道数无效。");
        for (int i = 0; i < channels; i++)
            if (await BitAsync(i, token)) throw new InvalidOperationException($"CH{i + 1} 正在测试，请等待仪器空闲。");
    }

    public async Task<LsChannelLimits> ReadLimitsAsync(int channel, CancellationToken token)
    {
        if (channel is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(channel));
        var program = await ExchangeAsync(3, 1, 3, token);
        var data = await ExchangeAsync(3, channel == 1 ? 10 : 36, 8, token);
        if (program.Length != 8 || program[1] != 6 || data.Length != 18 || data[1] != 16)
            throw new InvalidDataException("LS 通道阈值返回长度无效。");
        return new(channel, Word(program, 2), Word(program, 6), Float(data, 2), Float(data, 6), Float(data, 10), Float(data, 14));
    }

    public async Task SaveLimitsAsync(LsChannelLimits original, LsChannelLimits edited, CancellationToken token)
    {
        float[] values = [edited.RateHigh, edited.RateLow, edited.PressureHigh, edited.PressureLow];
        if (values.Any(x => !float.IsFinite(x)) || edited.RateLow > edited.RateHigh || edited.PressureLow > edited.PressureHigh)
            throw new InvalidDataException("上下限必须是有效数值，且下限不能大于上限。");
        if (original.Channel != edited.Channel || original.Program != edited.Program || original.Unit != edited.Unit ||
            await ReadLimitsAsync(original.Channel, token) != original)
            throw new InvalidOperationException("仪器配方或阈值已变化，请重新读取。");
        await EnsureIdleAsync(token);
        int address = edited.Channel == 1 ? 10 : 36;
        var payload = new byte[17];
        payload[0] = 16;
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleBigEndian(payload.AsSpan(1 + 4 * i), values[i]);
        var reply = await ExchangeAsync(0x10, address, 8, token, payload);
        if (reply.Length != 5 || Word(reply, 1) != address || Word(reply, 3) != 8 || await ReadLimitsAsync(edited.Channel, token) != edited)
            throw new InvalidDataException("通道阈值写入未确认，请重新读取。");
        reply = await ExchangeAsync(6, 0, 1, token);
        if (reply.Length != 5 || Word(reply, 1) != 0 || Word(reply, 3) != 1 || await ReadLimitsAsync(edited.Channel, token) != edited)
            throw new InvalidDataException("阈值保存或回读未确认。");
    }

    private async Task<byte[]> ExchangeAsync(byte function, int address, int value, CancellationToken token, byte[]? payload = null)
    {
        await _exchangeGate.WaitAsync(token);
        try { return await ExchangeFrameAsync(function, address, value, token, payload); }
        finally { _exchangeGate.Release(); }
    }

    private async Task<byte[]> ExchangeFrameAsync(byte function, int address, int value, CancellationToken token, byte[]? payload)
    {
        await Task.Delay(15, token);
        byte unit = settings.Instrument.StationAddress;
        byte[] request = [unit, function, (byte)(address >> 8), (byte)address, (byte)(value >> 8), (byte)value, ..payload ?? Array.Empty<byte>()];
        byte[] response;
        if (_tcp is not null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(settings.Instrument.TimeoutMilliseconds);
            var stream = _tcp.GetStream();
            ushort id = ++_transaction;
            byte[] frame = [(byte)(id >> 8), (byte)id, 0, 0, 0, (byte)request.Length, ..request];
            await stream.WriteAsync(frame, timeout.Token);
            var header = new byte[7];
            await stream.ReadExactlyAsync(header, timeout.Token);
            var length = Word(header, 4);
            if (Word(header) != id || Word(header, 2) != 0 || header[6] != unit || length is < 3 or > 254)
                throw new InvalidDataException("LS TCP 响应头无效。");
            response = new byte[length - 1];
            await stream.ReadExactlyAsync(response, timeout.Token);
        }
        else
        {
            response = await Task.Run(() => ExchangeSerial(request), token);
        }
        if (response[0] == (function | 0x80)) throw new InvalidDataException($"LS 功能 {function:X2} 异常码 {response[1]:X2}。");
        if (response[0] != function) throw new InvalidDataException("LS 功能码不匹配。");
        return response;
    }

    private byte[] ExchangeSerial(byte[] request)
    {
        var port = _serial ?? throw new InvalidOperationException("LS 串口未连接。");
        ushort crc = Crc(request);
        byte[] frame = [..request, (byte)crc, (byte)(crc >> 8)];
        port.Write(frame, 0, frame.Length);
        byte[] prefix = [(byte)port.ReadByte(), (byte)port.ReadByte(), (byte)port.ReadByte()];
        int length = (prefix[1] & 0x80) != 0 ? 5 : prefix[1] is 5 or 6 or 0x10 ? 8 : 5 + prefix[2];
        var reply = new byte[length];
        prefix.CopyTo(reply, 0);
        for (int pos = 3; pos < length;)
            pos += port.Read(reply, pos, length - pos);
        if (reply[0] != request[0] || Crc(reply) != 0) throw new InvalidDataException("LS RTU 站号或 CRC 错误。");
        return reply[1..^2];
    }

    private static ushort Crc(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0xffff;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (ushort)((crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xa001);
        }
        return crc;
    }

    public void Dispose()
    {
        _tcp?.Dispose();
        _serial?.Dispose();
        _tcp = null;
        _serial = null;
    }
}

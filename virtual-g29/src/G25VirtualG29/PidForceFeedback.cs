// SPDX-License-Identifier: GPL-2.0-only
//
// Phase 1 of docs/pid-ffb-wheel.md: play the PID effects games create on the
// virtual wheel on the physical G25. Constant force only (all Le Mans Ultimate
// uses); other effect types are tracked but not played yet (Phase 2).
using System.Diagnostics;
using HidSharp;
using HIDMaestro;

namespace G25VirtualG29;

/// <summary>
/// Keeps the PID effect state pid.dll writes to the virtual wheel and drives the
/// G25's slot-0 constant force from it. The driver callback only updates state
/// and wakes the writer; the writer thread owns the G25 output stream and sends
/// a command only when the 8-bit force level changes (plus a 1 s refresh).
/// </summary>
sealed class PidForceFeedback : IDisposable
{
    private const ushort Infinite = 0xFFFF;          // PID duration "infinite"
    private const int PidMagnitudeMax = 10000;       // Set Constant Force logical range
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(1);

    private sealed class Effect
    {
        public byte Type;              // PID effect type (1 = constant)
        public ushort DurationMs = Infinite;
        public ushort StartDelayMs;
        public byte Gain = 255;
        public double DirectionX = 1;  // X component of the polar direction
        public short Magnitude;
        public bool Playing;
        public byte Loops;             // 255 = infinite
        public long StartedTicks;
    }

    private readonly object _gate = new();
    private readonly Dictionary<byte, Effect> _effects = new();
    private byte _lastConstantBlock;
    private byte _deviceGain = 255;
    private bool _actuatorsEnabled = true;
    private bool _paused;

    private readonly ProbeLog _log;
    private readonly double _userGain;
    private readonly int _sign;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _writer;
    private volatile bool _stopping;
    private volatile HidStream? _stream;
    private volatile int _currentRange;   // degrees, re-sent on every (re)connect
    private volatile bool _outputDown;    // no G25 output right now (telemetry reports 0)

    // Per-second stats, written by the writer thread only.
    private int _writes, _updates, _clipped, _min = int.MaxValue, _max = int.MinValue;
    private long _statsStart = Stopwatch.GetTimestamp();
    private int _updatesSinceStats;   // Set Constant Force reports (callback thread, Interlocked)
    private long _received;           // all FFB output reports, for the service's ffbHz
    private long _lastReported;
    private volatile int _pendingRange;  // degrees to apply on the writer thread, 0 = none

    public PidForceFeedback(ProbeLog log, int rangeDegrees, double userGain, bool invert)
    {
        _log = log;
        _userGain = userGain;
        // Default sign matches g25ff.dll with Le Mans Ultimate (DirectInput
        // Cartesian direction -1): pid.dll reports that effect as polar 90 deg
        // with the magnitude unchanged, while g25ff.dll sent -magnitude.
        _sign = invert ? 1 : -1;
        _currentRange = rangeDegrees;
        _log.Line($"G25 force feedback: gain {userGain:P0}" + (invert ? ", inverted" : "") + ".");

        // The writer opens the G25 itself: HidHide restarts the wheel right
        // after this, and it may come back in compatibility mode until
        // G25Source switches it to native.
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "G25 PID force feedback", Priority = ThreadPriority.AboveNormal };
        _writer.Start();
    }

    /// <summary>Called on the HIDMaestro callback thread for every output report.</summary>
    public void Handle(HMOutputPacket packet)
    {
        if (packet.Source != HMOutputSource.HidOutput) return;
        Interlocked.Increment(ref _received);
        var d = packet.Data.Span;
        if (d.Length < 1) return;

        lock (_gate)
        {
            switch (packet.ReportId)
            {
            case 0x11 when d.Length >= 17: // Set Effect
            {
                var e = GetOrAdd(d[0]);
                e.Type = d[1];
                e.DurationMs = U16(d, 2);
                e.StartDelayMs = U16(d, 8);
                e.Gain = d[10];
                // Direction enable (bit 2): polar angle in the first direction
                // field, 0..32767 over 0..360 deg, 0 = north, 90 deg = +X.
                // Otherwise the axes-enable bits pick the axis: X (bit 0) is +X.
                if ((d[12] & 0x04) != 0)
                    e.DirectionX = Math.Sin(U16(d, 13) * 2 * Math.PI / 32768.0);
                else
                    e.DirectionX = (d[12] & 0x01) != 0 ? 1 : 0;
                if (e.Type == 1) _lastConstantBlock = d[0];
                break;
            }
            case 0x15 when d.Length >= 3:  // Set Constant Force
            {
                // pid.dll sends this one with block 0 although the effect is
                // block 1 (seen with LMU and pid-test): fall back to the last
                // constant effect set up.
                var e = _effects.TryGetValue(d[0], out var x) && x.Type == 1 ? x
                      : _effects.TryGetValue(_lastConstantBlock, out var y) ? y : null;
                if (e == null) break;
                e.Magnitude = (short)(d[1] | d[2] << 8);
                Interlocked.Increment(ref _updatesSinceStats);
                break;
            }
            case 0x1A when d.Length >= 3:  // Effect Operation
            {
                if (!_effects.TryGetValue(d[0], out var e)) break;
                if (d[1] == 2) foreach (var other in _effects.Values) other.Playing = false; // solo
                if (d[1] is 1 or 2)
                {
                    e.Playing = true;
                    e.Loops = d[2];
                    e.StartedTicks = Stopwatch.GetTimestamp();
                }
                else if (d[1] == 3) e.Playing = false;
                break;
            }
            case 0x1B:                     // Block Free
                _effects.Remove(d[0]);
                break;
            case 0x1C:                     // Device Control
                switch (d[0])
                {
                case 1: _actuatorsEnabled = true; break;
                case 2: _actuatorsEnabled = false; break;
                case 3: foreach (var e in _effects.Values) e.Playing = false; break;
                case 4: _effects.Clear(); _paused = false; _actuatorsEnabled = true; break;
                case 5: _paused = true; break;
                case 6: _paused = false; break;
                }
                break;
            case 0x1D:                     // Device Gain
                _deviceGain = d[0];
                break;
            default:
                return;
            }
        }
        _wake.Set();
    }

    /// <summary>FFB reports received since the last call (telemetry).</summary>
    public long TakeReceivedDelta()
    {
        var now = Interlocked.Read(ref _received);
        var delta = now - Interlocked.Exchange(ref _lastReported, now);
        // While the G25 output is down, report no FFB, so the service's status
        // does not claim force feedback that is not reaching the wheel.
        return _outputDown ? 0 : delta;
    }

    /// <summary>Apply a new rotation range mid-session (SET_RANGE only).</summary>
    public void SetRange(int degrees)
    {
        _pendingRange = degrees;
        _wake.Set();
    }

    private Effect GetOrAdd(byte block)
    {
        if (!_effects.TryGetValue(block, out var e)) _effects[block] = e = new Effect();
        return e;
    }

    private static ushort U16(ReadOnlySpan<byte> d, int at) => (ushort)(d[at] | d[at + 1] << 8);

    // Sum of playing constant effects, -32768..32767 G25 units, sign applied.
    private int DesiredForce(out bool clipped)
    {
        clipped = false;
        double total = 0;
        lock (_gate)
        {
            if (!_actuatorsEnabled || _paused) return 0;
            var now = Stopwatch.GetTimestamp();
            foreach (var e in _effects.Values)
            {
                if (!e.Playing || e.Type != 1) continue;
                var elapsedMs = Stopwatch.GetElapsedTime(e.StartedTicks, now).TotalMilliseconds - e.StartDelayMs;
                if (elapsedMs < 0) continue;
                if (e.DurationMs != Infinite && e.Loops != 255 &&
                    elapsedMs >= (double)e.DurationMs * Math.Max((byte)1, e.Loops))
                {
                    e.Playing = false;
                    continue;
                }
                total += e.Magnitude * (e.Gain / 255.0) * e.DirectionX;
            }
            total *= _deviceGain / 255.0;
        }
        var force = total * _userGain * _sign * 32767.0 / PidMagnitudeMax;
        if (force > 32767 || force < -32768) clipped = true;
        return (int)Math.Round(Math.Clamp(force, -32768, 32767));
    }

    // Writer thread: (re)open the G25's native output and set it up: autocenter
    // off and the current range. Used at start and after every write failure,
    // so a re-enumerated wheel (HidHide restart, native switch, replug) gets the
    // same setup. Retries until it works or we stop: the worker exits on its own
    // when the wheel is really gone (G25Source), so giving up here would only
    // leave the session without force feedback.
    private bool Connect(bool reconnect)
    {
        try { _stream?.Dispose(); } catch { }
        _stream = null;
        _outputDown = true;
        var waiting = Stopwatch.StartNew();
        var warned = false;
        while (!_stopping)
        {
            if (G25ForceFeedbackRelay.TryAcquireStream() is { } stream)
            {
                try
                {
                    if (!reconnect) stream.Write(Libg25.StopAll());
                    stream.Write(Libg25.DisableAutocenter());
                    var range = _currentRange;
                    if (range > 0 && Libg25.SetRange(range) is { } setRange) stream.Write(setRange);
                    _stream = stream;
                    _outputDown = false;
                    _log.Line(reconnect
                        ? $"G25 force feedback reconnected (autocenter off, range {range} deg)."
                        : $"G25 force feedback output open: autocenter off, range {range} deg.");
                    return true;
                }
                catch { try { stream.Dispose(); } catch { } }
            }
            if (!warned && waiting.Elapsed > TimeSpan.FromSeconds(10))
            {
                warned = true;
                _log.Error("G25 force feedback: still waiting for the wheel's output (046D:C299)...");
            }
            Thread.Sleep(250);
        }
        return false;
    }

    private void WriteLoop()
    {
        if (!Connect(reconnect: false)) return;
        byte[]? last = null;
        var lastWrite = Stopwatch.GetTimestamp();
        while (!_stopping)
        {
            try
            {
                _wake.WaitOne(5);
                if (_stopping) break;

                if (Interlocked.Exchange(ref _pendingRange, 0) is var degrees and > 0)
                {
                    _currentRange = degrees;
                    if (Libg25.SetRange(degrees) is { } range)
                    {
                        if (!Write(range)) { last = null; continue; }
                        _log.Line($"Wheel range: {degrees} deg");
                    }
                }

                var force = DesiredForce(out var clipped);
                var command = Libg25.ConstantForce(force);
                _updates++;
                if (clipped) _clipped++;
                _min = Math.Min(_min, force);
                _max = Math.Max(_max, force);

                if (last == null || !command.AsSpan().SequenceEqual(last) || Stopwatch.GetElapsedTime(lastWrite) >= Refresh)
                {
                    // On failure Write has reconnected; resend on the next pass.
                    if (!Write(command)) { last = null; continue; }
                    last = command;
                    lastWrite = Stopwatch.GetTimestamp();
                    _writes++;
                }
                ReportStats();
            }
            catch (Exception ex) when (!_stopping)
            {
                // Never let one bad pass end force feedback (or the process,
                // without a StopAll): log, zero the wheel, carry on.
                _log.Error($"G25 force feedback error: {ex.Message}");
                try { _stream?.Write(Libg25.StopAll()); } catch { }
                last = null;
                Thread.Sleep(100);
            }
        }
    }

    private void ReportStats()
    {
        var elapsed = Stopwatch.GetElapsedTime(_statsStart);
        if (elapsed < TimeSpan.FromSeconds(1)) return;
        var reports = Interlocked.Exchange(ref _updatesSinceStats, 0);
        if (reports > 0 || _max != 0 || _min != 0)
            _log.Line($"  ffb {elapsed.TotalMilliseconds:0}ms: game updates {reports}, G25 writes {_writes}, " +
                      $"force {_min * 100 / 32768}%..{_max * 100 / 32768}%" + (_clipped > 0 ? $", clipped {_clipped}" : ""));
        _writes = _updates = _clipped = 0;
        _min = int.MaxValue;
        _max = int.MinValue;
        _statsStart = Stopwatch.GetTimestamp();
    }

    // Writer thread only. False when the write failed: the output has then been
    // reopened (or we are stopping) and the caller should resend its state.
    private bool Write(byte[] report)
    {
        try
        {
            _stream!.Write(report);
            return true;
        }
        catch (Exception ex) when (!_stopping)
        {
            _log.Error($"G25 force feedback write failed ({ex.Message}); reconnecting...");
            Connect(reconnect: true);
            return false;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        var stopped = _writer.Join(2000);
        if (!stopped) _log.Error("G25 force feedback writer did not stop in 2 s; stopping the wheel anyway.");
        // Never leave a force on the wheel, even if the writer is stuck: one
        // more 8-byte report next to it is harmless.
        try { _stream?.Write(Libg25.StopAll()); } catch { }
        if (stopped) _wake.Dispose();
        try { _stream?.Dispose(); } catch { }
        _log.Line("G25 force feedback off.");
    }
}

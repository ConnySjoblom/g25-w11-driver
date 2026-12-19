// SPDX-License-Identifier: GPL-2.0-only
//
// docs/pid-ffb-wheel.md: play the PID effects games create on the virtual
// wheel on the physical G25. PidEffectEngine keeps the effects and decides what
// each G25 slot plays; this class owns the threads and the wheel.
using System.Diagnostics;
using HidSharp;
using HIDMaestro;

namespace G25VirtualG29;

/// <summary>
/// Feeds the PID reports pid.dll writes to the virtual wheel into a
/// <see cref="PidEffectEngine"/> and plays the result on the G25. The driver
/// callback only updates state and wakes the writer; the writer thread owns the
/// G25 output stream. Slot 0 (summed forces) is sent when its 8-bit level
/// changes, plus a 1 s refresh; slots 1-3 (spring, damper, friction) when their
/// command changes.
/// </summary>
sealed class PidForceFeedback : IDisposable
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly PidEffectEngine _engine = new();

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
    private int _reportsSinceStats;   // FFB output reports (callback thread, Interlocked)
    private int _constantsReported;   // engine's Set Constant Force count at the last stats line
    private string _active = "";      // effect kinds playing, for the stats line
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
        Interlocked.Increment(ref _reportsSinceStats);
        lock (_gate) _engine.Handle(packet.ReportId, packet.Data.Span, Stopwatch.GetTimestamp());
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

    // The engine's state now, as G25 commands. Slot 0 always carries a
    // constant force (0 when nothing plays, as since Phase 1); slots 1-3 are
    // null when no effect of their kind plays.
    private (int Force, bool Clipped, byte[]?[] Conditions) Desired()
    {
        PidEffectEngine.Output output;
        lock (_gate) output = _engine.Compute(Stopwatch.GetTimestamp());
        _active = output.Active;

        var force = output.Force * _userGain * _sign * 32767.0 / PidEffectEngine.Nominal;
        var clipped = force > 32767 || force < -32768;
        var conditions = new byte[]?[4];
        if (output.Spring is { } s)
            conditions[1] = Libg25.Spring(Position(s.Offset - s.DeadBand / 2), Position(s.Offset + s.DeadBand / 2),
                                          Coefficient(s.NegativeCoefficient), Coefficient(s.PositiveCoefficient), Clip(s.Saturation));
        if (output.Damper is { } d)
            conditions[2] = Libg25.Damper(Coefficient(d.NegativeCoefficient), Coefficient(d.PositiveCoefficient), Clip(d.Saturation));
        if (output.Friction is { } f)
            conditions[3] = Libg25.Friction(Coefficient(f.NegativeCoefficient), Coefficient(f.PositiveCoefficient), Clip(f.Saturation));
        return ((int)Math.Round(Math.Clamp(force, -32768, 32767)), clipped, conditions);

        // PID units (+-10000) to the G25's: positions keep their scale, strengths
        // take the user's gain like the summed force does.
        static int Position(double v) => (int)Math.Round(Math.Clamp(v, -PidEffectEngine.Nominal, PidEffectEngine.Nominal) * 32767 / PidEffectEngine.Nominal);
        int Coefficient(double v) => (int)Math.Round(Math.Clamp(v * _userGain * 32767 / PidEffectEngine.Nominal, -32768, 32767));
        int Clip(double v) => (int)Math.Round(Math.Clamp(v * _userGain * 65535 / PidEffectEngine.Nominal, 0, 65535));
    }

    // g25ff.dll's slot rule: a command that replaces a playing one of the same
    // slot uses the update opcode (low nibble 0xC), so the effect is not
    // restarted; a stop form (low nibble 3, e.g. saturation 0) is never playing.
    internal static byte[] SlotCommand(int slot, byte[]? desired, byte[]? last)
    {
        if (desired == null) return Libg25.StopSlot(slot);
        static bool IsStop(byte[] c) => (c[1] & 0x0F) == 0x03;
        if (last == null || IsStop(desired) || IsStop(last)) return desired;
        var update = (byte[])desired.Clone();
        update[1] = (byte)((update[1] & 0xF0) | 0x0C);
        return update;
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
        var lastConditions = new byte[]?[4];     // what each condition slot plays (null = stopped)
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
                        if (!Write(range)) { Forget(); continue; }
                        _log.Line($"Wheel range: {degrees} deg");
                    }
                }

                var (force, clipped, conditions) = Desired();
                var command = Libg25.ConstantForce(force);
                _updates++;
                if (clipped) _clipped++;
                _min = Math.Min(_min, force);
                _max = Math.Max(_max, force);

                if (last == null || !command.AsSpan().SequenceEqual(last) || Stopwatch.GetElapsedTime(lastWrite) >= Refresh)
                {
                    // On failure Write has reconnected; resend on the next pass.
                    if (!Write(command)) { Forget(); continue; }
                    last = command;
                    lastWrite = Stopwatch.GetTimestamp();
                    _writes++;
                }

                var failed = false;
                for (var slot = 1; slot <= 3 && !failed; slot++)
                {
                    var desired = conditions[slot];
                    var previous = lastConditions[slot];
                    if (desired == null ? previous == null : previous != null && desired.AsSpan().SequenceEqual(previous)) continue;
                    if (!Write(SlotCommand(slot, desired, previous))) { failed = true; break; }
                    lastConditions[slot] = desired;
                    _writes++;
                }
                if (failed) { Forget(); continue; }
                ReportStats();
            }
            catch (Exception ex) when (!_stopping)
            {
                // Never let one bad pass end force feedback (or the process,
                // without a StopAll): log, zero the wheel, carry on.
                _log.Error($"G25 force feedback error: {ex.Message}");
                try { _stream?.Write(Libg25.StopAll()); } catch { }
                Forget();
                Thread.Sleep(100);
            }
        }

        // After a reconnect or StopAll the wheel plays nothing: send it all again.
        void Forget()
        {
            last = null;
            Array.Clear(lastConditions);
        }
    }

    private void ReportStats()
    {
        var elapsed = Stopwatch.GetElapsedTime(_statsStart);
        if (elapsed < TimeSpan.FromSeconds(1)) return;
        var reports = Interlocked.Exchange(ref _reportsSinceStats, 0);
        int constants;
        lock (_gate) constants = _engine.ConstantUpdates;
        var constantUpdates = constants - _constantsReported;
        _constantsReported = constants;
        if (reports > 0 || _max != 0 || _min != 0 || _active.Length > 0)
            _log.Line($"  ffb {elapsed.TotalMilliseconds:0}ms: game updates {constantUpdates} (reports {reports}), G25 writes {_writes}, " +
                      $"force {_min * 100 / 32768}%..{_max * 100 / 32768}%" + (_clipped > 0 ? $", clipped {_clipped}" : "") +
                      (_active.Length > 0 ? $", playing: {_active}" : ""));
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

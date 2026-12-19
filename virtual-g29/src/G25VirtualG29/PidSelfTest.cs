// SPDX-License-Identifier: GPL-2.0-only
// "pid-selftest": feeds PidEffectEngine the PID reports pid.dll writes and
// checks what the G25 slots would play. No devices needed (CI runs it).
using System.Diagnostics;
using Kind = G25VirtualG29.PidEffectEngine.Kind;

namespace G25VirtualG29;

static class PidSelfTest
{
    private static int _checks, _failures;

    public static int Run()
    {
        ConstantStreamedToBlockZero();
        ParametersBindToTheEffectNamedNext();
        ConditionsPickTheStrongestPerSlot();
        WaveformsRampsEnvelopes();
        DurationsGainsAndControl();
        CustomForce();
        SlotCommands();
        Console.WriteLine(_failures == 0
            ? $"pid-selftest: all {_checks} checks passed."
            : $"pid-selftest: {_failures} of {_checks} checks FAILED.");
        return _failures == 0 ? 0 : 1;
    }

    // --- PID report builders (HIDMaestro 1.7.3 layouts, report id separate) ---
    static long T(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    static byte[] SetEffect(byte block, Kind kind, ushort durationMs = 0xFFFF, byte gain = 255,
                            ushort polar = 8192, ushort startDelay = 0, ushort samplePeriod = 0)
    {
        var d = new byte[21];
        d[0] = block; d[1] = (byte)kind;
        Put16(d, 2, durationMs); Put16(d, 6, samplePeriod); Put16(d, 8, startDelay);
        d[10] = gain; d[11] = 0xFF; d[12] = 0x05;   // X axis + direction enable
        Put16(d, 13, polar);
        return d;
    }
    static byte[] Constant(byte block, short magnitude) { var d = new byte[3]; d[0] = block; Put16(d, 1, (ushort)magnitude); return d; }
    static byte[] Ramp(byte block, short start, short end) { var d = new byte[5]; d[0] = block; Put16(d, 1, (ushort)start); Put16(d, 3, (ushort)end); return d; }
    static byte[] Periodic(byte block, ushort magnitude, short offset, ushort phase, uint period)
    { var d = new byte[11]; d[0] = block; Put16(d, 1, magnitude); Put16(d, 3, (ushort)offset); Put16(d, 5, phase); Put32(d, 7, period); return d; }
    static byte[] Envelope(byte block, ushort attackLevel, ushort fadeLevel, uint attackMs, uint fadeMs)
    { var d = new byte[13]; d[0] = block; Put16(d, 1, attackLevel); Put16(d, 3, fadeLevel); Put32(d, 5, attackMs); Put32(d, 9, fadeMs); return d; }
    static byte[] Condition(byte block, short offset, short positive, short negative, ushort saturation, ushort deadBand = 0, int axis = 0)
    {
        var d = new byte[14];
        d[0] = block; d[1] = (byte)(axis << 4);
        Put16(d, 2, (ushort)offset); Put16(d, 4, (ushort)positive); Put16(d, 6, (ushort)negative);
        Put16(d, 8, saturation); Put16(d, 10, saturation); Put16(d, 12, deadBand);
        return d;
    }
    static byte[] Operation(byte block, byte op, byte loops = 1) => new[] { block, op, loops };
    static void Put16(byte[] d, int at, ushort v) { d[at] = (byte)v; d[at + 1] = (byte)(v >> 8); }
    static void Put32(byte[] d, int at, uint v) { for (var i = 0; i < 4; i++) d[at + i] = (byte)(v >> (8 * i)); }

    static void Check(bool ok, string what)
    {
        _checks++;
        if (ok) return;
        _failures++;
        Console.Error.WriteLine($"FAIL: {what}");
    }
    static bool Near(double actual, double expected, double tolerance) => Math.Abs(actual - expected) <= tolerance;

    // --- Tests ---

    // Le Mans Ultimate's pattern: one constant effect, then Set Constant Force
    // for block 0 at 400 Hz with no Effect Operation.
    static void ConstantStreamedToBlockZero()
    {
        var e = new PidEffectEngine();
        e.Handle(0x15, Constant(0, 0), T(0));
        e.Handle(0x11, SetEffect(1, Kind.Constant), T(0.1));
        e.Handle(0x1A, Operation(1, 1), T(0.2));
        for (var i = 1; i <= 40; i++) e.Handle(0x15, Constant(0, 4000), T(2.5 * i + 20));
        var o = e.Compute(T(200));
        Check(Near(o.Force, 4000, 1), $"streamed block-0 constant reaches the effect (got {o.Force:0})");
        Check(o.Active == "constant", $"active list (got '{o.Active}')");
        e.Handle(0x11, SetEffect(1, Kind.Constant, polar: 24576), T(300));   // 270 deg = -X
        Check(Near(e.Compute(T(301)).Force, -4000, 1), "direction 270 deg flips the force");
    }

    // pid.dll writes a new effect's parameters to block 0 before naming it.
    static void ParametersBindToTheEffectNamedNext()
    {
        var e = new PidEffectEngine();
        e.Handle(0x11, SetEffect(1, Kind.Constant), T(0));
        e.Handle(0x15, Constant(1, 1000), T(0));
        e.Handle(0x1A, Operation(1, 1), T(0));
        // Second constant effect: magnitude first (block 0), then Set Effect 2.
        e.Handle(0x15, Constant(0, 5000), T(100));
        Check(Near(e.Compute(T(100.1)).Force, 5000, 1), "block-0 write lands on the last constant meanwhile");
        e.Handle(0x11, SetEffect(2, Kind.Constant), T(100.2));
        e.Handle(0x1A, Operation(2, 1), T(100.3));
        Check(Near(e.Compute(T(101)).Force, 6000, 1), $"moved to effect 2 and effect 1 restored (got {e.Compute(T(101)).Force:0})");
        // A late Set Effect (outside the burst) does not steal anything.
        e.Handle(0x15, Constant(0, 2000), T(200));     // a streamed update for effect 2
        e.Handle(0x11, SetEffect(3, Kind.Constant), T(400));
        e.Handle(0x1A, Operation(3, 1), T(400));
        Check(Near(e.Compute(T(401)).Force, 1000 + 2000, 1), $"stale block-0 write stays where it was (got {e.Compute(T(401)).Force:0})");

        // A spring's condition (block 0) does not touch the constant force.
        e.Handle(0x13, Condition(0, 0, 8000, 8000, 10000), T(500));
        e.Handle(0x11, SetEffect(4, Kind.Spring), T(500.1));
        e.Handle(0x1A, Operation(4, 1), T(500.2));
        var o = e.Compute(T(501));
        Check(o.Spring is { PositiveCoefficient: 8000 }, "spring gets its block-0 condition");
        Check(Near(o.Force, 3000, 1), "constant force unchanged by the spring");
    }

    static void ConditionsPickTheStrongestPerSlot()
    {
        var e = new PidEffectEngine();
        void Add(byte block, Kind kind, short coefficient, ushort saturation = 10000, byte gain = 255)
        {
            e.Handle(0x11, SetEffect(block, kind, gain: gain), T(0));
            e.Handle(0x13, Condition(block, 0, coefficient, coefficient, saturation), T(0));
            e.Handle(0x1A, Operation(block, 1), T(0));
        }
        Add(1, Kind.Damper, 3000);
        Add(2, Kind.Inertia, 6000);
        Add(3, Kind.Friction, 2000);
        Add(4, Kind.Spring, 9000, saturation: 0);          // saturation 0: plays nothing
        var o = e.Compute(T(10));
        Check(o.Damper is { PositiveCoefficient: 6000 }, "inertia and damper share slot 2, strongest wins");
        Check(o.Friction is { NegativeCoefficient: 2000 }, "friction in slot 3");
        Check(o.Spring == null, "a spring with saturation 0 is left out");
        Check(o.Force == 0 && o.Active == "damper friction inertia", $"no summed force; active '{o.Active}'");
        e.Handle(0x13, Condition(2, 0, 9000, 9000, 10000, axis: 1), T(11));   // Y axis: ignored
        Check(e.Compute(T(12)).Damper is { PositiveCoefficient: 6000 }, "a Y-axis condition is ignored");
        e.Handle(0x1D, new byte[] { 128 }, T(13));
        Check(e.Compute(T(14)).Damper is { } d && Near(d.PositiveCoefficient, 6000 * 128 / 255.0, 0.5), "device gain scales conditions");
    }

    static void WaveformsRampsEnvelopes()
    {
        var e = new PidEffectEngine();
        e.Handle(0x11, SetEffect(1, Kind.Sine), T(0));
        e.Handle(0x14, Periodic(1, 10000, 0, 0, 1000), T(0));
        e.Handle(0x1A, Operation(1, 1), T(0));
        Check(Near(e.Compute(T(250)).Force, 10000, 5), "sine peak at a quarter period");
        Check(Near(e.Compute(T(750)).Force, -10000, 5), "sine trough at three quarters");
        e.Handle(0x14, Periodic(1, 5000, 2000, 9000, 1000), T(1000));   // phase 90 deg, offset
        Check(Near(e.Compute(T(1000)).Force, 7000, 5), "phase and offset");
        e.Handle(0x1A, Operation(1, 3), T(1001));
        Check(e.Compute(T(1002)).Force == 0, "stopped effect plays nothing");

        foreach (var (kind, at, expected) in new[] {
            (Kind.Square, 100.0, 10000.0), (Kind.Square, 600.0, -10000.0),
            (Kind.Triangle, 0.0, 10000.0), (Kind.Triangle, 500.0, -10000.0),
            (Kind.SawtoothUp, 0.0, -10000.0), (Kind.SawtoothDown, 0.0, 10000.0) })
            Check(Near(PidEffectEngine.Wave(kind, at, 1000, 0) * 10000, expected, 1), $"{kind} at {at} ms");

        var r = new PidEffectEngine();
        r.Handle(0x11, SetEffect(1, Kind.Ramp, durationMs: 1000), T(0));
        r.Handle(0x16, Ramp(1, -10000, 10000), T(0));
        r.Handle(0x1A, Operation(1, 1), T(0));
        Check(Near(r.Compute(T(500)).Force, 0, 30), "ramp midpoint");
        Check(Near(r.Compute(T(900)).Force, 8000, 30), "ramp near the end");

        var v = new PidEffectEngine();
        v.Handle(0x11, SetEffect(1, Kind.Constant, durationMs: 1000), T(0));
        v.Handle(0x15, Constant(1, 10000), T(0));
        v.Handle(0x12, Envelope(1, 0, 0, 100, 200), T(0));
        v.Handle(0x1A, Operation(1, 1), T(0));
        Check(Near(v.Compute(T(50)).Force, 5000, 30), "attack halfway");
        Check(Near(v.Compute(T(500)).Force, 10000, 1), "sustain");
        Check(Near(v.Compute(T(900)).Force, 5000, 30), "fade halfway");
    }

    static void DurationsGainsAndControl()
    {
        var e = new PidEffectEngine();
        e.Handle(0x11, SetEffect(1, Kind.Constant, durationMs: 100, gain: 128, startDelay: 50), T(0));
        e.Handle(0x15, Constant(1, 10000), T(0));
        e.Handle(0x1A, Operation(1, 1, loops: 2), T(0));
        Check(e.Compute(T(25)).Force == 0, "start delay");
        Check(Near(e.Compute(T(100)).Force, 10000 * 128 / 255.0, 1), "effect gain");
        Check(e.Compute(T(200)).Force != 0, "second loop still playing");
        Check(e.Compute(T(260)).Force == 0, "finished after two loops");

        e.Handle(0x11, SetEffect(2, Kind.Constant), T(300));
        e.Handle(0x15, Constant(2, 3000), T(300));
        e.Handle(0x1A, Operation(2, 1), T(300));
        e.Handle(0x1C, new byte[] { 5 }, T(301));            // pause
        Check(e.Compute(T(302)).Force == 0, "pause");
        e.Handle(0x1C, new byte[] { 6 }, T(303));            // continue
        Check(Near(e.Compute(T(304)).Force, 3000, 1), "continue");
        e.Handle(0x1C, new byte[] { 2 }, T(305));            // actuators off
        Check(e.Compute(T(306)).Force == 0, "actuators disabled");
        e.Handle(0x1C, new byte[] { 4 }, T(307));            // reset
        e.Handle(0x15, Constant(0, 3000), T(308));
        Check(e.Compute(T(309)).Force == 0, "reset clears the effects");
        e.Handle(0x11, SetEffect(5, Kind.Constant), T(310));
        e.Handle(0x15, Constant(5, 1000), T(310));
        e.Handle(0x1A, Operation(5, 1), T(310));
        e.Handle(0x1B, new byte[] { 5 }, T(311));            // block free
        Check(e.Compute(T(312)).Force == 0, "freed effect is gone");
    }

    static void CustomForce()
    {
        var e = new PidEffectEngine();
        e.Handle(0x11, SetEffect(1, Kind.Custom), T(0));
        var data = new byte[15];
        data[0] = 1;
        for (var i = 0; i < 12; i++) data[3 + i] = (byte)(sbyte)(i < 6 ? 127 : -127);
        e.Handle(0x17, data, T(0));
        e.Handle(0x1E, new byte[] { 1, 12, 10, 0 }, T(0));  // 12 samples, 10 ms each
        e.Handle(0x1A, Operation(1, 1), T(0));
        Check(Near(e.Compute(T(15)).Force, 10000, 1), "custom sample 1");
        Check(Near(e.Compute(T(75)).Force, -10000, 1), "custom sample 7");
        Check(Near(e.Compute(T(125)).Force, 10000, 1), "custom force repeats");
    }

    static void SlotCommands()
    {
        var damper = Libg25.Damper(20000, 20000, 30000);
        Check(PidForceFeedback.SlotCommand(2, damper, null)[1] == 0x41, "first damper starts the slot");
        Check(PidForceFeedback.SlotCommand(2, damper, Libg25.Damper(1000, 1000, 30000))[1] == 0x4C, "a change updates in place");
        var stop = Libg25.Damper(1000, 1000, 0);
        Check(PidForceFeedback.SlotCommand(2, stop, damper)[1] == 0x43, "saturation 0 is sent as the stop form");
        Check(PidForceFeedback.SlotCommand(2, damper, stop)[1] == 0x41, "after a stop form the slot starts again");
        Check(PidForceFeedback.SlotCommand(3, null, damper)[1] == 0x83, "no effect stops the slot");
        Check(Libg25.Spring(0, 0, 32767, 32767, 65535)[1] == 0x21, "spring in slot 1");
    }
}

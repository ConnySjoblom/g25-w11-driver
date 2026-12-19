// SPDX-License-Identifier: GPL-2.0-only
//
// Phase 2 of docs/pid-ffb-wheel.md: the full PID effect set. Keeps the effect
// state pid.dll writes to the virtual wheel and works out what each of the
// G25's four hardware slots should play, with the same layout g25ff.dll uses:
//   slot 0  the sum of constant, ramp, periodic and custom forces, computed
//           here (with envelopes) and sent as a constant force;
//   slot 1  the strongest spring        (G25 hardware spring);
//   slot 2  the strongest damper/inertia (G25 hardware damper);
//   slot 3  the strongest friction      (G25 hardware friction).
// No I/O and no locking: PidForceFeedback owns the thread safety and the wheel.
// Report layouts: HIDMaestro 1.7.3 HidDescriptorBuilder.AddPidFfbBlock.
using System.Diagnostics;

namespace G25VirtualG29;

sealed class PidEffectEngine
{
    public const int Nominal = 10000;           // PID magnitudes, coefficients, levels
    private const ushort Infinite = 0xFFFF;     // PID duration "infinite"
    // Parameter writes for "block 0" (see Orphan) bind to an effect named
    // within this time; pid.dll sends one SetParameters call as one burst.
    private static readonly long BindWindow = Stopwatch.Frequency / 100;   // 10 ms

    public enum Kind : byte
    {
        None = 0, Constant = 1, Ramp = 2, Square = 3, Sine = 4, Triangle = 5,
        SawtoothUp = 6, SawtoothDown = 7, Spring = 8, Damper = 9, Inertia = 10,
        Friction = 11, Custom = 12,
    }

    // Which kinds of parameter report there are, and which effects take them.
    private enum Group { Constant, Ramp, Periodic, Condition, Envelope, Custom }

    private static bool Accepts(Kind kind, Group group) => group switch
    {
        Group.Constant => kind == Kind.Constant,
        Group.Ramp => kind == Kind.Ramp,
        Group.Periodic => kind is >= Kind.Square and <= Kind.SawtoothDown,
        Group.Condition => kind is >= Kind.Spring and <= Kind.Friction,
        Group.Envelope => IsSynthesized(kind),
        Group.Custom => kind == Kind.Custom,
        _ => false,
    };

    public static bool IsSynthesized(Kind kind) => kind is >= Kind.Constant and <= Kind.SawtoothDown or Kind.Custom;

    private record struct ConstantP(short Magnitude);
    private record struct RampP(short Start, short End);
    private record struct PeriodicP(ushort Magnitude, short Offset, ushort Phase, uint PeriodMs);
    private record struct EnvelopeP(bool Set, ushort AttackLevel, ushort FadeLevel, uint AttackMs, uint FadeMs);
    private record struct ConditionP(bool Set, short Offset, short PositiveCoefficient, short NegativeCoefficient,
                                     ushort PositiveSaturation, ushort NegativeSaturation, ushort DeadBand);
    // Samples are replaced, never changed in place, so a snapshot stays valid.
    private record struct CustomP(sbyte[] Samples, int Count, ushort SamplePeriodMs);

    private sealed class Effect
    {
        public Kind Kind;
        public ushort DurationMs = Infinite;
        public ushort StartDelayMs;
        public ushort SamplePeriodMs;
        public byte Gain = 255;
        public double DirectionX = 1;   // X component of the direction
        public bool Playing;
        public byte Loops;              // 255 = infinite
        public long StartedTicks;
        public ConstantP Constant;
        public RampP Ramp;
        public PeriodicP Periodic;
        public EnvelopeP Envelope;
        public ConditionP Condition;    // X axis
        public CustomP Custom = new(Array.Empty<sbyte>(), 0, 0);

        public object Get(Group g) => g switch
        {
            Group.Constant => Constant, Group.Ramp => Ramp, Group.Periodic => Periodic,
            Group.Condition => Condition, Group.Envelope => Envelope, _ => Custom,
        };

        public void Set(Group g, object value)
        {
            switch (g)
            {
            case Group.Constant: Constant = (ConstantP)value; break;
            case Group.Ramp: Ramp = (RampP)value; break;
            case Group.Periodic: Periodic = (PeriodicP)value; break;
            case Group.Condition: Condition = (ConditionP)value; break;
            case Group.Envelope: Envelope = (EnvelopeP)value; break;
            case Group.Custom: Custom = (CustomP)value; break;
            }
        }
    }

    // A parameter write addressed to block 0. pid.dll does that for the
    // type-specific reports (seen with Le Mans Ultimate: every Set Constant
    // Force at 400 Hz) and names the effect, if at all, only afterwards with
    // Set Effect or Effect Operation (PadForge, HMaestroFfbDecoder, sees the
    // same). So apply the write at once to the effect of that kind used last
    // (what a lone streamed update means) and remember how to undo it; if
    // another effect is then named within the burst, move the values there.
    private sealed record Orphan(object Value, byte? Target, object? Previous, long Ticks);

    private readonly Dictionary<byte, Effect> _effects = new();
    private readonly Dictionary<Group, byte> _lastUsed = new();
    private readonly Dictionary<Group, Orphan> _orphans = new();
    private byte _deviceGain = 255;
    private bool _actuatorsEnabled = true;
    private bool _paused;

    /// <summary>Set Constant Force reports seen (telemetry).</summary>
    public int ConstantUpdates { get; private set; }

    public void Handle(byte reportId, ReadOnlySpan<byte> d, long now)
    {
        if (d.Length < 1) return;
        switch (reportId)
        {
        case 0x11 when d.Length >= 17:   // Set Effect
        {
            var e = GetOrAdd(d[0]);
            e.Kind = (Kind)d[1];
            e.DurationMs = U16(d, 2);
            e.SamplePeriodMs = U16(d, 6);
            e.StartDelayMs = U16(d, 8);
            e.Gain = d[10];
            // Direction enable (bit 2): polar angle in the first direction
            // field, 0..32767 over 0..360 deg, 0 = north, 90 deg = +X.
            // Otherwise the axes-enable bits pick the axis: X (bit 0) is +X.
            if ((d[12] & 0x04) != 0)
                e.DirectionX = Math.Sin(U16(d, 13) * 2 * Math.PI / 32768.0);
            else
                e.DirectionX = (d[12] & 0x01) != 0 ? 1 : 0;
            Named(d[0], e, now);
            break;
        }
        case 0x12 when d.Length >= 13:   // Set Envelope
            Write(d[0], Group.Envelope, new EnvelopeP(true, U16(d, 1), U16(d, 3), U32(d, 5), U32(d, 9)), now);
            break;
        case 0x13 when d.Length >= 14:   // Set Condition
        {
            // Byte 1: parameter block offset (bits 0-3), then the type-specific
            // block offset of axis 0 (bits 4-5): the axis this block is for.
            // The wheel is X; a second axis (Y) is ignored.
            if (((d[1] >> 4) & 0x03) != 0) break;
            Write(d[0], Group.Condition, new ConditionP(true, S16(d, 2), S16(d, 4), S16(d, 6),
                                                         U16(d, 8), U16(d, 10), U16(d, 12)), now);
            break;
        }
        case 0x14 when d.Length >= 11:   // Set Periodic
            Write(d[0], Group.Periodic, new PeriodicP(U16(d, 1), S16(d, 3), U16(d, 5), U32(d, 7)), now);
            break;
        case 0x15 when d.Length >= 3:    // Set Constant Force
            Write(d[0], Group.Constant, new ConstantP(S16(d, 1)), now);
            ConstantUpdates++;
            break;
        case 0x16 when d.Length >= 5:    // Set Ramp Force
            Write(d[0], Group.Ramp, new RampP(S16(d, 1), S16(d, 3)), now);
            break;
        case 0x17 when d.Length >= 15:   // Custom Force Data: offset (samples) + 12 samples
        {
            var current = CurrentCustom(d[0]);
            var offset = U16(d, 1);
            if (offset > 4096) break;   // far beyond any real custom force; not worth the memory
            var samples = new sbyte[Math.Max(current.Samples.Length, offset + 12)];
            current.Samples.CopyTo(samples, 0);
            for (var i = 0; i < 12; i++) samples[offset + i] = (sbyte)d[3 + i];
            Write(d[0], Group.Custom, current with { Samples = samples }, now);
            break;
        }
        case 0x1E when d.Length >= 4:    // Set Custom Force: sample count, sample period
            Write(d[0], Group.Custom, CurrentCustom(d[0]) with { Count = d[1], SamplePeriodMs = U16(d, 2) }, now);
            break;
        case 0x1A when d.Length >= 3:    // Effect Operation
        {
            if (d[0] == 0) break;
            var e = GetOrAdd(d[0]);
            if (d[1] == 2) foreach (var other in _effects.Values) other.Playing = false;   // solo
            if (d[1] is 1 or 2)
            {
                e.Playing = true;
                e.Loops = d[2];
                e.StartedTicks = now;
                Named(d[0], e, now);
            }
            else if (d[1] == 3) e.Playing = false;
            break;
        }
        case 0x1B:                       // Block Free
        {
            var freed = d[0];
            _effects.Remove(freed);
            foreach (var g in _lastUsed.Where(p => p.Value == freed).Select(p => p.Key).ToList()) _lastUsed.Remove(g);
            break;
        }
        case 0x1C:                       // Device Control
            switch (d[0])
            {
            case 1: _actuatorsEnabled = true; break;
            case 2: _actuatorsEnabled = false; break;
            case 3: foreach (var e in _effects.Values) e.Playing = false; break;
            case 4: _effects.Clear(); _lastUsed.Clear(); _orphans.Clear(); _paused = false; _actuatorsEnabled = true; break;
            case 5: _paused = true; break;
            case 6: _paused = false; break;
            }
            break;
        case 0x1D:                       // Device Gain
            _deviceGain = d[0];
            break;
        }
    }

    private Effect GetOrAdd(byte block)
    {
        if (!_effects.TryGetValue(block, out var e)) _effects[block] = e = new Effect();
        return e;
    }

    private CustomP CurrentCustom(byte block)
    {
        if (block != 0) return GetOrAdd(block).Custom;
        if (_orphans.TryGetValue(Group.Custom, out var o)) return (CustomP)o.Value;
        return _lastUsed.TryGetValue(Group.Custom, out var b) && _effects.TryGetValue(b, out var e)
            ? e.Custom : new CustomP(Array.Empty<sbyte>(), 0, 0);
    }

    private void Write(byte block, Group group, object value, long now)
    {
        if (block != 0)
        {
            GetOrAdd(block).Set(group, value);
            return;
        }
        // Block 0: apply to the effect of this kind used last, keep the undo.
        byte? target = _lastUsed.TryGetValue(group, out var b) && _effects.ContainsKey(b) ? b : null;
        object? previous = null;
        if (target is byte t)
        {
            var e = _effects[t];
            // A second write in the same burst keeps the value from before the first.
            previous = _orphans.TryGetValue(group, out var o) && o.Target == t && now - o.Ticks <= BindWindow
                ? o.Previous : e.Get(group);
            e.Set(group, value);
        }
        _orphans[group] = new Orphan(value, target, previous, now);
    }

    // Set Effect or Effect Operation Start named an effect: recent block-0
    // writes of a kind it takes belong to it.
    private void Named(byte block, Effect e, long now)
    {
        foreach (Group g in Enum.GetValues<Group>())
        {
            if (!Accepts(e.Kind, g)) continue;
            if (_orphans.TryGetValue(g, out var o))
            {
                if (now - o.Ticks <= BindWindow && o.Target != block)
                {
                    if (o.Target is byte t && _effects.TryGetValue(t, out var wrong) && o.Previous != null)
                        wrong.Set(g, o.Previous);   // undo the guess
                    e.Set(g, o.Value);
                }
                _orphans.Remove(g);
            }
            _lastUsed[g] = block;
        }
    }

    /// <summary>What the G25 should play now.</summary>
    public readonly record struct Output(
        double Force,               // slot 0, PID units (+-10000 nominal), before user gain and sign
        ConditionOut? Spring,       // slot 1
        ConditionOut? Damper,       // slot 2 (damper or inertia)
        ConditionOut? Friction,     // slot 3
        string Active);             // effect kinds playing, for the log

    /// <summary>A condition scaled by the effect and device gains, PID units.</summary>
    public readonly record struct ConditionOut(double Offset, double DeadBand,
        double NegativeCoefficient, double PositiveCoefficient, double Saturation);

    public Output Compute(long now)
    {
        if (!_actuatorsEnabled || _paused) return new Output(0, null, null, null, "");
        double total = 0;
        Effect? spring = null, damper = null, friction = null;
        var active = new SortedSet<string>();
        foreach (var e in _effects.Values)
        {
            if (!e.Playing) continue;
            var elapsedMs = (double)(now - e.StartedTicks) * 1000 / Stopwatch.Frequency - e.StartDelayMs;
            if (elapsedMs < 0) continue;
            if (e.DurationMs == 0) { e.Playing = false; continue; }
            var inCycle = elapsedMs;
            if (e.DurationMs != Infinite)
            {
                // Loops 255 = repeat forever; 0 counts as once.
                if (e.Loops != 255 && elapsedMs >= (double)e.DurationMs * Math.Max((byte)1, e.Loops))
                {
                    e.Playing = false;
                    continue;
                }
                inCycle = elapsedMs % e.DurationMs;
            }
            if (IsSynthesized(e.Kind))
            {
                total += Level(e, inCycle) * e.DirectionX * (e.Gain / 255.0);
                active.Add(e.Kind.ToString().ToLowerInvariant());
            }
            else if (e.Kind is >= Kind.Spring and <= Kind.Friction)
            {
                if (!e.Condition.Set || Math.Max(e.Condition.PositiveSaturation, e.Condition.NegativeSaturation) == 0) continue;
                active.Add(e.Kind.ToString().ToLowerInvariant());
                ref var best = ref spring;
                if (e.Kind == Kind.Friction) best = ref friction;
                else if (e.Kind != Kind.Spring) best = ref damper;   // damper and inertia share the damper slot
                if (best == null || Strength(e) > Strength(best)) best = e;
            }
        }
        var device = _deviceGain / 255.0;
        return new Output(total * device, Condition(spring), Condition(damper), Condition(friction), string.Join(' ', active));

        ConditionOut? Condition(Effect? e)
        {
            if (e == null) return null;
            var g = e.Gain / 255.0 * device;
            var c = e.Condition;
            return new ConditionOut(c.Offset, c.DeadBand, c.NegativeCoefficient * g, c.PositiveCoefficient * g,
                                    Math.Max(c.PositiveSaturation, c.NegativeSaturation) * g);
        }
    }

    private static double Strength(Effect e) =>
        Math.Max(Math.Abs((int)e.Condition.PositiveCoefficient), Math.Abs((int)e.Condition.NegativeCoefficient)) * (double)e.Gain;

    // Level of a synthesized effect at a point of its cycle, PID units, before gains.
    private static double Level(Effect e, double inCycleMs)
    {
        switch (e.Kind)
        {
        case Kind.Constant:
            return Envelope(e.Constant.Magnitude, e, inCycleMs);
        case Kind.Ramp:
        {
            double level = e.DurationMs == Infinite
                ? e.Ramp.Start
                : e.Ramp.Start + (e.Ramp.End - e.Ramp.Start) * Math.Min(inCycleMs, e.DurationMs) / e.DurationMs;
            return Envelope(level, e, inCycleMs);
        }
        case Kind.Custom:
        {
            var c = e.Custom;
            var count = Math.Min(c.Count > 0 ? c.Count : c.Samples.Length, c.Samples.Length);
            if (count == 0) return 0;
            var period = c.SamplePeriodMs > 0 ? c.SamplePeriodMs : e.SamplePeriodMs > 0 ? e.SamplePeriodMs : 1;
            var index = (int)((long)(inCycleMs / period) % count);
            return Envelope(c.Samples[index] * (double)Nominal / 127, e, inCycleMs);
        }
        default:   // periodic
        {
            var p = e.Periodic;
            var magnitude = Envelope(p.Magnitude, e, inCycleMs);
            if (p.PeriodMs == 0) return p.Offset;
            return p.Offset + magnitude * Wave(e.Kind, inCycleMs, p.PeriodMs, p.Phase);
        }
        }
    }

    // Same waveforms as g25ff.dll (effect_math.cpp, after new-lg4ff).
    // Phase: hundredths of a degree.
    public static double Wave(Kind kind, double elapsedMs, uint periodMs, ushort phase)
    {
        var turn = 2 * Math.PI;
        var angle = (turn * (elapsedMs % periodMs) / periodMs + turn * (phase % 36000) / 36000.0) % turn;
        return kind switch
        {
            Kind.Sine => Math.Sin(angle),
            Kind.Square => angle < Math.PI ? 1 : -1,
            Kind.Triangle => 2 * Math.Abs(angle / Math.PI - 1) - 1,
            Kind.SawtoothUp => angle / Math.PI - 1,
            Kind.SawtoothDown => 1 - angle / Math.PI,
            _ => 0,
        };
    }

    // Attack and fade, as g25ff.dll applies them: the magnitude moves from the
    // attack level to the effect's own over the attack time, and to the fade
    // level over the last fade time of a finite effect.
    private static double Envelope(double level, Effect e, double inCycleMs)
    {
        var env = e.Envelope;
        if (!env.Set || level == 0) return level;
        var sign = Math.Sign(level);
        var magnitude = Math.Abs(level);
        if (env.AttackMs > 0 && inCycleMs < env.AttackMs)
        {
            double start = Math.Min((int)env.AttackLevel, Nominal);
            return sign * (start + (magnitude - start) * inCycleMs / env.AttackMs);
        }
        if (e.DurationMs != Infinite && env.FadeMs > 0 && inCycleMs + env.FadeMs > e.DurationMs)
        {
            var into = inCycleMs + env.FadeMs - e.DurationMs;
            double end = Math.Min((int)env.FadeLevel, Nominal);
            return sign * (magnitude + (end - magnitude) * into / env.FadeMs);
        }
        return level;
    }

    private static ushort U16(ReadOnlySpan<byte> d, int at) => (ushort)(d[at] | d[at + 1] << 8);
    private static short S16(ReadOnlySpan<byte> d, int at) => (short)(d[at] | d[at + 1] << 8);
    private static uint U32(ReadOnlySpan<byte> d, int at) => (uint)(d[at] | d[at + 1] << 8 | d[at + 2] << 16 | d[at + 3] << 24);
}

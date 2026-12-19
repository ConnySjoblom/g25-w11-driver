// SPDX-License-Identifier: GPL-2.0-only
//
// docs/pid-ffb-wheel.md: a virtual HID PID wheel that games drive through
// Windows' own pid.dll. pid-probe (Phase 0) logs every force-feedback report
// and sends nothing to the G25; pid-wheel (Phase 1) also plays the effects on
// the G25 (PidForceFeedback).
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using HIDMaestro;
using SharpDX.DirectInput;

namespace G25VirtualG29;

static partial class Program
{
    // pid.codes test VID/PID (1209:0001 is reserved for private testing).
    const ushort PidWheelVendorId = 0x1209;
    const ushort PidWheelProductId = 0x0001;
    // One identity for pid-probe and pid-wheel, so game bindings carry over.
    const string PidWheelName = "G25 PID Wheel";

    static int PidProbe(string[] args) => RunPidWheel(args, drive: false);
    static int PidWheel(string[] args) => RunPidWheel(args, drive: true);

    static int RunPidWheel(string[] args, bool drive)
    {
        var command = drive ? "pid-wheel" : "pid-probe";
        if (!IsAdministrator())
            return Fail($"{command} must run as Administrator because HIDMaestro creates a virtual HID device.");

        string? logPath = null;
        var ffbGain = 1.0;
        var invertFfb = false;
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--log", StringComparison.OrdinalIgnoreCase)) logPath = RequireValue(args, ref i, "--log");
            else if (args[i].Equals("--ffb-gain", StringComparison.OrdinalIgnoreCase))
            {
                var value = RequireValue(args, ref i, "--ffb-gain");
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent) || percent is < 0 or > 200)
                    return Fail("--ffb-gain takes a percentage, 0..200.");
                ffbGain = percent / 100.0;
            }
            else if (args[i].Equals("--invert-ffb", StringComparison.OrdinalIgnoreCase)) invertFfb = true;
            else rest.Add(args[i]);
        }
        var options = ParseOptions(rest.ToArray());
        // pid-probe is a diagnostic: it always logs (Desktop by default).
        // pid-wheel writes a file only when asked with --log.
        if (!drive)
            logPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                $"g25-{command}-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        RegisterShutdownSignals(options);
        using var log = new ProbeLog(logPath);
        log.Line(logPath != null ? $"{PidWheelName}: log {logPath}" : $"{PidWheelName}: no log file (add --log <path> for one)");

        using var ctx = new HMContext();
        if (options.InstallDriver)
        {
            log.Line("Installing or refreshing the HIDMaestro driver (--install-driver)...");
            ctx.InstallDriver();
        }

        // A worker killed earlier (crash, hard stop) may have left its virtual
        // wheel behind; games would then see two.
        if (!options.KeepExisting) PurgeStaleVirtualWheels(PidWheelVendorId, PidWheelProductId);

        // Joystick top-level collection: pid.dll's effect enumerator crashes on
        // a Gamepad TLC (HIDMaestro AddPidFfbBlock). X is the wheel and Y the
        // clutch; Z/Rz accelerator/brake. Sticks, not loose axes: they sit in
        // a Physical collection, and only then does DirectInput mark X/Y as
        // force-feedback actuators (the axes listed in the PID Set Effect
        // report's Axes Enable). With loose AddAxis items pid-test found the
        // device FFB-capable but with no actuator.
        var descriptor = new HidDescriptorBuilder()
            .Joystick()
            .AddStick("Left", bits: 16)
            .AddStick("Right", bits: 16)
            .AddButtons(24)
            .AddHat()
            .AddPidFfbBlock();

        var profile = new HMProfileBuilder()
            .Id("g25-pid-wheel")
            .Name(PidWheelName)
            .Vendor("g25-w11-driver")
            .Vid(PidWheelVendorId)
            .Pid(PidWheelProductId)
            .ProductString(PidWheelName)
            .ManufacturerString("g25-w11-driver")
            .Type("wheel")
            .Connection("usb")
            .FromDescriptorBuilder(descriptor)
            .Build();

        // Untimestamped status lines (Plain) are parsed by the g25vg29 service.
        log.Plain($"Creating virtual wheel: {PidWheelName} ({PidWheelVendorId:X4}:{PidWheelProductId:X4})");
        using var wheel = ctx.CreateController(profile);
        ctx.FinalizeNames();
        SetUserOemName(options.UserSid, log);
        log.Line($"Virtual wheel created (backend {profile.Backend}).");

        // Declaration order is teardown order in reverse, and it matters:
        // on the way out the force must stop (ffb) before the G25 output lock
        // is released and before HidHide shows the wheel to games again.
        //
        // Hide the physical G25 so games bind the virtual wheel only. HidHide
        // only hides native-mode nodes, so switch a compatibility-mode wheel
        // first. This process is whitelisted and keeps using the wheel.
        if (options.HideLocalG25 && !G25Source.EnsureNativeMode(TimeSpan.FromSeconds(10)))
            log.Error("No G25 in native mode (046D:C299) to hide yet.");
        using var hidHide = options.HideLocalG25 ? HidHide.Cloak(Environment.ProcessPath ?? "") : null;

        // Serialise G25 output with g25tray / g25ff.dll / g25tool, as the G29 bridge does.
        using var writerLock = drive ? AcquireWriterLock() : null;
        using var ffb = drive ? new PidForceFeedback(log, options.WheelRangeDegrees, ffbGain, invertFfb) : null;
        // Tray "Maximum rotation" changes, applied live (SET_RANGE only).
        using var rangeWatcher = ffb != null && !string.IsNullOrEmpty(options.UserSid)
            ? TrayRangeWatcher.Start(options.UserSid!, options.WheelRangeDegrees, ffb.SetRange, Shutdown.Token)
            : null;

        var reports = new PidReportLogger(log, wheel, skipConstantForce: ffb != null);
        var handlerErrors = 0;
        wheel.OutputReceived += (_, packet) =>
        {
            try
            {
                // Log first: a failure in the force-feedback path must not hide the report.
                reports.Enqueue(packet);
                ffb?.Handle(packet);
            }
            catch (Exception ex)
            {
                if (Interlocked.Increment(ref handlerErrors) <= 5)
                    log.Error($"ERROR handling report 0x{packet.ReportId:X2}: {ex}");
            }
        };

        // Pool and state the driver serves to pid.dll's feature reads. The
        // driver allocates effect block indexes itself on Create New Effect.
        wheel.PublishPidPool(ramPoolSize: 0xFFFF, simultaneousEffectsMax: 40,
                             deviceManagedPool: false, sharedParameterBlocks: false);
        wheel.PublishPidState(effectBlockIndex: 0,
                              flags: PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower);

        log.Plain("Bridge is running (PID wheel" + (ffb != null ? ", force feedback to the G25)." : ", logging only)."));
        log.Line(ffb != null
            ? "Game force feedback is played on the G25."
            : "Nothing is sent to the G25 in this mode: the wheel will not move.");
        log.Line("Test: run 'g25-virtual-g29 pid-test' in a second terminal, or start the game. Ctrl+C stops.");

        G25Source? source = null;
        try { source = G25Source.Open(TimeSpan.FromSeconds(10)); log.Line($"Forwarding input from {source.Name}"); }
        catch (Exception ex)
        {
            // pid-wheel is useless without the wheel: exit so the service can
            // retry and report it, instead of idling with a dead virtual wheel.
            if (drive) { log.Error($"No G25 input: {ex.Message}"); return 1; }
            log.Line($"No G25 input ({ex.Message}); the virtual wheel stays centred.");
        }

        using (source)
        {
            if (source != null)
                return PumpG25(wheel, source, null, options, printEveryFrame: false, ffbCounter: ffb != null ? ffb.TakeReceivedDelta : null);

            var idle = new HMGamepadState
            {
                Axes = new Dictionary<HMAxis, float> { [HMAxis.X] = 0.5f, [HMAxis.Y] = 0f, [HMAxis.Z] = 0f, [HMAxis.Rz] = 0f },
                Hat = HMHat.None,
            };
            var deadline = options.DurationSeconds > 0 ? DateTime.UtcNow.AddSeconds(options.DurationSeconds) : DateTime.MaxValue;
            while (!Shutdown.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                wheel.SubmitState(in idle);
                Shutdown.Token.WaitHandle.WaitOne(20);
            }
            return 0;
        }
    }

    // DirectInput (and games' device lists) prefer the per-user OEMName over
    // the HKLM one HIDMaestro writes. Under the service this process is SYSTEM,
    // so also write the interactive user's hive; otherwise an old name (e.g.
    // "G25 PID Wheel (probe)" from a manual run) sticks for that user.
    static void SetUserOemName(string? userSid, ProbeLog log)
    {
        const string oem = @"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM";
        var subKey = $@"{oem}\VID_{PidWheelVendorId:X4}&PID_{PidWheelProductId:X4}";
        void Write(Microsoft.Win32.RegistryKey root, string path)
        {
            try
            {
                using var key = root.CreateSubKey(path);
                if (key?.GetValue("OEMName") as string == PidWheelName) return;
                key?.SetValue("OEMName", PidWheelName, Microsoft.Win32.RegistryValueKind.String);
            }
            catch (Exception ex) { log.Line($"Could not set the device name for a user ({ex.Message})."); }
        }
        Write(Microsoft.Win32.Registry.CurrentUser, subKey);
        if (!string.IsNullOrEmpty(userSid)) Write(Microsoft.Win32.Registry.Users, $@"{userSid}\{subKey}");
    }

    // Plays a constant force on the probe wheel through DirectInput, the way
    // Le Mans Ultimate does: one effect, magnitude updated at 400 Hz with
    // DIEP_TYPESPECIFICPARAMS | DIEP_NORESTART. Runs as a normal user.
    static int PidTest(string[] args)
    {
        var seconds = 5;
        int? push = null;
        var physical = false;
        string? effectName = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--effect")
            {
                effectName = i + 1 < args.Length ? args[i + 1].ToLowerInvariant() : "";
                if (effectName != "all" && !TestEffects.ContainsKey(effectName))
                {
                    Console.Error.WriteLine($"--effect needs one of: all, {string.Join(", ", TestEffects.Keys)}");
                    return 2;
                }
            }
            if (args[i] is "--seconds" && i + 1 < args.Length && int.TryParse(args[i + 1], out var n)) seconds = Math.Clamp(n, 1, 60);
            if (args[i] is "--push")
            {
                push = 3000;
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out var m)) push = Math.Clamp(m, -10000, 10000);
                if (!args.Contains("--seconds")) seconds = 2;
            }
            if (args[i] is "--g25") physical = true;
        }
        // --g25: the real wheel (046D:C299) through g25ff.dll, as a reference
        // for which way a given force turns it.
        var (vid, pid) = physical ? ((ushort)0x046D, (ushort)0xC299) : (PidWheelVendorId, PidWheelProductId);

        using var di = new DirectInput();
        var device = di.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.ForceFeedback)
            .FirstOrDefault(d => ProductMatches(d.ProductGuid, vid, pid));
        if (device == null)
        {
            Console.Error.WriteLine($"No force-feedback DirectInput device {vid:X4}:{pid:X4} found." +
                                    (physical ? " Stop the bridge first so the G25 is not hidden." : " Is 'pid-probe' or 'pid-wheel' running?"));
            foreach (var d in di.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AllDevices))
                Console.Error.WriteLine($"  seen: {d.InstanceName} ({d.ProductGuid})");
            return 1;
        }
        Console.WriteLine($"Device: {device.InstanceName} ({device.ProductGuid})");

        var window = CreateHiddenWindow();
        try
        {
            using var joystick = new Joystick(di, device.InstanceGuid);
            joystick.SetCooperativeLevel(window, CooperativeLevel.Exclusive | CooperativeLevel.Background);
            joystick.Acquire();

            Console.WriteLine($"Capabilities: flags={joystick.Capabilities.Flags} axes={joystick.Capabilities.AxeCount} " +
                              $"buttons={joystick.Capabilities.ButtonCount} povs={joystick.Capabilities.PovCount}");
            foreach (var o in joystick.GetObjects())
                Console.WriteLine($"  object {o.Name,-14} offset={o.Offset,-4} type={o.ObjectId.Flags} " +
                                  $"usage={o.UsagePage:X2}/{o.Usage:X2} aspect={o.Aspect}");
            // GetObjects(ForceFeedbackActuator) comes back empty although the
            // objects carry the flag, so filter here. Prefer X, the wheel.
            var actuators = joystick.GetObjects()
                .Where(o => o.ObjectId.Flags.HasFlag(DeviceObjectTypeFlags.ForceFeedbackActuator))
                .OrderBy(o => o.Usage == 0x30 ? 0 : 1)
                .ToList();
            Console.WriteLine($"Force-feedback actuators: {string.Join(", ", actuators.Select(a => $"{a.Name}@{a.Offset}"))}");
            if (!actuators.Any(a => a.Usage == 0x30)) return Fail("The X axis (the wheel) is not a force-feedback actuator.");

            var effects = joystick.GetEffects();
            Console.WriteLine($"Effects: {string.Join(", ", effects.Select(e => e.Name))}");

            if (effectName != null)
            {
                var names = effectName == "all" ? TestEffects.Keys.ToList() : new List<string> { effectName };
                var each = args.Contains("--seconds") ? seconds : effectName == "all" ? 4 : 8;
                foreach (var name in names)
                {
                    var (guid, hint, build) = TestEffects[name];
                    var p = build(each);
                    p.Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets;
                    p.Gain = 10000;
                    p.SamplePeriod = 0;
                    p.TriggerButton = -1;
                    p.SetAxes(new[] { (int)JoystickOffset.X }, new[] { 1 });
                    Console.WriteLine($"{name}: {hint} ({each} s)");
                    using var test = new Effect(joystick, guid, p);
                    test.Start(1);
                    Thread.Sleep(each * 1000);
                    test.Stop();
                    Thread.Sleep(500);
                }
                joystick.Unacquire();
                Console.WriteLine("Done. The pid-wheel log lists what was playing each second.");
                return 0;
            }

            var parameters = new EffectParameters
            {
                Flags = EffectFlags.Cartesian | EffectFlags.ObjectOffsets,
                Duration = -1,                 // INFINITE
                Gain = 10000,
                SamplePeriod = 0,
                StartDelay = 0,
                TriggerButton = -1,            // DIEB_NOTRIGGER
                TriggerRepeatInterval = 0,
                Envelope = null,
                Parameters = new ConstantForce { Magnitude = 0 },
            };
            // Axes are named by offset in the device's *data format* (SharpDX's
            // Joystick sets c_dfDIJoystick2, where X is 0), not by the native
            // offsets GetObjects lists (there X is 4, which the data format
            // reads as Y). LMU names X this way too.
            parameters.SetAxes(new[] { (int)JoystickOffset.X }, new[] { -1 });

            using var effect = new Effect(joystick, EffectGuid.ConstantForce, parameters);
            effect.Start(1);
            Console.WriteLine(push is int p0
                ? $"Effect created and started. Holding magnitude {p0} (direction -1, like LMU) for {seconds} s: note which way the wheel turns."
                : $"Effect created and started. Streaming a 0.5 Hz sine at 400 Hz for {seconds} s...");

            var sw = Stopwatch.StartNew();
            var updates = 0;
            var next = 0.0;
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                var t = sw.Elapsed.TotalSeconds;
                ((ConstantForce)parameters.Parameters).Magnitude = push ?? (int)Math.Round(5000 * Math.Sin(2 * Math.PI * 0.5 * t));
                effect.SetParameters(parameters, EffectParameterFlags.TypeSpecificParameters | EffectParameterFlags.NoRestart);
                updates++;
                next += 2.5;                   // ms
                var wait = next - sw.Elapsed.TotalMilliseconds;
                if (wait > 1) Thread.Sleep((int)wait);
            }
            effect.Stop();
            joystick.Unacquire();
            Console.WriteLine($"Done: {updates} updates. Check the pid-probe log for what arrived.");
            return 0;
        }
        catch (SharpDX.SharpDXException ex)
        {
            Console.Error.WriteLine($"DirectInput failed: 0x{ex.HResult:X8} {ex.Descriptor.ApiCode} {ex.Message}");
            return 1;
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    // pid-test --effect: one DirectInput effect of each kind, with what to feel.
    // Durations in microseconds; -1 is INFINITE.
    static readonly Dictionary<string, (Guid Guid, string Hint, Func<int, EffectParameters> Build)> TestEffects = new()
    {
        ["spring"] = (EffectGuid.Spring, "turn the wheel by hand: it pulls back to the centre", _ => ConditionEffect(7000)),
        ["damper"] = (EffectGuid.Damper, "turn the wheel quickly: it resists more the faster you turn", _ => ConditionEffect(10000)),
        ["friction"] = (EffectGuid.Friction, "turn the wheel: an even drag at any speed", _ => ConditionEffect(8000)),
        ["inertia"] = (EffectGuid.Inertia, "turn the wheel quickly (the G25 plays inertia as a damper)", _ => ConditionEffect(10000)),
        ["sine"] = (EffectGuid.Sine, "hands off: the wheel rocks left and right twice a second", _ => PeriodicEffect(3000, 500_000)),
        ["square"] = (EffectGuid.Square, "hands off: hard left/right knocks once a second", _ => PeriodicEffect(2500, 1_000_000)),
        ["triangle"] = (EffectGuid.Triangle, "hands off: a smooth back-and-forth once a second", _ => PeriodicEffect(3000, 1_000_000)),
        ["sawup"] = (EffectGuid.SawtoothUp, "hands off: a slow push one way, then a snap back", _ => PeriodicEffect(3000, 1_000_000)),
        ["sawdown"] = (EffectGuid.SawtoothDown, "hands off: a snap one way, then a slow push back", _ => PeriodicEffect(3000, 1_000_000)),
        ["ramp"] = (EffectGuid.RampForce, "hands off: the push builds from one side to the other", s => new EffectParameters
        {
            Duration = s * 1_000_000, Parameters = new RampForce { Start = -4000, End = 4000 },
        }),
        ["envelope"] = (EffectGuid.ConstantForce, "hands off: a push that fades in over 2 s and out over the last 2 s", s => new EffectParameters
        {
            Duration = s * 1_000_000, Parameters = new ConstantForce { Magnitude = 4000 },
            Envelope = new Envelope { AttackLevel = 0, AttackTime = 2_000_000, FadeLevel = 0, FadeTime = 2_000_000 },
        }),
    };

    static EffectParameters ConditionEffect(int coefficient) => new()
    {
        Duration = -1,
        Parameters = new ConditionSet
        {
            Conditions = new[]
            {
                new Condition
                {
                    Offset = 0, DeadBand = 0,
                    PositiveCoefficient = coefficient, NegativeCoefficient = coefficient,
                    PositiveSaturation = 10000, NegativeSaturation = 10000,
                },
            },
        },
    };

    static EffectParameters PeriodicEffect(int magnitude, int periodMicroseconds) => new()
    {
        Duration = -1,
        Parameters = new PeriodicForce { Magnitude = magnitude, Offset = 0, Phase = 0, Period = periodMicroseconds },
    };

    // A DirectInput product GUID starts with PID << 16 | VID.
    static bool ProductMatches(Guid product, ushort vid, ushort pid)
    {
        var data1 = BitConverter.ToUInt32(product.ToByteArray(), 0);
        return data1 == ((uint)pid << 16 | vid);
    }

    // The console window may belong to another process (Windows Terminal), which
    // makes exclusive Acquire fail, so use a hidden window of our own.
    static IntPtr CreateHiddenWindow()
    {
        var hwnd = CreateWindowExW(0, "STATIC", "g25-pid-test", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
        return hwnd;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    static extern bool DestroyWindow(IntPtr hwnd);
}

/// <summary>Timestamped lines to the console and a log file.</summary>
sealed class ProbeLog : IDisposable
{
    private readonly StreamWriter? _file;   // null: console only
    private readonly object _gate = new();

    public ProbeLog(string? path)
    {
        if (path != null)
            _file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false)) { AutoFlush = true };
    }

    /// <summary>Console without a timestamp (for the service to parse); the file keeps one.</summary>
    public void Plain(string message)
    {
        lock (_gate)
        {
            Console.WriteLine(message);
            _file?.WriteLine($"{DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {message}");
        }
    }

    /// <summary>To stderr (the service records it as the last error) and the file.</summary>
    public void Error(string message)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        lock (_gate)
        {
            Console.Error.WriteLine(message);
            _file?.WriteLine($"{stamp} {message}");
        }
    }

    public void Line(string message)
    {
        var line = $"{DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {message}";
        lock (_gate)
        {
            Console.WriteLine(line);
            _file?.WriteLine(line);
        }
    }

    public void Dispose() => _file?.Dispose();
}

/// <summary>
/// Decodes the PID reports pid.dll sends (report layout from HIDMaestro's
/// MinimumViablePidFfbBlock; Data excludes the report ID). The driver callback
/// only enqueues; a logger thread decodes and writes. Every report kind is
/// logged in full for its first lines each second, then summarised.
/// </summary>
sealed class PidReportLogger
{
    private const int FullLinesPerSecond = 5;

    private readonly ProbeLog _log;
    private readonly HMController _wheel;
    private readonly BlockingCollection<(HMOutputPacket Packet, long Ticks)> _queue = new(new ConcurrentQueue<(HMOutputPacket, long)>(), 100_000);
    private readonly Dictionary<string, Window> _windows = new();
    private long _windowStart = Stopwatch.GetTimestamp();

    private sealed class Window
    {
        public int Count;
        public int MinMagnitude = int.MaxValue;
        public int MaxMagnitude = int.MinValue;
        public string Last = "";
    }

    private readonly bool _skipConstantForce;

    /// <param name="skipConstantForce">Leave out Set Constant Force (pid-wheel
    /// logs its own per-second force stats instead).</param>
    public PidReportLogger(ProbeLog log, HMController wheel, bool skipConstantForce = false)
    {
        _log = log;
        _wheel = wheel;
        _skipConstantForce = skipConstantForce;
        new Thread(Run) { IsBackground = true, Name = "PID report logger" }.Start();
    }

    public void Enqueue(HMOutputPacket packet)
    {
        if (_skipConstantForce && packet.Source == HMOutputSource.HidOutput && packet.ReportId == 0x15) return;
        // Copy: the packet's memory may be reused after the callback returns.
        var copy = new HMOutputPacket(packet.Source, packet.ReportId, packet.Data.ToArray(), packet.SeqNo);
        if (!_queue.TryAdd((copy, Stopwatch.GetTimestamp())))
            _log.Line("WARNING: PID report queue full, dropping");
    }

    private void Run()
    {
        while (true)
        {
            try
            {
                if (_queue.TryTake(out var item, 200)) Handle(item.Packet);
                if (Stopwatch.GetElapsedTime(_windowStart) >= TimeSpan.FromSeconds(1)) Flush();
            }
            catch (ObjectDisposedException)
            {
                return;   // the wheel or the log went away at shutdown
            }
            catch (Exception ex)
            {
                // Logging must never take the worker down.
                try { Console.Error.WriteLine($"PID report logger: {ex.Message}"); } catch { }
            }
        }
    }

    private void Handle(HMOutputPacket packet)
    {
        var (name, detail, magnitude) = Decode(packet);
        if (!_windows.TryGetValue(name, out var window)) _windows[name] = window = new Window();
        window.Count++;
        if (magnitude is int m)
        {
            window.MinMagnitude = Math.Min(window.MinMagnitude, m);
            window.MaxMagnitude = Math.Max(window.MaxMagnitude, m);
        }
        var line = $"{packet.Source} 0x{packet.ReportId:X2} {name}: {detail} [{Convert.ToHexString(packet.Data.Span)}]";
        window.Last = line;
        if (window.Count <= FullLinesPerSecond) _log.Line(line);

        // pid.dll reads the Block Load report right after Create New Effect;
        // show which effect block the driver handed out.
        if (packet.Source == HMOutputSource.HidFeature && packet.ReportId == 0x11)
        {
            var load = _wheel.GetCurrentPidBlockLoad();
            _log.Line($"  -> Block Load: effect block {load.EffectBlockIndex}, {load.LoadStatus}, RAM free {load.RAMPoolAvailable}");
        }
    }

    private void Flush()
    {
        var elapsed = Stopwatch.GetElapsedTime(_windowStart);
        _windowStart = Stopwatch.GetTimestamp();
        foreach (var (name, window) in _windows)
        {
            if (window.Count > FullLinesPerSecond)
            {
                var range = window.MinMagnitude <= window.MaxMagnitude
                    ? $" magnitude {window.MinMagnitude}..{window.MaxMagnitude}" : "";
                _log.Line($"  summary {elapsed.TotalMilliseconds:0}ms {name}: {window.Count} reports{range}; last {window.Last}");
            }
        }
        _windows.Clear();
    }

    private static readonly string[] EffectTypes =
        { "?", "constant", "ramp", "square", "sine", "triangle", "sawtooth up", "sawtooth down",
          "spring", "damper", "inertia", "friction", "custom" };

    private static string EffectType(byte value) => value < EffectTypes.Length ? EffectTypes[value] : $"type {value}";

    private static (string Name, string Detail, int? Magnitude) Decode(HMOutputPacket packet)
    {
        // An array, not a span: the local functions below capture it.
        var d = packet.Data.ToArray();
        short S16(int at) => d.Length >= at + 2 ? (short)(d[at] | d[at + 1] << 8) : (short)0;
        ushort U16(int at) => d.Length >= at + 2 ? (ushort)(d[at] | d[at + 1] << 8) : (ushort)0;
        byte U8(int at) => d.Length > at ? d[at] : (byte)0;

        if (packet.Source == HMOutputSource.HidFeature && packet.ReportId == 0x11)
            return ("Create New Effect", $"{EffectType(U8(0))}, byte count {U16(1) & 0x3FF}", null);
        if (packet.Source == HMOutputSource.HidFeatureRead)
            return ($"Feature read", $"report 0x{packet.ReportId:X2}", null);
        if (packet.Source != HMOutputSource.HidOutput)
            return ($"{packet.Source}", $"report 0x{packet.ReportId:X2}", null);

        switch (packet.ReportId)
        {
        case 0x11:
            // EBI, type, duration, trigger repeat, sample period, start delay (ms),
            // gain, trigger button, axes/direction enable bits, direction X, Y.
            return ("Set Effect",
                $"block {U8(0)} {EffectType(U8(1))} duration {U16(2)} start delay {U16(8)} gain {U8(10)} " +
                $"trigger {U8(11)} enable 0x{U8(12):X2} direction {U16(13)},{U16(15)}", null);
        case 0x12:
            return ("Set Envelope", $"block {U8(0)} attack {U16(1)} fade {U16(3)}", null);
        case 0x13:
            return ("Set Condition", $"block {U8(0)} axis {U8(1) & 0x0F} centre {S16(2)} +coef {S16(4)} -coef {S16(6)} " +
                                     $"+sat {U16(8)} -sat {U16(10)} deadband {U16(12)}", null);
        case 0x14:
            return ("Set Periodic", $"block {U8(0)} magnitude {U16(1)} offset {S16(3)} phase {U16(5)}", U16(1));
        case 0x15:
            return ("Set Constant Force", $"block {U8(0)} magnitude {S16(1)}", S16(1));
        case 0x16:
            return ("Set Ramp Force", $"block {U8(0)} start {S16(1)} end {S16(3)}", null);
        case 0x1A:
            var op = U8(1) switch { 1 => "start", 2 => "start solo", 3 => "stop", var x => $"op {x}" };
            return ("Effect Operation", $"block {U8(0)} {op} loops {U8(2)}", null);
        case 0x1B:
            return ("Block Free", $"block {U8(0)}", null);
        case 0x1C:
            var control = U8(0) switch
            {
                1 => "enable actuators", 2 => "disable actuators", 3 => "stop all effects",
                4 => "reset", 5 => "pause", 6 => "continue", var x => $"control {x}",
            };
            return ("Device Control", control, null);
        case 0x1D:
            return ("Device Gain", $"{U8(0)}/255", null);
        default:
            return ($"Output 0x{packet.ReportId:X2}", $"{d.Length} bytes", null);
        }
    }
}

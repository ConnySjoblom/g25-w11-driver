// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace G25VirtualG29Service;

/// <summary>
/// Supervises the Virtual G29 bridge worker process: starts it, restarts it with
/// backoff if it crashes, stops it cleanly when the service stops, and turns its
/// stdout into a <see cref="BridgeStatus"/>.
/// </summary>
sealed partial class BridgeWorker(
    BridgeStatus status, ILogger<BridgeWorker> log, IHostApplicationLifetime lifetime) : BackgroundService
{
    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    // Exit code the worker uses for "the physical G25 was working, then went
    // away for good". Restarting would just loop, so we stop the service.
    private const int ExitWheelGone = 3;
    private const int MaxRestartsBeforeGivingUp = 4;

    private volatile bool _wheelGone;

    // A worker that ran this long counts as a working session: its exit starts
    // the failure count (and backoff) from scratch.
    private static readonly TimeSpan HealthyRun = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "g25-virtual-g29.exe");
        if (!File.Exists(exe))
        {
            status.Update(s => { s.State = "faulted"; s.LastError = "bridge worker exe not found"; });
            log.LogError("bridge worker not found at {Exe}", exe);
            return;
        }

        DataDirectory.Secure(log);

        var stopEventName = $@"Local\g25vg29-stop-{Environment.ProcessId}";
        using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, stopEventName);

        var failures = 0;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                stopEvent.Reset();
                _wheelGone = false;
                status.Update(s => { s.State = failures == 0 ? "starting" : "restarting"; s.LastError = null; });

                // Re-read on every (re)start so a config / tray change is picked up.
                var cfg = Config.Load();
                var tray = TrayRotation();
                var wheelRange = tray.Degrees ?? cfg.WheelRangeDegrees;
                // The tray's "VirtualWheel" choice wins over config.json's Mode.
                var mode = (tray.Mode ?? cfg.Mode).Equals("pid", StringComparison.OrdinalIgnoreCase) ? "pid" : "g29";
                status.Update(s => s.Mode = mode);
                var args = (mode == "pid"
                    ? BuildPidArgs(cfg, wheelRange, stopEventName, tray.Sid)
                    : BuildArgs(cfg, wheelRange, stopEventName, tray.Sid)).ToList();
                log.LogInformation("starting bridge: {Args}", string.Join(' ', args));

                var startInfo = new ProcessStartInfo(exe)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory,
                };
                // ArgumentList quotes each value itself (paths, profile names).
                foreach (var arg in args) startInfo.ArgumentList.Add(arg);

                using var proc = new Process { StartInfo = startInfo };
                proc.OutputDataReceived += (_, e) => OnLine(e.Data);
                proc.ErrorDataReceived += (_, e) => OnLine(e.Data, isError: true);

                try { proc.Start(); }
                catch (Exception ex)
                {
                    status.Update(s => { s.State = "faulted"; s.LastError = ex.Message; });
                    log.LogError(ex, "could not start bridge");
                    return;
                }
                var started = DateTime.UtcNow;
                _cleanupPending = true;
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                try { await proc.WaitForExitAsync(stopping); }
                catch (OperationCanceledException) { /* service is stopping */ }

                if (stopping.IsCancellationRequested)
                {
                    status.Update(s => s.State = "stopping");
                    try { stopEvent.Set(); } catch { }
                    if (!proc.WaitForExit(10_000))
                    {
                        log.LogWarning("bridge did not stop in 10s; killing");
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        try { proc.WaitForExit(5_000); } catch { }
                    }
                    return;   // finally: revert HidHide, stop the wheel
                }

                var code = proc.ExitCode;
                if (DateTime.UtcNow - started >= HealthyRun) failures = 0;
                failures++;

                // Whatever state the worker died in, the wheel must not keep a
                // force or stay hidden while we wait to restart it.
                CleanUpAfterWorker(exe);

                if (code == ExitWheelGone || _wheelGone || failures > MaxRestartsBeforeGivingUp)
                {
                    var why = code == ExitWheelGone || _wheelGone
                        ? "physical G25 disconnected"
                        : $"bridge failed {failures} times in a row";
                    log.LogWarning("stopping the service: {Why}", why);
                    status.Update(s =>
                    {
                        s.State = "stopped";
                        s.LastError = why;
                        s.VirtualDevice = null;
                        s.FfbActive = false;
                    });
                    lifetime.StopApplication();   // SCM -> Stopped; tray shows the mode off
                    return;
                }

                status.Update(s =>
                {
                    s.State = "restarting";
                    s.Restarts++;
                    s.LastError ??= $"bridge exited with code {code}";
                    s.VirtualDevice = null;
                    s.FfbActive = false;
                });
                log.LogWarning("bridge exited ({Code}); restart {N}", code, failures);

                var wait = Backoff[Math.Min(failures - 1, Backoff.Length - 1)];
                try { await Task.Delay(wait, stopping); } catch (OperationCanceledException) { }
            }
        }
        finally
        {
            // Every way out (stop during a run, during the restart backoff, or
            // giving up) leaves the G25 visible and without force. Both steps
            // are no-ops when the worker already cleaned up after itself.
            if (stopping.IsCancellationRequested || _cleanupPending)
                CleanUpAfterWorker(exe);
            status.Update(s => { if (s.State != "stopped") s.State = "stopped"; s.VirtualDevice = null; s.FfbActive = false; });
        }
    }

    private bool _cleanupPending = true;

    // Revert a cloak the worker may have left, then zero the wheel's force:
    // after a kill or a crash nothing else sends StopAll.
    private void CleanUpAfterWorker(string exe)
    {
        RunHelper(exe, "hidhide-revert");
        RunHelper(exe, "stop-wheel");
        _cleanupPending = false;
    }

    private static IEnumerable<string> BuildArgs(Config cfg, int wheelRange, string stopEventName, string? userSid)
    {
        yield return "bridge";
        yield return "--profile";
        yield return cfg.Profile;
        yield return "--wheel-range";
        yield return wheelRange.ToString(CultureInfo.InvariantCulture);
        yield return "--stop-event";
        yield return stopEventName;
        // Orphan guard: the worker stops if this service process dies.
        yield return "--parent-pid";
        yield return Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(userSid))
        {
            yield return "--user-sid";
            yield return userSid;
        }
        if (cfg.InstallDriver) yield return "--install-driver";
        if (cfg.InvertBrake) yield return "--invert-brake";
        if (cfg.InvertClutch) yield return "--invert-clutch";
        if (cfg.InvertAccelerator) yield return "--invert-accelerator";
        if (cfg.FfbTranslate) yield return "--ffb-translate";
        if (!cfg.HideLocalG25) yield return "--no-hide-g25";
        if (!cfg.ForwardButtons) yield return "--no-buttons";
        if (!cfg.ForwardHat) yield return "--no-hat";
    }

    // pid-wheel: a virtual HID PID wheel that local games (including ones with
    // Easy Anti-Cheat) drive through Windows' own pid.dll (docs/pid-ffb-wheel.md).
    private static IEnumerable<string> BuildPidArgs(Config cfg, int wheelRange, string stopEventName, string? userSid)
    {
        yield return "pid-wheel";
        yield return "--wheel-range";
        yield return wheelRange.ToString(CultureInfo.InvariantCulture);
        yield return "--stop-event";
        yield return stopEventName;
        // Orphan guard: the worker stops if this service process dies.
        yield return "--parent-pid";
        yield return Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(userSid))
        {
            yield return "--user-sid";
            yield return userSid;
        }
        if (cfg.Log)
        {
            yield return "--log";
            yield return PidLogPath();
        }
        if (cfg.FfbGainPercent != 100)
        {
            yield return "--ffb-gain";
            yield return Math.Clamp(cfg.FfbGainPercent, 0, 200).ToString(CultureInfo.InvariantCulture);
        }
        if (cfg.InvertFfb) yield return "--invert-ffb";
        if (cfg.InstallDriver) yield return "--install-driver";
        if (cfg.InvertBrake) yield return "--invert-brake";
        if (cfg.InvertClutch) yield return "--invert-clutch";
        if (cfg.InvertAccelerator) yield return "--invert-accelerator";
        if (!cfg.HideLocalG25) yield return "--no-hide-g25";
        if (!cfg.ForwardButtons) yield return "--no-buttons";
        if (!cfg.ForwardHat) yield return "--no-hat";
    }

    // %ProgramData%\g25vg29\pid-wheel.log, rewritten on every start.
    private static string PidLogPath()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "g25vg29");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "pid-wheel.log");
    }

    private readonly record struct TrayInfo(string? Sid, int? Degrees, string? Mode = null);

    // The tray writes the user's chosen wheel range to HKCU\Software\g25-driver
    // \Rotation. The service runs as SYSTEM, so read it from HKEY_USERS. Returns
    // the interactive user's SID (so the worker can watch the key for live
    // changes) and the current range, either of which may be absent.
    //
    // The SID is still reported when the key does not exist yet: the tray only
    // creates it once the user picks a rotation from the menu, and without a SID
    // the worker would run with no watcher at all - no live rotation for the
    // whole session on a fresh install. The worker's watcher retries OpenSubKey
    // until the key appears.
    private TrayInfo TrayRotation()
    {
        if (!OperatingSystem.IsWindows()) return default;
        string? candidateSid = null;
        try
        {
            using var users = Microsoft.Win32.RegistryKey.OpenBaseKey(
                Microsoft.Win32.RegistryHive.Users, Microsoft.Win32.RegistryView.Default);
            // The user at the console first: with several profiles loaded (fast
            // user switching, runas, service accounts) the first hive found is
            // not necessarily the person using the wheel.
            var names = users.GetSubKeyNames().ToList();
            if (ConsoleUser.Sid() is { } consoleSid && names.Remove(consoleSid))
                names.Insert(0, consoleSid);
            foreach (var sid in names)
            {
                if (sid.StartsWith(".DEFAULT", StringComparison.OrdinalIgnoreCase) ||
                    sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) ||
                    sid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20")
                    continue;
                // S-1-5-21-* is a real local/domain account, so this skips the
                // service and well-known SIDs whose hives are also loaded.
                if (candidateSid == null && sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase))
                    candidateSid = sid;
                try
                {
                    using var key = users.OpenSubKey($@"{sid}\Software\g25-driver");
                    if (key == null) continue;
                    var deg = key.GetValue("Rotation") is int r && r is 180 or 360 or 540 or 900 ? r : (int?)null;
                    if (deg is int d) log.LogInformation("using tray wheel range {Deg} deg (user {Sid})", d, sid);
                    var mode = key.GetValue("VirtualWheel") as string;
                    if (mode != null) log.LogInformation("tray virtual wheel mode {Mode}", mode);
                    return new TrayInfo(sid, deg, mode);
                }
                catch { /* not this hive */ }
            }
        }
        catch (Exception ex) { log.LogDebug(ex, "could not read tray rotation"); }
        if (candidateSid != null)
            log.LogInformation("no tray rotation set yet; watching user {Sid} for one", candidateSid);
        return new TrayInfo(candidateSid, null);
    }

    // Short worker helper commands (hidhide-revert, stop-wheel). Each is a
    // no-op when there is nothing to do.
    private void RunHelper(string exe, string command)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            });
            if (p != null && !p.WaitForExit(20_000))
            {
                log.LogWarning("{Command} did not finish in 20 s", command);
                try { p.Kill(); } catch { }
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "{Command} failed", command);
        }
    }

    private void OnLine(string? line, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (isError) log.LogWarning("bridge: {Line}", line);
        else log.LogDebug("bridge: {Line}", line);

        if (line.StartsWith("Bridge is running", StringComparison.Ordinal))
            status.Update(s => { s.State = "running"; s.LastError = null; });
        else if (line.StartsWith("WHEEL: lost", StringComparison.Ordinal))
            status.Update(s => { s.State = "wheel-lost"; s.LastError = "physical G25 not responding"; });
        else if (line.StartsWith("WHEEL: reconnected", StringComparison.Ordinal))
            status.Update(s => { s.State = "running"; s.LastError = null; });
        else if (line.StartsWith("WHEEL: gone", StringComparison.Ordinal))
            _wheelGone = true;
        else if (TelemetryLine().Match(line) is { Success: true } m)
            status.Update(s =>
            {
                s.Wheel = double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
                s.FfbActive = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) > 0;
            });
        else if (line.StartsWith("Creating virtual wheel:", StringComparison.Ordinal))
            status.Update(s => s.VirtualDevice = line["Creating virtual wheel:".Length..].Trim());
        // The worker writes problems to stderr (PID mode logs everything else
        // to stdout); keep the latest as the status error.
        else if (isError && !line.Contains("reconnected", StringComparison.OrdinalIgnoreCase))
            status.Update(s => s.LastError = line);
    }

    [GeneratedRegex(@"wheel=([0-9.,]+).*ffbHz=(\d+)")]
    private static partial Regex TelemetryLine();

    private sealed record Config
    {
        public string Profile { get; init; } = "logitech-g29-usbip";
        // "g29" (virtual G29, GeForce NOW) or "pid" (virtual PID wheel, local games).
        public string Mode { get; init; } = "g29";
        public int FfbGainPercent { get; init; } = 100;
        public bool InvertFfb { get; init; }
        // Write %ProgramData%\g25vg29\pid-wheel.log (PID mode). Off by default.
        public bool Log { get; init; }
        public int WheelRangeDegrees { get; init; } = 900;
        public bool InstallDriver { get; init; }
        public bool InvertBrake { get; init; }
        public bool InvertClutch { get; init; }
        public bool InvertAccelerator { get; init; }
        public bool FfbTranslate { get; init; }
        public bool HideLocalG25 { get; init; } = true;
        public bool ForwardButtons { get; init; } = true;
        public bool ForwardHat { get; init; } = true;

        public static Config Load()
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "g25vg29", "config.json");
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<Config>(File.ReadAllText(path),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new Config();
            }
            catch { /* fall back to defaults */ }
            return new Config();
        }
    }
}

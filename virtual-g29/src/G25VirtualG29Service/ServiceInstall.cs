// SPDX-License-Identifier: GPL-2.0-only
using System.Diagnostics;

namespace G25VirtualG29Service;

/// <summary>
/// Registers / removes the service via sc.exe. Runs elevated (the bridge
/// installer, or an admin shell).
/// </summary>
static class ServiceInstall
{
    public const string ServiceName = "g25vg29";
    public const string DisplayName = "G25 Virtual G29";

    // Grant the interactive user group (IU) START, STOP and QUERY_STATUS on top
    // of the default descriptor so the unprivileged tray can drive the service.
    //  RP = SERVICE_START, WP = SERVICE_STOP, LC = SERVICE_QUERY_STATUS,
    //  CC = SERVICE_QUERY_CONFIG, SW = SERVICE_ENUMERATE_DEPENDENTS,
    //  LO = SERVICE_INTERROGATE, CR = SERVICE_USER_DEFINED_CONTROL,
    //  RC = READ_CONTROL.
    private const string Sddl =
        "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)" +
        "(A;;CCLCSWRPWPLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";

    public static int Install()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("ProcessPath");
        var binPath = $"binPath= \"\\\"{exe}\\\" run\"";
        int rc = 0;
        // 1072 = marked for deletion: an uninstall moments ago, with a handle
        // (services.msc, the tray) still open. Wait for SCM to finish removing it.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            rc = Sc($"create {ServiceName} {binPath} start= demand DisplayName= \"{DisplayName}\"", quiet: true);
            if (rc != 1072) break;
            Thread.Sleep(1000);
        }
        if (rc == 1073) rc = Sc($"config {ServiceName} {binPath} start= demand");   // already exists: keep its path current
        if (rc != 0) return Fail("create", rc);
        Sc($"description {ServiceName} \"Supervises the Virtual G29 wheel bridge. On-demand; started by G25 Control.\"");
        Sc($"failure {ServiceName} reset= 300 actions= restart/5000/restart/15000/\"\"/0");
        rc = Sc($"sdset {ServiceName} \"{Sddl}\"");
        if (rc != 0) return Fail("sdset", rc);
        Console.WriteLine($"{ServiceName} installed (start on demand, tray-controllable).");
        return 0;
    }

    public static int Uninstall()
    {
        Sc($"stop {ServiceName}", quiet: true);                      // ok if already stopped / absent
        // Let it finish stopping (the bridge reverts HidHide and stops the
        // wheel on the way out) before the files go away.
        WaitFor(() => !QueryOutput().Contains("STOP_PENDING", StringComparison.Ordinal) &&
                      !QueryOutput().Contains("RUNNING", StringComparison.Ordinal), TimeSpan.FromSeconds(30));
        var rc = Sc($"delete {ServiceName}");
        if (rc != 0 && rc != 1060 && rc != 1072) return Fail("delete", rc);   // 1060 = not installed, 1072 = already marked
        // Deletion completes once the last handle closes; a reinstall before
        // then fails with 1072. Wait for it (a handle held elsewhere may keep
        // it pending; the installer's create then waits too).
        if (!WaitFor(() => Sc($"query {ServiceName}", quiet: true) == 1060, TimeSpan.FromSeconds(15)))
            Console.WriteLine($"{ServiceName} is marked for deletion; it goes once every tool viewing it is closed.");
        else
            Console.WriteLine($"{ServiceName} removed.");
        return 0;
    }

    private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(500);
        }
        return true;
    }

    private static string QueryOutput()
    {
        var psi = new ProcessStartInfo("sc.exe", $"query {ServiceName}")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private static int Sc(string arguments, bool quiet = false)
    {
        var psi = new ProcessStartInfo("sc.exe", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        // Drain both pipes concurrently; reading one to the end while the other
        // fills its buffer deadlocks the pair.
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        var output = stdout.Result + stderr.Result;
        if (p.ExitCode != 0 && !quiet)
            Console.Error.WriteLine($"sc {arguments.Split(' ')[0]} -> {p.ExitCode}: {output.Trim()}");
        return p.ExitCode;
    }

    private static int Fail(string step, int rc)
    {
        Console.Error.WriteLine($"service {step} failed ({rc}).");
        return 1;
    }
}

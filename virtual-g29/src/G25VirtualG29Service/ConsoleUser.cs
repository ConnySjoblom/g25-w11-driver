// SPDX-License-Identifier: GPL-2.0-only
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace G25VirtualG29Service;

/// <summary>The SID of the user signed in at the physical console, if any.</summary>
static class ConsoleUser
{
    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public static string? Sid()
    {
        try
        {
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) return null;               // nobody at the console
            if (!WTSQueryUserToken(session, out var token)) return null;   // needs SYSTEM; no user signed in
            try
            {
                using var identity = new WindowsIdentity(token);
                return identity.User?.Value;
            }
            finally { CloseHandle(token); }
        }
        catch { return null; }
    }
}

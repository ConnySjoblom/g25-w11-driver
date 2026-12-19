// SPDX-License-Identifier: GPL-2.0-only
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;

namespace G25VirtualG29Service;

/// <summary>
/// %ProgramData%\g25vg29 holds config.json and hidhide-session.json, both read by
/// SYSTEM. ProgramData's default ACL lets standard users create files there, so
/// lock the folder down: SYSTEM and Administrators full control, Users read.
/// </summary>
static class DataDirectory
{
    public static string Path { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "g25vg29");

    public static void Secure(ILogger log)
    {
        try
        {
            var dir = Directory.CreateDirectory(Path);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(security);
            // Files created before the lock-down keep their old explicit rights
            // only if they had any; inherited ones now follow the folder.
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "could not secure {Path}", Path);
        }
    }
}

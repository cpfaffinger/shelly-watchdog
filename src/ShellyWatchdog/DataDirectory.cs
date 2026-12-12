using System.Security.AccessControl;
using System.Security.Principal;

namespace ShellyWatchdog;

/// <summary>
/// The data folder holds the settings, the log and the mail queue. In C:\ProgramData every user may
/// create files by default, so anybody logged on could drop mails into the queue of a service that
/// runs as SYSTEM. The service therefore closes the folder: full access for SYSTEM, the Administrators
/// and the service account, read access for everybody else (the log stays readable).
/// </summary>
internal static class DataDirectory
{
    /// <summary>Creates or tightens the folder. Returns a note for the log if something is not as it should be.</summary>
    public static (string Level, string Message)? Protect(string path)
    {
        try
        {
            using var me = WindowsIdentity.GetCurrent();
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { system, admins, me.User! })
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit,
                    PropagationFlags.None, AccessControlType.Allow));
            }
            security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit,
                PropagationFlags.None, AccessControlType.Allow));

            var dir = new DirectoryInfo(path);
            if (!dir.Exists)
            {
                dir.Create(security);
                return null;
            }

            dir.SetAccessControl(security);

            // Whoever owns a folder can always change its permissions again
            var owner = dir.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner != null && owner != system && owner != admins && owner != me.User)
            {
                var name = owner.Value;
                try { name = owner.Translate(typeof(NTAccount)).Value; } catch { /* keep the SID */ }
                return ("WARN", $"The data folder {path} belongs to {name}, who can change its contents. " +
                                "It should belong to SYSTEM or the Administrators; check the folder.");
            }
            return null;
        }
        catch (Exception ex)
        {
            return ("WARN", $"Could not restrict access to the data folder {path}: {ex.Message}");
        }
    }
}

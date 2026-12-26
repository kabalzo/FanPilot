using System.Security.AccessControl;
using System.Security.Principal;

namespace FanPilot.Service;

/// <summary>How this process is actually listening (may differ from config until restart).</summary>
/// <param name="WantedPort">Set when the configured port was taken by another program at the start.</param>
public sealed record ServiceInfo(int Port, bool Lan, int? WantedPort = null);

public sealed class AppPaths
{
    public AppPaths(string dataDir)
    {
        DataDir = Path.GetFullPath(dataDir);
        if (Environment.IsPrivilegedProcess && string.Equals(DataDir, Path.GetFullPath(DefaultDataDir), StringComparison.OrdinalIgnoreCase))
        {
            Problem = EnsureProtected(DataDir);
            ProgramProblem = CheckProgram(AppContext.BaseDirectory);
        }
        else Directory.CreateDirectory(DataDir);
    }

    /// <summary>What the user has to know about the data folder.</summary>
    public string? Problem { get; }

    /// <summary>The same about the program folder. The service can't replace that one while it runs from it.</summary>
    public string? ProgramProblem { get; }

    internal static string? CheckProgram(string dir)
    {
        try
        {
            dir = Path.TrimEndingDirectorySeparator(dir);
            if (!MadeByAdministrator(dir) || OthersMayWrite(dir))
                return $"The permissions of {dir} were changed, so programs without administrator rights may change FanPilot itself. Download the newest FanPilot-Setup.exe and run it: it renames the folder and installs FanPilot again.";
            return ParentsSafe(dir) ? null
                : $"Users without administrator rights can rename or change a folder above {dir}, so they may replace FanPilot itself. Uninstall FanPilot and install it again in Program Files.";
        }
        catch { return null; }
    }

    /// <summary>
    /// With the permissions that setup gives it (NewFolder in FanPilot.iss), when somebody deleted the folder to start over. One that another
    /// user made meanwhile is moved aside: the service runs with full rights and must not work in a folder others can change.
    /// Returns what the user has to know about it.
    /// </summary>
    internal static string? EnsureProtected(string dir)
    {
        string? problem = null;
        if (Directory.Exists(dir) && !MadeByAdministrator(dir))
        {
            var aside = dir + ".old-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            Directory.Move(dir, aside);
            problem = $"The settings folder didn't belong to the administrators any more, so FanPilot started with new settings. The old folder is now {aside}.";
        }
        if (!Directory.Exists(dir)) CreateProtected(dir);
        if (!MadeByAdministrator(dir)) throw new InvalidOperationException($"{dir} belongs to a user who isn't an administrator. Delete it and start the service again.");
        if (problem == null && OthersMayWrite(dir))
            problem = $"The permissions of {dir} were changed, so programs without administrator rights may change files in it. The next update will rename the folder and start with new settings.";
        return problem;
    }

    /// <summary>The same test as IsSecured in FanPilot.iss.</summary>
    private static bool OthersMayWrite(string dir)
    {
        var security = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Access);
        return !security.AreAccessRulesProtected || security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r =>
            r.IdentityReference is SecurityIdentifier who && !who.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) && !who.IsWellKnown(WellKnownSidType.LocalSystemSid)
            && ((int)r.FileSystemRights & ~0x1200A9) != 0);
    }

    private const int DeleteChild = 0x40, Delete = 0x10000, ChangePermissions = 0x40000, TakeOwnership = 0x80000, GenericAll = 0x10000000;

    /// <summary>
    /// Whether only administrators (and Windows itself) may rename, delete or change the folders above it. Whoever may rename one can put another
    /// folder in its place, with a program that the service then starts with full rights. A drive's top folder can't be renamed. The same test as
    /// ParentsSafe in FanPilot.iss.
    /// </summary>
    internal static bool ParentsSafe(string dir)
    {
        for (var d = Directory.GetParent(dir); d != null; d = d.Parent)
        {
            if (!d.Exists) continue;
            bool root = d.Parent == null;
            if (!root && d.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            var security = d.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsAdmin(owner)) return false;
            int bad = DeleteChild | ChangePermissions | TakeOwnership | GenericAll | (root ? 0 : Delete);
            foreach (FileSystemAccessRule r in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (r.AccessControlType == AccessControlType.Allow && !r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                    && r.IdentityReference is SecurityIdentifier who && !IsAdmin(who) && ((int)r.FileSystemRights & bad) != 0) return false;
        }
        return true;
    }

    private static bool IsAdmin(SecurityIdentifier s) =>
        s.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || s.IsWellKnown(WellKnownSidType.LocalSystemSid)
        || s.Value is "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" /* TrustedInstaller */ or "S-1-3-4" /* the owner, an administrator */;

    private static bool MadeByAdministrator(string dir)
    {
        var info = new DirectoryInfo(dir);
        return !info.Attributes.HasFlag(FileAttributes.ReparsePoint)
            && info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner
            && (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid));
    }

    internal static void CreateProtected(string dir)
    {
        var security = new DirectorySecurity();
        // The last one: whoever makes a file in it gets no special rights by that.
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;OICI;RC;;;OW)");
        security.CreateDirectory(dir);
    }

    public string DataDir { get; }
    public string ConfigFile => Path.Combine(DataDir, "config.json");
    /// <summary>Which fans are in use, for giving them back after a crash.</summary>
    public string TakenFansFile => Path.Combine(DataDir, "fans-in-use.json");
    /// <summary>The port in use, for the tray app and setup: it can differ from the one in the settings.</summary>
    public string PortFile => Path.Combine(DataDir, "port.txt");
    public string DbFile => Path.Combine(DataDir, "history.db");
    /// <summary>Next to the program, not in the data folder: NSSM opens the log before it starts the service, and doesn't start it without.</summary>
    public string LogDir => Path.Combine(AppContext.BaseDirectory, "logs");

    public static string DefaultDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanPilot");
}

using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;
namespace McpHost.Tests;

// Probe the Windows API directly, not the product helper, so product ACL bugs still fail tests.
public sealed class WindowsAclFactAttribute : FactAttribute
{
    public WindowsAclFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) { Skip = "Windows ACL verification requires Windows."; return; }
        var path = Path.Combine(Path.GetTempPath(), "McpHost-AclProbe-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = new DirectorySecurity();
            security.SetOwner(identity.User!); security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
            var directory = new DirectoryInfo(path); directory.Create(security); directory.SetAccessControl(security);
            _ = directory.GetAccessControl();
        }
        catch (Exception error) when (error is PlatformNotSupportedException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
        { Skip = "Windows ACL APIs are unavailable in this execution context; verify under the operator profile."; }
        finally
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(full).StartsWith("McpHost-AclProbe-", StringComparison.Ordinal) && Directory.Exists(full)) Directory.Delete(full);
        }
    }
}

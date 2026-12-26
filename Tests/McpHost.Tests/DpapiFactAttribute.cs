using System.Security.Cryptography;
using Xunit;

namespace McpHost.Tests;

// Probe the Windows API directly, so a bug in our protector cannot turn into a skip.
public sealed class DpapiFactAttribute : FactAttribute
{
    public DpapiFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "DPAPI CurrentUser requires Windows.";
            return;
        }
        try
        {
            byte[] probe = [1, 2, 3, 4];
            var encrypted = ProtectedData.Protect(probe, null, DataProtectionScope.CurrentUser);
            var decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            if (!probe.SequenceEqual(decrypted)) throw new InvalidOperationException("DPAPI probe did not round-trip.");
        }
        catch (CryptographicException)
        {
            Skip = "Windows DPAPI CurrentUser is unavailable in this execution context; run under the operator profile.";
        }
    }
}

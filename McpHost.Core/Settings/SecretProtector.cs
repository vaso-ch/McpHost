using System.Security.Cryptography;

namespace McpHost.Core.Settings;

public interface ISecretProtector
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

public sealed class CurrentUserDpapiProtector : ISecretProtector
{
    public byte[] Protect(byte[] plaintext)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows protection is unavailable.");
        return ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
    }

    public byte[] Unprotect(byte[] ciphertext)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows protection is unavailable.");
        return ProtectedData.Unprotect(ciphertext, null, DataProtectionScope.CurrentUser);
    }
}

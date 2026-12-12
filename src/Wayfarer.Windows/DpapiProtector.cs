using System.Security.Cryptography;
using System.Text;
using Wayfarer.Core.Config;

namespace Wayfarer.Windows;

/// <summary>Encrypts account keys with Windows DPAPI: only this Windows user on this PC can read them.</summary>
public sealed class DpapiProtector : ISecretProtector
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Wayfarer.AccountKey.v1");

    public string Protect(string secret) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser));

    public string Unprotect(string protectedSecret) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedSecret), Entropy, DataProtectionScope.CurrentUser));
}

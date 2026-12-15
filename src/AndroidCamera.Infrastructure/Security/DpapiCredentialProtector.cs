using System.Security.Cryptography;
using AndroidCamera.Core.Abstractions;

namespace AndroidCamera.Infrastructure;

/// <summary>Encrypts data for the current Windows user (DPAPI).</summary>
public sealed class DpapiCredentialProtector : ICredentialProtector
{
    public byte[] Protect(byte[] plain) => plain.Length == 0
        ? throw new CryptographicException("dpapi: empty input")
        : ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] blob) => blob.Length == 0
        ? throw new CryptographicException("dpapi: empty input")
        : ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
}

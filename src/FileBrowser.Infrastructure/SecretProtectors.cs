using System.Runtime.Versioning;
using System.Security.Cryptography;
using FileBrowser.Core.Abstractions;

namespace FileBrowser.Infrastructure;

/// <summary>
/// Windows DPAPI, escopo do usuário atual: só o mesmo usuário do Windows, na mesma máquina, consegue decifrar.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    // Entropia adicional: impede que outro app que também use DPAPI do usuário decifre nossos blobs por engano.
    private static readonly byte[] Entropy = "FileBrowser.Accounts.v1"u8.ToArray();

    public byte[] Protect(byte[] plaintext) =>
        ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] protectedData) =>
        ProtectedData.Unprotect(protectedData, Entropy, DataProtectionScope.CurrentUser);
}

/// <summary>
/// Plataformas ainda sem cofre implementado (macOS Keychain / Linux libsecret: backlog).
/// Recusa gravar segredos em vez de gravá-los em texto plano.
/// </summary>
public sealed class UnsupportedSecretProtector : ISecretProtector
{
    public byte[] Protect(byte[] plaintext) =>
        throw new PlatformNotSupportedException("Armazenamento seguro de segredos ainda não disponível nesta plataforma. Use perfis do ~/.aws ou credenciais do ambiente.");

    public byte[] Unprotect(byte[] protectedData) => Protect(protectedData);
}

public static class SecretProtectors
{
    public static ISecretProtector ForCurrentPlatform() =>
        OperatingSystem.IsWindows() ? new DpapiSecretProtector() : new UnsupportedSecretProtector();
}

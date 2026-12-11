using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using FileBrowser.Core.Abstractions;

namespace FileBrowser.Providers.S3.Tests;

/// <summary>O S3 responde 403 tanto para credencial inválida quanto para falta de permissão; são casos diferentes.</summary>
public class S3ErrorTranslationTests
{
    private static Task<int> Throw(string code) =>
        S3StorageProvider.Translate<int>(() => throw new AmazonS3Exception("msg", ErrorType.Sender, code, "req", HttpStatusCode.Forbidden));

    [Fact]
    public async Task AccessDenied_vira_falta_de_permissao()
    {
        await Assert.ThrowsAsync<StorageAccessDeniedException>(() => Throw("AccessDenied"));
    }

    [Theory]
    [InlineData("InvalidAccessKeyId", "Access Key ID")]
    [InlineData("SignatureDoesNotMatch", "Secret Access Key")]
    [InlineData("ExpiredToken", "expirou")]
    public async Task Credencial_invalida_nao_e_tratada_como_falta_de_permissao(string code, string hint)
    {
        var ex = await Assert.ThrowsAsync<StorageException>(() => Throw(code));

        Assert.IsNotType<StorageAccessDeniedException>(ex);
        Assert.Contains(hint, ex.Message, StringComparison.Ordinal);
    }
}

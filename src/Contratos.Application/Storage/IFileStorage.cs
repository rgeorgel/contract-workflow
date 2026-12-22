using Contratos.Application.Common;

namespace Contratos.Application.Storage;

/// <summary>Arquivos (PDFs) num bucket privado S3-compatível.</summary>
public interface IFileStorage
{
    Task PutAsync(string key, Stream content, string contentType, CancellationToken ct);
    Task<Stream?> OpenReadAsync(string key, CancellationToken ct);
    Task DeletePrefixAsync(string prefix, CancellationToken ct);
}

public static class StorageKeys
{
    public static string ContractPrefix(Guid organizationId, Guid contractId) => $"org/{organizationId}/contracts/{contractId}/";
    public static string Original(Guid organizationId, Guid contractId) => ContractPrefix(organizationId, contractId) + "original.pdf";
    /// <summary>
    /// PDF enviado pronto. Nome novo a cada troca: se a gravação da troca falhar, o arquivo de antes continua inteiro.
    /// Fica fora de "original.pdf", que é apagado quando um envio é desfeito.
    /// </summary>
    public static string Uploaded(Guid organizationId, Guid contractId) => ContractPrefix(organizationId, contractId) + $"upload-{Guid.NewGuid():N}.pdf";
    public static string Signed(Guid organizationId, Guid contractId) => ContractPrefix(organizationId, contractId) + "signed.pdf";
}

/// <param name="HasDigitalSignature">O arquivo já traz uma assinatura digital.</param>
public sealed record PdfInfo(int Pages, bool HasDigitalSignature);

/// <summary>Confere um PDF que veio de fora antes de aceitá-lo.</summary>
public interface IPdfInspector
{
    /// <summary>Dados do arquivo ou o motivo da recusa (não é PDF, está corrompido, tem senha), em <c>file</c>.</summary>
    Result<PdfInfo> Inspect(byte[] pdf);
}

/// <summary>HTML → PDF (Gotenberg).</summary>
public interface IPdfRenderer
{
    Task<byte[]> RenderAsync(string html, CancellationToken ct);
}

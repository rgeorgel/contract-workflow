using Contratos.Application.Common;
using Contratos.Application.Storage;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;

namespace Contratos.Infrastructure.Storage;

internal sealed class PdfInspector(ILogger<PdfInspector> logger) : IPdfInspector
{
    /// <summary>O cabeçalho pode vir depois de alguns bytes; leitores aceitam nos primeiros 1024.</summary>
    private const int HeaderWindow = 1024;

    public Result<PdfInfo> Inspect(byte[] pdf)
    {
        if (pdf.AsSpan(0, Math.Min(pdf.Length, HeaderWindow)).IndexOf("%PDF-"u8) < 0)
            return Error.Validation("file", "O arquivo não é um PDF.");
        try
        {
            using var document = PdfDocument.Open(pdf);
            // Sem senha para abrir, mas protegido contra alterações: a assinatura precisa escrever no arquivo.
            if (document.IsEncrypted)
                return Protected();
            if (document.NumberOfPages < 1)
                return Error.Validation("file", "O PDF não tem nenhuma página.");
            // /ByteRange só existe em assinatura digital e nunca vai comprimido: é ele que diz quais bytes ela cobre.
            return new PdfInfo(document.NumberOfPages, pdf.AsSpan().IndexOf("/ByteRange"u8) >= 0);
        }
        catch (PdfDocumentEncryptedException)
        {
            return Protected();
        }
        catch (Exception e)
        {
            // Arquivo de fora: o leitor pode falhar de muitos jeitos, e todos querem dizer a mesma coisa para quem enviou.
            logger.LogInformation(e, "PDF enviado não pôde ser lido");
            return Error.Validation("file", "Não foi possível ler o PDF. Ele pode estar corrompido: salve ou exporte de novo e tente outra vez.");
        }
    }

    private static Error Protected() =>
        Error.Validation("file", "O PDF tem senha ou está protegido contra alterações. Envie uma cópia sem proteção.");
}

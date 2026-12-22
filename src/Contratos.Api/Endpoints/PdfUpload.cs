using Contratos.Application.Contracts;
using Microsoft.AspNetCore.Http.Metadata;

namespace Contratos.Api.Endpoints;

/// <summary>
/// Limite do corpo nas rotas que recebem PDF: o maior arquivo possível, com folga para os outros campos. É a barreira do
/// servidor contra corpo gigante; o limite do arquivo em si vem de <c>ContractOptions.MaxDocumentBytes</c>.
/// </summary>
internal sealed class PdfUploadSizeLimit : IRequestSizeLimitMetadata
{
    public const int Bytes = 25 * 1024 * 1024;
    public long? MaxRequestBodySize => Bytes;
}

/// <summary>Lê o <c>multipart/form-data</c> com um PDF no campo <c>file</c>. O conteúdo é conferido pelo serviço.</summary>
internal static class PdfUpload
{
    public sealed record Form(PdfFile File, IFormCollection Fields);

    public static async Task<(Form? Form, IResult? Error)> ReadAsync(HttpRequest request, int maxFileBytes, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            return (null, ResultHttp.Problem(StatusCodes.Status415UnsupportedMediaType,
                "Envie o arquivo como multipart/form-data, no campo file.", "unsupported_media_type"));
        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, TooLarge(maxFileBytes));
        }
        catch (Exception e) when (e is InvalidDataException or BadHttpRequestException or IOException)
        {
            return (null, ResultHttp.Problem(StatusCodes.Status400BadRequest, "O envio do arquivo chegou incompleto ou inválido. Tente de novo.", "invalid_form"));
        }
        if (form.Files.Count != 1 || form.Files[0] is not { Name: "file", Length: > 0 } file)
            return (null, Application.Common.Error.Validation("file", "Envie um arquivo PDF, no campo file.").ToHttp());
        if (file.Length > maxFileBytes)
            return (null, TooLarge(maxFileBytes));

        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, ct);
        return (new Form(new PdfFile(file.FileName, buffer.ToArray()), form), null);
    }

    private static IResult TooLarge(int maxFileBytes) => ResultHttp.Problem(StatusCodes.Status413PayloadTooLarge,
        $"O arquivo passou do limite de {maxFileBytes / 1024 / 1024} MB.", "payload_too_large");
}

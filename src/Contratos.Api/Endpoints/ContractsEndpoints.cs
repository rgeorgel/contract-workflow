using System.Security.Claims;
using Contratos.Api.Security;
using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Application.Platform;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Contracts;
using Contratos.Infrastructure.Identity;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Contratos.Api.Endpoints;

internal static class ContractsEndpoints
{
    public static RouteGroupBuilder MapContractsEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/contracts").WithTags("Contratos").RequireAuthorization();

        g.MapGet("/", async (string? q, ContractStatus? status, Guid? templateId, DateOnly? from, DateOnly? to,
                int? page, int? pageSize, string? sort, string? dateField, Guid? createdBy, Guid? contactId, string? approval,
                string[]? tag, string[]? field, string? department, IContractService contracts, CancellationToken ct) =>
                TypedResults.Ok(await contracts.ListAsync(
                    new ContractListQuery(q, status, templateId, from, to, page ?? 1, pageSize ?? 20, sort, dateField, createdBy,
                        ContactId: contactId, Approval: approval, Tags: tag, Fields: Fields(field), Department: department), ct)))
            .WithSummary("Busca e listagem paginada (tag=etiqueta e field=chave:valor podem repetir; department=id ou none)");

        // "Para eu assinar". Antes de /{id:guid} só por clareza: "to-sign" nunca casa com um guid.
        g.MapGet("/to-sign", async (ClaimsPrincipal principal, IMySignaturesService mine, CancellationToken ct) =>
                TypedResults.Ok(await mine.ListAsync(principal.FindFirst(AppClaims.ImpersonatorName) is not null, ct)))
            .WithSummary("Contratos em aberto que esperam a assinatura de quem está logado");

        // Ações em massa. Nenhuma destas rotas casa com {id:guid}.
        g.MapGet("/ids", async (string? q, ContractStatus? status, Guid? templateId, DateOnly? from, DateOnly? to,
                string? sort, string? dateField, Guid? createdBy, Guid? contactId, string? approval,
                string[]? tag, string[]? field, string? department, IContractService contracts, CancellationToken ct) =>
                TypedResults.Ok(await contracts.ListIdsAsync(
                    new ContractListQuery(q, status, templateId, from, to, Sort: sort, DateField: dateField, CreatedBy: createdBy,
                        ContactId: contactId, Approval: approval, Tags: tag, Fields: Fields(field), Department: department),
                    BulkContractActions.MaxContracts, ct)))
            .WithSummary("Ids de todos os contratos do filtro (até 200), para selecionar todos");
        g.MapPost("/bulk-actions", async (BulkActionRequest req, IContractBulkService bulk, CancellationToken ct) =>
                (await bulk.RunAsync(req, ct)).ToHttp())
            .WithSummary("Reenvia o link, cancela, manda para a lixeira, põe ou tira uma etiqueta em vários contratos; cada um volta com o resultado")
            .TrackFeature(FeatureCatalog.BulkActions)
            .TrackFeature(FeatureCatalog.Tags, ctx => ctx.Arg<BulkActionRequest>()?.Action is BulkContractActions.Tag or BulkContractActions.Untag);
        g.MapPost("/export", async (BulkSelectionRequest req, IContractBulkService bulk, CancellationToken ct) =>
                (await bulk.ExportCsvAsync(req, ct)).ToHttp(f => TypedResults.Stream(f.Content, "text/csv; charset=utf-8", f.FileName)))
            .WithSummary("Planilha CSV dos contratos escolhidos")
            .TrackFeature(FeatureCatalog.BulkActions);
        g.MapPost("/download", async (BulkSelectionRequest req, IContractBulkService bulk, CancellationToken ct) =>
                (await bulk.DownloadZipAsync(req, ct)).ToHttp(f => TypedResults.Stream(f.Content, "application/zip", f.FileName)))
            .WithSummary("Os PDFs dos contratos escolhidos num .zip (o assinado quando existe)")
            .TrackFeature(FeatureCatalog.BulkActions);

        g.MapPost("/", async (CreateContractRequest req, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.CreateAsync(req, ct)).ToHttp(c => WithETag(http, c, TypedResults.Created($"/api/v1/contracts/{c.Id}", c))))
            .WithSummary("Cria um rascunho a partir da versão publicada de um template")
            .TrackFeature(FeatureCatalog.ContractCreate)
            .TrackFeature(FeatureCatalog.Envelope, ctx => ctx.Arg<CreateContractRequest>()?.AdditionalTemplateIds is { Count: > 0 });

        g.MapPost("/pdf", async (HttpRequest request, IContractService contracts, IOptions<ContractOptions> options, HttpContext http, CancellationToken ct) =>
            {
                var (upload, error) = await PdfUpload.ReadAsync(request, options.Value.MaxDocumentBytes, ct);
                if (upload is null)
                    return error!;
                Guid? department = null;
                if (upload.Fields["departmentId"].ToString() is { Length: > 0 } raw)
                {
                    if (!Guid.TryParse(raw, out var parsed))
                        return Error.Validation("departmentId", "Departamento inválido.").ToHttp();
                    department = parsed;
                }
                return (await contracts.CreateFromPdfAsync(new CreatePdfContractRequest(upload.File, upload.Fields["title"], department), ct))
                    .ToHttp(c => WithETag(http, c, TypedResults.Created($"/api/v1/contracts/{c.Id}", c)));
            })
            .WithSummary("Cria um rascunho com um PDF pronto no lugar do template (multipart: file, title, departmentId)")
            .WithMetadata(new PdfUploadSizeLimit())
            .TrackFeature(FeatureCatalog.ContractCreate)
            .TrackFeature(FeatureCatalog.UploadedPdf);

        g.MapPut("/{id:guid}/pdf", async (Guid id, HttpRequest request, IContractService contracts, IOptions<ContractOptions> options, HttpContext http, CancellationToken ct) =>
            {
                var (upload, error) = await PdfUpload.ReadAsync(request, options.Value.MaxDocumentBytes, ct);
                return upload is null
                    ? error!
                    : (await contracts.ReplacePdfAsync(id, upload.File, ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c)));
            })
            .WithSummary("Troca o PDF do rascunho (multipart: file); os lugares de assinatura marcados saem")
            .WithMetadata(new PdfUploadSizeLimit());

        g.MapGet("/{id:guid}/pdf", async (Guid id, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.GetPdfAsync(id, ct)).ToHttp(f =>
                {
                    // Abre no navegador em vez de baixar.
                    var disposition = new ContentDispositionHeaderValue("inline");
                    disposition.SetHttpFileName(f.FileName);
                    http.Response.Headers.ContentDisposition = disposition.ToString();
                    return TypedResults.Stream(f.Content, "application/pdf");
                }))
            .WithSummary("O PDF enviado, como chegou");

        g.MapPut("/{id:guid}/signature-places", async (Guid id, SignaturePlacesRequest req, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.SetSignaturePlacesAsync(id, req, ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c))))
            .WithSummary("PDF enviado: onde cada pessoa assina (em % da página) e a rubrica em todas as páginas")
            .TrackFeature(FeatureCatalog.SignaturePlaces);

        g.MapPost("/bulk", async (BulkContractsRequest req, IContractService contracts, CancellationToken ct) =>
                (await contracts.CreateBulkAsync(req, ct)).ToHttp())
            .WithSummary("Valida (dryRun) ou cria rascunhos em lote a partir das linhas de uma planilha")
            .TrackFeature(FeatureCatalog.BulkCreate, ctx => ctx.Arg<BulkContractsRequest>() is { DryRun: false });

        g.MapGet("/{id:guid}", async (Guid id, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.GetAsync(id, ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c))))
            .WithSummary("Detalhe com signatários");

        g.MapPut("/{id:guid}", async (Guid id, UpdateContractRequest req, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.UpdateAsync(id, req, ETags.IfMatch(http), ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c))))
            .WithSummary("Edita o rascunho (título, variáveis, expiração, modo, mensagem)");

        g.MapPut("/{id:guid}/labels", async (Guid id, UpdateLabelsRequest req, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.UpdateLabelsAsync(id, req, ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c))))
            .WithSummary("Etiquetas e campos personalizados, em qualquer status (o que não vier fica como está)")
            .TrackFeature(FeatureCatalog.Tags, ctx => ctx.Arg<UpdateLabelsRequest>()?.Tags is not null)
            .TrackFeature(FeatureCatalog.CustomFields, ctx => ctx.Arg<UpdateLabelsRequest>()?.CustomFields is { Count: > 0 });

        g.MapPut("/{id:guid}/department", async (Guid id, SetContractDepartmentRequest req, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.SetDepartmentAsync(id, req, ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c))))
            .WithSummary("Muda o departamento do contrato, em qualquer status (null: toda a empresa)")
            .TrackFeature(FeatureCatalog.DepartmentVisibility, ctx => ctx.Arg<SetContractDepartmentRequest>()?.DepartmentId is not null);

        g.MapPut("/{id:guid}/documents", async (Guid id, SetDocumentsRequest req, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.SetDocumentsAsync(id, req, ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c))))
            .WithSummary("Envelope: troca os documentos do rascunho (templates, na ordem; o primeiro é o principal)")
            .TrackFeature(FeatureCatalog.Envelope, ctx => ctx.Arg<SetDocumentsRequest>()?.TemplateIds is { Count: > 1 });

        g.MapDelete("/{id:guid}", async (Guid id, bool? alsoInAutentique, IContractService contracts, CancellationToken ct) =>
                (await contracts.DeleteAsync(id, alsoInAutentique ?? false, ct)).ToHttp())
            .WithSummary("Manda para a lixeira (Admin ou criador); alsoInAutentique vale quando for apagado de vez");

        // Lixeira. "trash" nunca casa com {id:guid}.
        g.MapGet("/trash", async (IContractService contracts, CancellationToken ct) =>
                TypedResults.Ok(await contracts.ListTrashAsync(ct)))
            .WithSummary("Contratos na lixeira (apagados de vez depois de 30 dias)");
        g.MapPost("/trash/{id:guid}/restore", async (Guid id, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.RestoreAsync(id, ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c))))
            .WithSummary("Tira o contrato da lixeira")
            .TrackFeature(FeatureCatalog.Trash);
        g.MapDelete("/trash/{id:guid}", async (Guid id, int? confirmNumber, IContractService contracts, CancellationToken ct) =>
                (await contracts.PurgeAsync(id, confirmNumber ?? -1, ct)).ToHttp())
            .WithSummary("Apaga de vez um contrato da lixeira; confirmNumber = número do contrato")
            .TrackFeature(FeatureCatalog.Trash);

        // Notas internas da equipe.
        g.MapGet("/{id:guid}/notes", async (Guid id, IContractNoteService notes, CancellationToken ct) =>
                (await notes.ListAsync(id, ct)).ToHttp())
            .WithSummary("Notas internas e quem pode ser mencionado");
        g.MapPost("/{id:guid}/notes", async (Guid id, AddNoteRequest req, IContractNoteService notes, CancellationToken ct) =>
                (await notes.AddAsync(id, req, ct)).ToHttp(n => TypedResults.Created($"/api/v1/contracts/{id}/notes/{n.Id}", n)))
            .WithSummary("Escreve uma nota interna; @Nome avisa a pessoa por e-mail")
            .TrackFeature(FeatureCatalog.Notes);
        g.MapDelete("/{id:guid}/notes/{noteId:guid}", async (Guid id, Guid noteId, IContractNoteService notes, CancellationToken ct) =>
                (await notes.DeleteAsync(id, noteId, ct)).ToHttp())
            .WithSummary("Apaga uma nota (quem escreveu ou Admin)");

        g.MapPost("/{id:guid}/signers", async (Guid id, SignerRequest req, IContractService contracts, CancellationToken ct) =>
                (await contracts.AddSignerAsync(id, req, ct)).ToHttp())
            .WithSummary("Adiciona signatário (só em rascunho)")
            .TrackFeature(FeatureCatalog.Contacts, ctx => ctx.Arg<SignerRequest>() is { } s && (s.ContactId is not null || s.SaveContact == true));
        g.MapPut("/{id:guid}/signers/{signerId:guid}", async (Guid id, Guid signerId, SignerRequest req, IContractService contracts, CancellationToken ct) =>
                (await contracts.UpdateSignerAsync(id, signerId, req, ct)).ToHttp())
            .WithSummary("Edita signatário (só em rascunho)")
            .TrackFeature(FeatureCatalog.Contacts, ctx => ctx.Arg<SignerRequest>() is { } s && (s.ContactId is not null || s.SaveContact == true));
        g.MapDelete("/{id:guid}/signers/{signerId:guid}", async (Guid id, Guid signerId, IContractService contracts, CancellationToken ct) =>
                (await contracts.RemoveSignerAsync(id, signerId, ct)).ToHttp())
            .WithSummary("Remove signatário (só em rascunho)");
        g.MapPost("/{id:guid}/signers/{signerId:guid}/resend", async (Guid id, Guid signerId, IContractService contracts, CancellationToken ct) =>
                (await contracts.ResendAsync(id, signerId, ct)).ToHttp())
            .WithSummary("Reenvia o link pelo mesmo canal")
            .TrackFeature(FeatureCatalog.ContractResend);

        g.MapPost("/{id:guid}/send", async (Guid id, HttpContext http, IContractService contracts, CancellationToken ct) =>
            {
                var key = http.Request.Headers["Idempotency-Key"].ToString();
                return (await contracts.SendAsync(id, string.IsNullOrWhiteSpace(key) ? null : key[..Math.Min(key.Length, 100)], ct))
                    .ToHttp(c => TypedResults.Accepted($"/api/v1/contracts/{c.Id}", c));
            })
            .WithSummary("Gera o PDF, congela e envia ao provedor (aceita Idempotency-Key)")
            .TrackFeature(FeatureCatalog.ContractSend);
        g.MapPost("/{id:guid}/approval", async (Guid id, MoveApprovalRequest req, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.MoveApprovalAsync(id, req, ct)).ToHttp(c => WithETag(http, c, TypedResults.Ok(c))))
            .WithSummary("Faz uma ação do fluxo de aprovação (pedir aprovação, aprovar, devolver...)")
            .TrackFeature(FeatureCatalog.Approval);

        g.MapPost("/{id:guid}/retry-send", async (Guid id, IContractService contracts, CancellationToken ct) =>
                (await contracts.RetrySendAsync(id, ct)).ToHttp())
            .WithSummary("Repete um envio que falhou");
        g.MapPost("/{id:guid}/return-to-draft", async (Guid id, IContractService contracts, CancellationToken ct) =>
                (await contracts.ReturnToDraftAsync(id, ct)).ToHttp())
            .WithSummary("Envio com erro volta a rascunho para corrigir e enviar de novo");
        g.MapPost("/{id:guid}/cancel", async (Guid id, IContractService contracts, CancellationToken ct) =>
                (await contracts.CancelAsync(id, ct)).ToHttp())
            .WithSummary("Cancela no sistema e remove no provedor");

        g.MapGet("/{id:guid}/events", async (Guid id, IContractService contracts, CancellationToken ct) =>
                (await contracts.GetEventsAsync(id, ct)).ToHttp())
            .WithSummary("Linha do tempo");
        g.MapGet("/{id:guid}/document", (Guid id, IContractService contracts, CancellationToken ct) => File(contracts, id, false, ct))
            .WithSummary("Baixa o PDF original");
        g.MapGet("/{id:guid}/signed-document", (Guid id, IContractService contracts, CancellationToken ct) => File(contracts, id, true, ct))
            .WithSummary("Baixa o PDF assinado");
        g.MapGet("/{id:guid}/preview", async (Guid id, IContractService contracts, HttpContext http, CancellationToken ct) =>
                (await contracts.PreviewAsync(id, ct)).ToHttp(html => TemplatesEndpoints.Html(http, html)))
            .WithSummary("HTML do contrato com os valores atuais");

        return api;
    }

    /// <summary>PDF passa pela API (que confere a organização); o bucket nunca fica exposto.</summary>
    private static async Task<IResult> File(IContractService contracts, Guid id, bool signed, CancellationToken ct) =>
        (await contracts.GetDocumentAsync(id, signed, ct)).ToHttp(f =>
            TypedResults.Stream(f.Content, "application/pdf", f.FileName));

    /// <summary>"chave:valor" da URL → filtros; o que não tiver os dois lados é ignorado.</summary>
    internal static IReadOnlyList<ContractFieldFilter>? Fields(IEnumerable<string>? raw) =>
        raw?.Select(ContractFieldFilter.Parse).OfType<ContractFieldFilter>().ToList();

    private static IResult WithETag(HttpContext http, ContractDetail c, IResult result)
    {
        ETags.Set(http, c.RowVersion);
        return result;
    }
}

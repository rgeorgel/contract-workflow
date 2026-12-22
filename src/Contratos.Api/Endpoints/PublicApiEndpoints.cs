using System.Globalization;
using System.Text.Json;
using Contratos.Api.Security;
using Contratos.Application.Platform;
using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Application.Integrations;
using Contratos.Application.Users;
using Contratos.Application.Signatures;
using Contratos.Application.Templates;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Contracts;
using Contratos.Infrastructure.Integrations;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Contratos.Api.Endpoints;

/// <summary>
/// API pública (<c>/api/public/v1</c>), para o sistema do cliente (CRM, ERP) criar e acompanhar contratos.
/// Autentica por chave de API, sem cookie e sem antiforgery. JSON com enums em snake_case (<see cref="PublicJson"/>).
/// A referência está em <c>wwwroot/desenvolvedores</c>; o teste de rotas confere que as duas batem.
/// </summary>
internal static class PublicApiEndpoints
{
    public const string Prefix = "/api/public/v1";
    /// <summary>Um contrato com 30 signatários e as variáveis cabe com folga.</summary>
    public const int MaxBodyBytes = 256 * 1024;

    public static void MapPublicApiEndpoints(this WebApplication app)
    {
        var g = app.MapGroup(Prefix)
            .WithTags("API pública")
            .ExcludeFromDescription()
            .RequireAuthorization(Policies.PublicApi)
            .AddEndpointFilter(RequirePlanAsync)
            .TrackFeature(ctx => ctx.HttpContext.RequestServices.GetRequiredService<ICurrentTenant>().IsTestMode
                ? FeatureCatalog.ApiTestMode : FeatureCatalog.PublicApi);

        g.MapGet("/account", async (IIntegrationService integrations, CancellationToken ct) =>
            Json(await integrations.GetAccountAsync(ct)));

        // ---------- Templates ----------

        g.MapGet("/templates", async (ITemplateService templates, CancellationToken ct) =>
            Json((await templates.ListAsync(false, ct))
                .Where(t => t.CurrentVersion is not null)
                .Select(t => new PublicTemplateListItem(t.Id, t.Name, t.Description, t.CurrentVersion!.Value, t.VariableCount, t.UpdatedAt))
                .ToList()));

        g.MapGet("/templates/{id:guid}", async (Guid id, ITemplateService templates, CancellationToken ct) =>
        {
            var result = await templates.GetAsync(id, ct);
            if (!result.IsSuccess)
                return result.Error!.ToHttp();
            var t = result.Value!;
            if (t.Current is not { } v || t.ArchivedAt is not null)
                return ResultHttp.Problem(StatusCodes.Status404NotFound, "Este template não tem versão publicada ativa.", "not_found");
            return Json(new PublicTemplate(t.Id, t.Name, t.Description, v.Version,
                v.Variables.Select(PublicMapper.Variable).ToList(),
                v.DefaultSignerRoles.OrderBy(r => r.Order).Select(r => new PublicSignerRole(r.Role, r.Action, r.Order)).ToList(),
                t.UpdatedAt, PublicMapper.SignatureFieldRoles(v.BodyHtml), v.InitialsOnEveryPage, v.FillMode,
                v.FillMode == Contratos.Domain.Templates.FillMode.Guided ? (v.Questions ?? []).Select(PublicMapper.Question).ToList() : []));
        });

        // ---------- Contratos ----------

        g.MapGet("/contracts", async (HttpRequest http, IContractService contracts, IContractFieldService fieldService, AppDbContext db, CancellationToken ct) =>
        {
            var q = http.Query;
            ContractStatus? status = null;
            if (q["status"].ToString() is { Length: > 0 } rawStatus)
            {
                if (ParseEnum<ContractStatus>(rawStatus) is not { } parsed)
                    return Invalid("status", $"Use um destes: {string.Join(", ", Enum.GetNames<ContractStatus>().Select(PublicJson.Snake))}.");
                status = parsed;
            }
            Guid? templateId = null;
            if (q["templateId"].ToString() is { Length: > 0 } rawTemplate)
            {
                if (!Guid.TryParse(rawTemplate, out var tid))
                    return Invalid("templateId", "Informe o id do template.");
                templateId = tid;
            }
            DateOnly? from = null, to = null;
            if (q["createdFrom"].ToString() is { Length: > 0 } rawFrom)
            {
                if (!DateOnly.TryParseExact(rawFrom, "yyyy-MM-dd", out var d))
                    return Invalid("createdFrom", "Use o formato AAAA-MM-DD.");
                from = d;
            }
            if (q["createdTo"].ToString() is { Length: > 0 } rawTo)
            {
                if (!DateOnly.TryParseExact(rawTo, "yyyy-MM-dd", out var d))
                    return Invalid("createdTo", "Use o formato AAAA-MM-DD.");
                to = d;
            }
            DateTimeOffset? updatedFrom = null;
            if (q["updatedFrom"].ToString() is { Length: > 0 } rawUpdated)
            {
                // Um "+03:00" sem codificar chega como espaço na query string.
                if (!DateTimeOffset.TryParse(rawUpdated.Trim().Replace(' ', '+'), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var u) || !rawUpdated.Contains('T'))
                    return Invalid("updatedFrom", "Use data e hora ISO 8601, ex.: 2026-11-18T10:00:00Z.");
                updatedFrom = u.ToUniversalTime();
            }
            var sort = q["sort"].ToString() switch
            {
                "created_asc" => "created_asc",
                "updated_asc" => "updated_asc",
                _ => null,
            };
            var includeSigners = false;
            foreach (var part in q["include"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part != "signers")
                    return Invalid("include", "Use include=signers.");
                includeSigners = true;
            }
            string? approval = null;
            if (q["approval"].ToString() is { Length: > 0 } rawApproval)
            {
                approval = rawApproval.Trim().ToLowerInvariant();
                if (approval is not (ApprovalFilters.Review or ApprovalFilters.Approved))
                    return Invalid("approval", "Use review (esperando aprovação) ou approved (aprovado, pronto para enviar).");
            }
            string? department = null;
            if (q["department"].ToString() is { Length: > 0 } rawDepartment)
            {
                department = rawDepartment.Trim().ToLowerInvariant();
                if (department != ContractListQuery.NoDepartment && !Guid.TryParse(department, out _))
                    return Invalid("department", "Use o id de um departamento (GET /departments) ou none (toda a empresa).");
            }
            var tags = q["tag"].Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
            var fieldFilters = new List<ContractFieldFilter>();
            if (q["field"].Count > 0)
            {
                var keys = (await fieldService.ListAsync(ct)).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                foreach (var raw in q["field"])
                {
                    if (ContractFieldFilter.Parse(raw) is not { } filter)
                        return Invalid("field", "Use field=chave:valor, ex.: field=centro_de_custo:Vendas.");
                    if (!keys.Contains(filter.Key))
                        return Invalid("field", $"O campo personalizado “{filter.Key}” não existe. Veja as chaves em GET /contract-fields.");
                    fieldFilters.Add(filter);
                }
            }
            var page = int.TryParse(q["page"], out var p) ? Math.Max(1, p) : 1;
            var pageSize = int.TryParse(q["pageSize"], out var ps) ? Math.Clamp(ps, 1, 100) : 20;
            var reference = q["externalReference"].ToString();

            var list = await contracts.ListAsync(new ContractListQuery(
                q["q"].ToString() is { Length: > 0 } text ? text : null, status, templateId, from, to, page, pageSize,
                sort, null, null, string.IsNullOrWhiteSpace(reference) ? null : reference, updatedFrom, Approval: approval,
                Tags: tags, Fields: fieldFilters, Department: department), ct);
            var items = list.Items.Select(PublicMapper.ListItem).ToList();
            if (includeSigners && items.Count > 0)
            {
                // Uma consulta para a página inteira; o filtro de organização do contexto vale aqui.
                var ids = items.Select(i => i.Id).ToList();
                var signers = (await db.Contracts.AsNoTracking().Include(c => c.Signers).Where(c => ids.Contains(c.Id)).ToListAsync(ct))
                    .ToDictionary(c => c.Id, c => (IReadOnlyList<PublicSigner>)c.SignersInSendOrder().Select(s => PublicMapper.Signer(s, c.Status)).ToList());
                items = items.Select(i => i with { Signers = signers.GetValueOrDefault(i.Id) ?? [] }).ToList();
            }
            return Json(new PublicPage<PublicContractListItem>(
                items, list.Page, list.PageSize, list.Total, list.Page * list.PageSize < list.Total));
        });

        g.MapPost("/contracts", async (HttpRequest http, IContractService contracts, IOptions<ContractOptions> options, CancellationToken ct) =>
        {
            // JSON: contrato de template. multipart/form-data: um PDF pronto em "file" e o mesmo JSON em "data".
            PdfFile? pdf = null;
            PublicCreateContractRequest? body;
            IResult? invalid;
            if (http.HasFormContentType)
            {
                var (upload, uploadError) = await PdfUpload.ReadAsync(http, options.Value.MaxDocumentBytes, ct);
                if (upload is null)
                    return uploadError!;
                pdf = upload.File;
                (body, invalid) = ParseData<PublicCreateContractRequest>(upload.Fields["data"]);
            }
            else
            {
                // O limite da rota é o do arquivo; sem arquivo, vale o de sempre.
                if (http.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = MaxBodyBytes;
                (body, invalid) = await ReadAsync<PublicCreateContractRequest>(http, ct);
            }
            if (invalid is not null)
                return invalid;
            var key = IdempotencyKey(http);
            var row = new BulkContractRow(body!.Title, body.Variables, body.ExpiresAt, body.Message, body.SigningMode,
                body.Signers?.Select(s => new SignerRequest(s.Name, s.Email, s.Phone, s.Cpf, s.DeliveryMethod, s.Role, s.Action, s.SignOrder)).ToList());
            var created = await contracts.CreateCompleteAsync(
                new CompleteContractRequest(body.TemplateId ?? Guid.Empty, row, body.ExternalReference, body.AdditionalTemplateIds,
                    body.Tags, body.CustomFields, body.DepartmentId, pdf), key, ct);
            if (!created.IsSuccess)
                return PublicError(created.Error!);

            var (detail, replayed) = (created.Value!.Contract, created.Value.Replayed);
            if (body.Send)
            {
                // Mesma chave no envio: repetir a chamada inteira não envia duas vezes.
                var sent = await contracts.SendAsync(detail.Id, key, ct);
                if (!sent.IsSuccess)
                    return PublicError(sent.Error!, detail.Id);
                detail = sent.Value!;
            }
            var location = $"{Prefix}/contracts/{detail.Id}";
            http.HttpContext.Response.Headers.Location = location;
            if (replayed)
                http.HttpContext.Response.Headers["Idempotent-Replayed"] = "true";
            return Json(PublicMapper.Contract(detail), replayed ? StatusCodes.Status200OK : StatusCodes.Status201Created);
        })
            .WithMetadata(new PdfUploadSizeLimit())
            .TrackFeature(FeatureCatalog.UploadedPdf, ctx => ctx.HttpContext.Request.HasFormContentType);

        // Todas as rotas de um contrato: na lixeira, o 404 diz isso (in_trash) em vez de "não encontrado".
        g.MapGet("/contracts/{id:guid}", async (Guid id, IContractService contracts, CancellationToken ct) =>
            Contract(await contracts.GetAsync(id, ct)))
            .AddEndpointFilter(InTrashAsync);

        g.MapPut("/contracts/{id:guid}/labels", async (Guid id, HttpRequest http, IContractService contracts, CancellationToken ct) =>
        {
            var (body, invalid) = await ReadAsync<PublicLabelsRequest>(http, ct);
            if (invalid is not null)
                return invalid;
            return Contract(await contracts.UpdateLabelsAsync(id, new UpdateLabelsRequest(body!.Tags, body.CustomFields), ct));
        })
            .AddEndpointFilter(InTrashAsync)
            .TrackFeature(FeatureCatalog.Tags);

        g.MapPut("/contracts/{id:guid}/department", async (Guid id, HttpRequest http, IContractService contracts, CancellationToken ct) =>
        {
            var (body, invalid) = await ReadAsync<PublicDepartmentRequest>(http, ct);
            if (invalid is not null)
                return invalid;
            return Contract(await contracts.SetDepartmentAsync(id, new SetContractDepartmentRequest(body!.DepartmentId), ct));
        })
            .AddEndpointFilter(InTrashAsync)
            .TrackFeature(FeatureCatalog.DepartmentVisibility);

        g.MapPost("/contracts/{id:guid}/send", async (Guid id, HttpRequest http, IContractService contracts, CancellationToken ct) =>
            Contract(await contracts.SendAsync(id, IdempotencyKey(http), ct), StatusCodes.Status202Accepted))
            .AddEndpointFilter(InTrashAsync);

        g.MapPost("/contracts/{id:guid}/cancel", async (Guid id, IContractService contracts, CancellationToken ct) =>
            Contract(await contracts.CancelAsync(id, ct)))
            .AddEndpointFilter(InTrashAsync);

        g.MapPost("/contracts/{id:guid}/signers/{signerId:guid}/resend", async (Guid id, Guid signerId, IContractService contracts, CancellationToken ct) =>
            Contract(await contracts.ResendAsync(id, signerId, ct)))
            .AddEndpointFilter(InTrashAsync);

        g.MapGet("/contracts/{id:guid}/events", async (Guid id, IContractService contracts, CancellationToken ct) =>
        {
            var result = await contracts.GetEventsAsync(id, ct);
            return result.IsSuccess
                ? Json(result.Value!.Select(e => new PublicEvent(e.Id, PublicJson.Snake(e.Type), e.OccurredAt, e.SignerName, e.ActorName, e.Payload)).ToList())
                : PublicError(result.Error!);
        })
            .AddEndpointFilter(InTrashAsync);

        g.MapGet("/contracts/{id:guid}/document", (Guid id, IContractService contracts, CancellationToken ct) => File(contracts, id, false, ct))
            .AddEndpointFilter(InTrashAsync);
        g.MapGet("/contracts/{id:guid}/signed-document", (Guid id, IContractService contracts, CancellationToken ct) => File(contracts, id, true, ct))
            .AddEndpointFilter(InTrashAsync);

        // ---------- Etiquetas e campos personalizados ----------

        g.MapGet("/contract-fields", async (IContractFieldService fields, CancellationToken ct) =>
            Json((await fields.ListAsync(ct)).Select(PublicMapper.Field).ToList()));

        g.MapGet("/contract-tags", async (IContractFieldService fields, CancellationToken ct) =>
            Json((await fields.ListTagsAsync(ct)).Select(t => new PublicTag(t.Name, t.ContractCount)).ToList()));

        g.MapGet("/departments", async (IDepartmentService departments, CancellationToken ct) =>
            Json((await departments.OptionsAsync(ct)).Departments.Select(d => new PublicDepartment(d.Id, d.Name)).ToList()));

        // ---------- Modo de teste ----------
        // Faz o papel do signatário num contrato de teste: gera o evento que o provedor mandaria e aplica na hora.
        g.MapPost("/contracts/{id:guid}/signers/{signerId:guid}/simulate", SimulateAsync)
            .AddEndpointFilter(InTrashAsync);

        // ---------- Webhooks ----------
        // Os mesmos da tela de Integrações (mesmas regras e limite); o que a API cadastra fica marcado com a chave.

        g.MapGet("/webhooks", async (IIntegrationService integrations, CancellationToken ct) =>
        {
            var result = await integrations.ListEndpointsAsync(ct);
            return result.IsSuccess ? Json(result.Value!.Select(PublicMapper.Webhook).ToList()) : PublicError(result.Error!);
        });

        g.MapPost("/webhooks", async (HttpRequest http, IIntegrationService integrations, CancellationToken ct) =>
        {
            var (body, invalid) = await ReadAsync<PublicCreateWebhookRequest>(http, ct);
            if (invalid is not null)
                return invalid;
            var created = await integrations.CreateEndpointAsync(new WebhookEndpointRequest(body!.Url, body.Description, body.Events, true), ct);
            if (!created.IsSuccess)
                return PublicError(created.Error!);
            http.HttpContext.Response.Headers.Location = $"{Prefix}/webhooks/{created.Value!.Endpoint.Id}";
            return Json(new PublicCreatedWebhook(PublicMapper.Webhook(created.Value.Endpoint), created.Value.Secret), StatusCodes.Status201Created);
        });

        g.MapDelete("/webhooks/{id:guid}", async (Guid id, IIntegrationService integrations, CancellationToken ct) =>
            NoContent(await integrations.DeleteEndpointAsync(id, ct)));

        g.MapPost("/webhooks/{id:guid}/test", async (Guid id, IIntegrationService integrations, CancellationToken ct) =>
        {
            var result = await integrations.SendTestAsync(id, ct);
            return result.IsSuccess ? TypedResults.Accepted((string?)null) : PublicError(result.Error!);
        });

        // ---------- Embed ----------
        // Mexe nos templates de verdade (que as duas chaves compartilham): só com chave de produção.

        var embed = g.MapGroup("/embed").AddEndpointFilter(RequireLiveKeyAsync);

        embed.MapGet("/origins", async (IIntegrationService integrations, CancellationToken ct) =>
        {
            var result = await integrations.ListEmbedOriginsAsync(ct);
            return result.IsSuccess ? Json(result.Value!.Select(PublicMapper.EmbedOrigin).ToList()) : PublicError(result.Error!);
        });

        embed.MapPost("/origins", async (HttpRequest http, IIntegrationService integrations, CancellationToken ct) =>
        {
            var (body, invalid) = await ReadAsync<PublicCreateEmbedOriginRequest>(http, ct);
            if (invalid is not null)
                return invalid;
            // Idempotente: o site já cadastrado volta com 200, não com erro.
            var result = await integrations.EnsureEmbedOriginAsync(new EmbedOriginRequest(body!.Origin), ct);
            if (!result.IsSuccess)
                return PublicError(result.Error!);
            http.HttpContext.Response.Headers.Location = $"{Prefix}/embed/origins/{result.Value!.Origin.Id}";
            return Json(PublicMapper.EmbedOrigin(result.Value.Origin), result.Value.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
        });

        // As sessões abertas nesse site param de carregar: o frame-ancestors é lido a cada requisição.
        embed.MapDelete("/origins/{id:guid}", async (Guid id, IIntegrationService integrations, CancellationToken ct) =>
            NoContent(await integrations.DeleteEmbedOriginAsync(id, ct)));

        embed.MapPost("/sessions", async (HttpRequest http, EmbedSessions sessions, CancellationToken ct) =>
        {
            // Corpo vazio: todas as permissões, 60 minutos.
            PublicCreateEmbedSessionRequest? body = new(null, null, null, null, null);
            if (http.ContentLength > 0 || http.HasJsonContentType())
            {
                (body, var invalid) = await ReadAsync<PublicCreateEmbedSessionRequest>(http, ct);
                if (invalid is not null)
                    return invalid;
            }
            var keyId = Guid.Parse(http.HttpContext.User.FindFirst(ApiKeyAuthenticationHandler.KeyIdClaim)!.Value);
            var created = await sessions.CreateAsync(keyId, body!, ct);
            if (!created.IsSuccess)
                return PublicError(created.Error!);
            http.HttpContext.Response.Headers.Location = $"{Prefix}/embed/sessions/{created.Value!.Id}";
            return Json(created.Value, StatusCodes.Status201Created);
        });

        embed.MapDelete("/sessions/{id:guid}", async (Guid id, EmbedSessions sessions, CancellationToken ct) =>
        {
            var result = await sessions.RevokeAsync(id, ct);
            return result.IsSuccess ? TypedResults.NoContent() : PublicError(result.Error!);
        });

        // Qualquer outra rota sob o prefixo: 404 em JSON, não a página do site.
        g.MapFallback(() => ResultHttp.Problem(StatusCodes.Status404NotFound, "Rota inexistente na API pública. Confira a documentação.", "route_not_found"));
    }

    /// <summary>Chave válida, mas o plano atual não inclui a API (mudou de plano depois de criar a chave).</summary>
    internal static async ValueTask<object?> RequirePlanAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var tenant = http.RequestServices.GetRequiredService<ICurrentTenant>();
        var db = http.RequestServices.GetRequiredService<AppDbContext>();
        var planId = await db.Organizations.Where(o => o.Id == tenant.RequireOrganizationId()).Select(o => o.PlanId).SingleAsync(http.RequestAborted);
        return Domain.Billing.Plans.Get(planId).ApiAccess ? await next(ctx) : IntegrationErrors.NotInPlan().ToHttp();
    }

    /// <summary>
    /// Contrato na lixeira não aparece para a API (como para a tela), mas "não encontrado" faria o sistema do cliente
    /// achar que ele sumiu. O 404 vira <c>in_trash</c>, com a data em que foi para lá e a data em que será apagado de vez.
    /// </summary>
    internal static async ValueTask<object?> InTrashAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var result = await next(ctx);
        var http = ctx.HttpContext;
        if (result is not Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult { StatusCode: StatusCodes.Status404NotFound }
            || !Guid.TryParse(http.Request.RouteValues["id"]?.ToString(), out var id))
            return result;
        // Só o filtro da lixeira sai: o de organização (e de modo de teste) continua valendo.
        var db = http.RequestServices.GetRequiredService<AppDbContext>();
        var trashedAt = await db.Contracts.IgnoreQueryFilters([AppDbContext.Filters.Trash])
            .Where(c => c.Id == id && c.DeletedAt != null)
            .Select(c => c.DeletedAt)
            .SingleOrDefaultAsync(http.RequestAborted);
        if (trashedAt is not { } at)
            return result;
        return TypedResults.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "O contrato está na lixeira. Alguém da equipe pode restaurá-lo na tela até purgeAt; depois disso ele é apagado de vez.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "in_trash",
                ["trashedAt"] = at,
                ["purgeAt"] = at.AddDays(Domain.Contracts.Contract.TrashRetentionDays),
            });
    }

    internal static async ValueTask<object?> RequireLiveKeyAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next) =>
        ctx.HttpContext.RequestServices.GetRequiredService<ICurrentTenant>().IsTestMode
            ? ResultHttp.Problem(StatusCodes.Status403Forbidden,
                "O embed edita os templates de verdade e não tem modo de teste. Use uma chave de produção (ctr_…).", "live_mode_only")
            : await next(ctx);

    private static readonly Dictionary<string, SignatureEventType> SimulatedActions = new(StringComparer.Ordinal)
    {
        ["view"] = SignatureEventType.Viewed,
        ["sign"] = SignatureEventType.Signed,
        ["decline"] = SignatureEventType.Declined,
        ["delivery_failed"] = SignatureEventType.DeliveryFailed,
    };

    private static async Task<IResult> SimulateAsync(
        Guid id, Guid signerId, HttpRequest http, ICurrentTenant tenant, AppDbContext db,
        BackgroundProcessor processor, IContractService contracts, CancellationToken ct)
    {
        if (!tenant.IsTestMode)
            return ResultHttp.Problem(StatusCodes.Status403Forbidden,
                "A simulação só funciona com uma chave de teste (ctr_test_…). Contratos de verdade são assinados pelos signatários.", "test_mode_only");
        var (body, invalid) = await ReadAsync<PublicSimulateRequest>(http, ct);
        if (invalid is not null)
            return invalid;
        if (body!.Action is not { } action || !SimulatedActions.TryGetValue(action.Trim(), out var type))
            return Invalid("action", $"Use um destes: {string.Join(", ", SimulatedActions.Keys)}.");
        if (body.Reason is { Length: > 300 })
            return Invalid("reason", "Use no máximo 300 caracteres.");

        // Com a chave de teste, o filtro global só deixa ver contratos de teste.
        var contract = await db.Contracts.AsNoTracking().Include(c => c.Signers).SingleOrDefaultAsync(c => c.Id == id, ct);
        if (contract is null)
            return ResultHttp.Problem(StatusCodes.Status404NotFound, "Contrato não encontrado.", "not_found");
        var signer = contract.Signers.SingleOrDefault(s => s.Id == signerId);
        if (signer is null)
            return ResultHttp.Problem(StatusCodes.Status404NotFound, "Signatário não encontrado.", "not_found");
        if (!contract.IsOpen)
            return ResultHttp.Problem(StatusCodes.Status409Conflict,
                "Só dá para simular em contratos enviados e ainda em aberto.", "contract_not_open");
        if (contract.AutentiqueDocumentId is null || signer.AutentiquePublicId is null)
            return ResultHttp.Problem(StatusCodes.Status409Conflict,
                "O contrato ainda está saindo para o provedor simulado (leva alguns segundos depois do envio). Tente de novo em instantes.",
                "not_delivered_yet");
        if (signer.Status is SignerStatus.Signed or SignerStatus.Declined)
            return ResultHttp.Problem(StatusCodes.Status409Conflict,
                $"{signer.Name} já {(signer.Status == SignerStatus.Signed ? "assinou" : "recusou")}.", "signer_already_final");
        // Na ordem definida, o provedor só libera o link para quem é a vez: aqui também.
        if (type is SignatureEventType.Signed or SignatureEventType.Declined && contract.SigningMode == SigningMode.Sequential
            && contract.Signers.Any(s => s.SignOrder < signer.SignOrder && s.Status != SignerStatus.Signed))
            return ResultHttp.Problem(StatusCodes.Status409Conflict,
                $"A assinatura é em ordem e ainda não é a vez de {signer.Name}.", "not_signer_turn");

        var now = DateTimeOffset.UtcNow;
        var events = new List<SignatureEvent>
        {
            new($"sim-{Guid.NewGuid():N}", type, contract.AutentiqueDocumentId, signer.AutentiquePublicId,
                type == SignatureEventType.Declined ? body.Reason?.Trim() is { Length: > 0 } r ? r : "Recusa simulada" : null, now),
        };
        // Última assinatura: o provedor também avisa que o documento terminou.
        if (type == SignatureEventType.Signed && contract.Signers.All(s => s.Id == signerId || s.Status == SignerStatus.Signed))
            events.Add(new($"sim-{Guid.NewGuid():N}", SignatureEventType.DocumentFinished, contract.AutentiqueDocumentId, null, null, now.AddSeconds(1)));

        try
        {
            await processor.ApplySimulatedAsync(events, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // O worker mexeu no contrato no mesmo instante (o envio acabou de chegar ao provedor, por exemplo).
            return ResultHttp.Problem(StatusCodes.Status409Conflict, "O contrato mudou agora mesmo. Tente de novo.", "concurrent_update");
        }
        return Contract(await contracts.GetAsync(id, ct));
    }

    // ---------- Apoio ----------

    private static IResult Json<T>(T value, int status = StatusCodes.Status200OK) =>
        TypedResults.Json(value, PublicJson.Options, statusCode: status);

    private static IResult NoContent(Result result) => result.IsSuccess ? TypedResults.NoContent() : PublicError(result.Error!);

    private static IResult Contract(Result<ContractDetail> result, int status = StatusCodes.Status200OK) =>
        result.IsSuccess ? Json(PublicMapper.Contract(result.Value!), status) : PublicError(result.Error!);

    private static async Task<IResult> File(IContractService contracts, Guid id, bool signed, CancellationToken ct)
    {
        var result = await contracts.GetDocumentAsync(id, signed, ct);
        return result.IsSuccess ? TypedResults.Stream(result.Value!.Content, "application/pdf", result.Value.FileName) : PublicError(result.Error!);
    }

    private static string? IdempotencyKey(HttpRequest http)
    {
        var key = http.Headers["Idempotency-Key"].ToString().Trim();
        return key.Length == 0 ? null : key[..Math.Min(key.Length, 100)];
    }

    private static IResult Invalid(string field, string message) => Error.Validation(field, message).ToHttp();

    /// <summary>Os nomes dos campos com erro seguem o corpo da API pública (<c>variables.x</c>, não <c>variableValues.x</c>).</summary>
    private static IResult PublicError(Error e, Guid? contractId = null)
    {
        if (e.Kind == ErrorKind.Validation && e.Fields is { IsEmpty: false } fields)
        {
            var renamed = new ValidationErrors();
            foreach (var (field, messages) in fields.ToDictionary())
                foreach (var message in messages)
                    renamed.Add(field.StartsWith("variableValues", StringComparison.Ordinal) ? "variables" + field["variableValues".Length..] : field, message);
            e = e with { Fields = renamed };
        }
        if (contractId is null)
            return e.ToHttp();
        // Criado, mas não enviado (sem cota, por exemplo): o cliente sabe qual rascunho enviar depois.
        var http = e.ToHttp();
        return http is Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult problem
            ? TypedResults.Problem(problem.ProblemDetails.Detail, null, problem.StatusCode, problem.ProblemDetails.Title, null,
                new Dictionary<string, object?>(problem.ProblemDetails.Extensions) { ["contractId"] = contractId })
            : http;
    }

    private static async Task<(T? Value, IResult? Error)> ReadAsync<T>(HttpRequest request, CancellationToken ct) where T : class
    {
        // O Kestrel também barra pelo metadado da rota; aqui a resposta sai em JSON, com código.
        if (request.ContentLength > MaxBodyBytes)
            return (null, TooLarge());
        if (!request.HasJsonContentType())
            return (null, ResultHttp.Problem(StatusCodes.Status415UnsupportedMediaType,
                "Envie o corpo em JSON, com o cabeçalho Content-Type: application/json.", "unsupported_media_type"));
        try
        {
            var value = await JsonSerializer.DeserializeAsync<T>(request.Body, PublicJson.Options, ct);
            return value is null
                ? (null, ResultHttp.Problem(StatusCodes.Status400BadRequest, "O corpo da requisição está vazio.", "invalid_json"))
                : (value, null);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, TooLarge());
        }
        catch (JsonException e)
        {
            return (null, InvalidJson(e));
        }
    }

    /// <summary>O JSON do campo <c>data</c>, no envio com arquivo.</summary>
    private static (T? Value, IResult? Error) ParseData<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return (null, Invalid("data", "Envie os dados do contrato em JSON, no campo data."));
        if (json.Length > MaxBodyBytes)
            return (null, TooLarge());
        try
        {
            return JsonSerializer.Deserialize<T>(json, PublicJson.Options) is { } value
                ? (value, null)
                : (null, Invalid("data", "Envie os dados do contrato em JSON, no campo data."));
        }
        catch (JsonException e)
        {
            return (null, InvalidJson(e));
        }
    }

    private static IResult InvalidJson(JsonException e)
    {
        var where = string.IsNullOrEmpty(e.Path) || e.Path == "$" ? "" : $" Confira o campo {e.Path.TrimStart('$', '.')}.";
        return ResultHttp.Problem(StatusCodes.Status400BadRequest, $"JSON inválido.{where}", "invalid_json");
    }

    private static IResult TooLarge() => ResultHttp.Problem(StatusCodes.Status413PayloadTooLarge,
        $"O corpo da requisição passou do limite de {MaxBodyBytes / 1024} KB.", "payload_too_large");

    private static T? ParseEnum<T>(string value) where T : struct, Enum =>
        Enum.GetValues<T>().Cast<T?>().FirstOrDefault(v => PublicJson.Snake(v!.Value.ToString()) == value.Trim().ToLowerInvariant());
}

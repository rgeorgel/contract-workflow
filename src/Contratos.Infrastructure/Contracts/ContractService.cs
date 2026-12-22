using System.Security.Cryptography;
using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Application.Signatures;
using Contratos.Application.Storage;
using Contratos.Application.Templates;
using Contratos.Domain.Approvals;
using Contratos.Domain.Contracts;
using Contratos.Domain.Templates;
using Contratos.Infrastructure.Approvals;
using Contratos.Infrastructure.Billing;
using Contratos.Infrastructure.Contacts;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Contratos.Infrastructure.Signatures;
using Contratos.Infrastructure.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NpgsqlTypes;

namespace Contratos.Infrastructure.Contracts;

public sealed class ContractOptions
{
    public const string Section = "Contracts";
    /// <summary>Limite do PDF: 5 MB no plano gratuito da Autentique, 20 MB no profissional.</summary>
    public int MaxDocumentBytes { get; set; } = 20 * 1024 * 1024;
}

internal sealed class ContractService(
    AppDbContext db,
    ICurrentTenant tenant,
    DocumentRenderer renderer,
    IPdfRenderer pdf,
    IPdfInspector inspector,
    IFileStorage storage,
    SignatureProviders providers,
    TimeProvider clock,
    IOptions<ContractOptions> options,
    UsageMeter meter,
    ContactBook contacts,
    ContractTrash trash,
    ContractLabelRules labels,
    DepartmentScope departments,
    ILogger<ContractService> logger) : IContractService
{
    private static readonly Error NotFound = Error.NotFound("Contrato não encontrado.");
    private static readonly Error CannotEdit = Error.Forbidden("Seu perfil não permite alterar contratos.");

    /// <summary>No lugar do nome do template, na lista e na planilha.</summary>
    internal const string UploadedPdfLabel = "PDF enviado";

    // ---------- Leitura ----------

    public async Task<Paged<ContractListItem>> ListAsync(ContractListQuery q, CancellationToken ct)
    {
        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, 100);
        var query = Sorted(await FilteredAsync(q, ct), q.Sort);

        var total = await query.CountAsync(ct);
        var rows = await query
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(c => new
            {
                c.Id, c.Number, c.Title, c.Status, c.CreatedAt, c.SentAt, c.CompletedAt, c.SendError, c.ExternalReference,
                c.UpdatedAt, c.ExpiresAt, HasSigned = c.SignedDocumentKey != null, c.ApprovalStageId, c.ApprovalStageName, c.ApprovalStageKind,
                c.Tags, c.CustomFields, c.DepartmentId, IsUpload = c.TemplateVersionId == null,
                // Sem IgnoreQueryFilters aqui: no EF ele desliga os filtros da consulta INTEIRA,
                // inclusive o de organização dos contratos.
                TemplateName = db.TemplateVersions.Where(v => v.Id == c.TemplateVersionId)
                    .Join(db.Templates, v => v.TemplateId, t => t.Id, (v, t) => t.Name).FirstOrDefault(),
                Extra = c.AdditionalTemplateVersionIds.Count,
                Total = c.Signers.Count,
                Signed = c.Signers.Count(s => s.Status == SignerStatus.Signed),
            })
            .ToListAsync(ct);

        var now = clock.GetUtcNow();
        var departmentNames = rows.Any(r => r.DepartmentId is not null) ? await departments.NamesAsync(ct) : [];
        var items = rows.Select(r => new ContractListItem(
            r.Id, r.Number, r.Title, r.Status, r.IsUpload ? UploadedPdfLabel : (r.TemplateName ?? "—") + (r.Extra > 0 ? $" + {r.Extra}" : ""), r.Total, r.Signed, r.CreatedAt, r.SentAt, r.CompletedAt,
            r.SendError is not null,
            r.Status is ContractStatus.Sent or ContractStatus.PartiallySigned && r.SentAt is { } sent ? (int)(now - sent).TotalDays : null,
            r.ExternalReference, r.UpdatedAt, r.HasSigned, r.ExpiresAt,
            r.Status == ContractStatus.Draft ? r.ApprovalStageName : null,
            r.Status == ContractStatus.Draft ? r.ApprovalStageKind : null,
            r.Status == ContractStatus.Draft ? r.ApprovalStageId : null,
            r.Tags, r.CustomFields,
            r.DepartmentId, r.DepartmentId is { } d ? departmentNames.GetValueOrDefault(d) : null,
            r.IsUpload ? ContractSource.Upload : ContractSource.Template))
            .ToList();
        return new Paged<ContractListItem>(items, page, pageSize, total);
    }

    /// <summary>
    /// Ids de todos os contratos do filtro, na ordem da lista, até <paramref name="max"/>: o "selecionar todos" das
    /// ações em massa. <c>Truncated</c> diz que havia mais.
    /// </summary>
    public async Task<ContractIdList> ListIdsAsync(ContractListQuery q, int max, CancellationToken ct)
    {
        var query = Sorted(await FilteredAsync(q, ct), q.Sort);
        var total = await query.CountAsync(ct);
        var ids = await query.Select(c => c.Id).Take(max).ToListAsync(ct);
        return new ContractIdList(ids, total, total > ids.Count);
    }

    private async Task<IQueryable<Contract>> FilteredAsync(ContractListQuery q, CancellationToken ct)
    {
        // "Esperando você": quem aprova vê o contrato mesmo sendo de outro departamento (os ids já vêm conferidos).
        var mine = q.Approval?.Trim().ToLowerInvariant() == ApprovalFilters.Mine && tenant.UserId is { } me
            ? await ApprovalWorkflows.AwaitingAsync(db, me, tenant.Role, 1000, ct)
            : null;
        var query = mine is null
            ? db.Contracts.AsNoTracking()
            : db.Contracts.IgnoreQueryFilters([AppDbContext.Filters.Department]).AsNoTracking().Where(c => mine.Contains(c.Id));
        if (!string.IsNullOrWhiteSpace(q.Q))
            query = ApplySearch(query, q.Q.Trim());
        if (q.Status is { } status)
            query = query.Where(c => c.Status == status);
        if (q.TemplateId is { } templateId)
            // Qualquer documento do contrato (o principal ou um do envelope).
            query = query.Where(c => db.TemplateVersions.Any(v => v.TemplateId == templateId
                && (v.Id == c.TemplateVersionId || c.AdditionalTemplateVersionIds.Contains(v.Id))));
        if (q.CreatedBy is { } createdBy)
            query = query.Where(c => c.CreatedBy == createdBy);
        if (q.ContactId is { } contactId)
            query = query.Where(c => c.Signers.Any(s => s.ContactId == contactId));
        if (!string.IsNullOrWhiteSpace(q.ExternalReference))
        {
            var reference = q.ExternalReference.Trim();
            query = query.Where(c => c.ExternalReference == reference);
        }
        if (q.UpdatedFrom is { } updatedFrom)
            query = query.Where(c => c.UpdatedAt >= updatedFrom);
        switch (q.Approval?.Trim().ToLowerInvariant())
        {
            case ApprovalFilters.Review:
                query = query.Where(c => c.Status == ContractStatus.Draft && c.ApprovalStageKind == ApprovalStageKind.Review);
                break;
            case ApprovalFilters.Approved:
                query = query.Where(c => c.Status == ContractStatus.Draft && c.ApprovalStageKind == ApprovalStageKind.Approved);
                break;
            case ApprovalFilters.Mine when mine is null:
                query = query.Where(c => false);
                break;
        }
        switch (q.Department?.Trim().ToLowerInvariant())
        {
            case null or "":
                break;
            case ContractListQuery.NoDepartment:
                query = query.Where(c => c.DepartmentId == null);
                break;
            case var raw when Guid.TryParse(raw, out var departmentId):
                query = query.Where(c => c.DepartmentId == departmentId);
                break;
        }

        // A qual data From/To se aplicam: criação (padrão), envio ou conclusão.
        var dateField = q.DateField?.ToLowerInvariant();
        if (q.From is { } from)
        {
            var start = StartOfDayBrt(from);
            query = dateField switch
            {
                "completed" => query.Where(c => c.CompletedAt >= start),
                "sent" => query.Where(c => c.SentAt >= start),
                _ => query.Where(c => c.CreatedAt >= start),
            };
        }
        if (q.To is { } to)
        {
            var end = StartOfDayBrt(to.AddDays(1));
            query = dateField switch
            {
                "completed" => query.Where(c => c.CompletedAt < end),
                "sent" => query.Where(c => c.SentAt < end),
                _ => query.Where(c => c.CreatedAt < end),
            };
        }

        return await labels.FilterAsync(query, q, ct);
    }

    private static IQueryable<Contract> Sorted(IQueryable<Contract> query, string? sort) => sort switch
    {
        "created_asc" => query.OrderBy(c => c.CreatedAt),
        // Id como desempate: com a mesma hora, a paginação não pula nem repete contrato.
        "updated_asc" => query.OrderBy(c => c.UpdatedAt).ThenBy(c => c.Id),
        "title" => query.OrderBy(c => c.Title).ThenByDescending(c => c.CreatedAt),
        "number" => query.OrderByDescending(c => c.Number),
        "completed_desc" => query.OrderByDescending(c => c.CompletedAt).ThenByDescending(c => c.CreatedAt),
        _ => query.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id),
    };

    public async Task<Result<ContractDetail>> GetAsync(Guid id, CancellationToken ct)
    {
        var contract = await LoadAsync(id, ct);
        return contract is null ? NotFound : await DetailAsync(contract, ct);
    }

    public async Task<Result<IReadOnlyList<ContractEventDto>>> GetEventsAsync(Guid id, CancellationToken ct)
    {
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;

        var events = await db.ContractEvents.Where(e => e.ContractId == id)
            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id).ToListAsync(ct);
        var actorIds = events.Where(e => e.ActorUserId != null).Select(e => e.ActorUserId!.Value).Distinct().ToList();
        var actors = await db.Users.Where(u => actorIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);
        var signers = contract.Signers.ToDictionary(s => s.Id, s => s.Name);

        return events.Select(e => new ContractEventDto(
            e.Id, e.Type, e.OccurredAt,
            e.SignerId is { } sid ? signers.GetValueOrDefault(sid) ?? e.Payload.GetValueOrDefault("signerName") : null,
            e.ActorUserId is { } aid ? actors.GetValueOrDefault(aid) : null,
            e.Payload)).ToList();
    }

    public async Task<Result<FileResult>> GetDocumentAsync(Guid id, bool signed, CancellationToken ct)
    {
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        var key = signed ? contract.SignedDocumentKey : contract.DocumentKey;
        if (key is null)
            return Error.NotFound(signed ? "O PDF assinado ainda não está disponível."
                : contract.UploadedPdf is null ? "O PDF é gerado no envio." : "O PDF que vai para assinatura é fechado no envio.");
        var stream = await storage.OpenReadAsync(key, ct);
        if (stream is null)
            return Error.NotFound("Arquivo não encontrado no storage.");
        var name = $"contrato-{contract.Number:0000}{(signed ? "-assinado" : "")}.pdf";
        return new FileResult(stream, name);
    }

    public async Task<Result<string>> PreviewAsync(Guid id, CancellationToken ct)
    {
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (contract.UploadedPdf is not null)
            return Error.Conflict("Este contrato é um PDF enviado: não há documento para montar. Abra o arquivo.", "uploaded_pdf");
        return RenderDocument(contract, await DocumentsAsync(contract, ct));
    }

    // ---------- Lote ----------

    public const int MaxBulkRows = 100;

    private sealed record BulkDraft(string Title, Dictionary<string, string> Values, DateTimeOffset? ExpiresAt,
        SigningMode Mode, string? Message, List<SignerData> Signers);

    public async Task<Result<BulkContractsResult>> CreateBulkAsync(BulkContractsRequest req, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var orgId = tenant.RequireOrganizationId();
        var org = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
        if (!org.Plan.BulkSend)
            return Error.Forbidden(
                $"O envio em lote faz parte dos planos {string.Join(" e ", Domain.Billing.Plans.All.Where(p => p.BulkSend).Select(p => p.Name))}. Mude de plano em Configurações.",
                "bulk_not_in_plan");
        if (!req.DryRun && org.IsPaymentOverdue)
            return UsageMeter.PaymentOverdue("criar contratos");

        var rows = req.Rows ?? [];
        if (rows.Count == 0)
            return Error.Validation("rows", "A planilha não tem nenhuma linha de contrato.");
        if (rows.Count > MaxBulkRows)
            return Error.Validation("rows", $"Envie no máximo {MaxBulkRows} contratos por vez.");

        var template = await db.Templates.SingleOrDefaultAsync(t => t.Id == req.TemplateId, ct);
        if (template is null || !await departments.CanSeeTemplateAsync(template, ct))
            return Error.Validation("templateId", "Escolha um template.");
        if (template.ArchivedAt is not null || template.CurrentVersionId is null)
            return Error.Validation("templateId", "Este template não tem versão publicada ativa.");
        var version = await db.TemplateVersions.SingleAsync(v => v.Id == template.CurrentVersionId, ct);
        var department = await departments.DefaultForNewContractAsync(template.DepartmentId, ct);
        var today = ContractValidator.TodayInBrazil(clock.GetUtcNow());
        var userId = tenant.RequireUserId();

        var results = new List<BulkRowResult>();
        var drafts = new List<BulkDraft>();
        for (var i = 0; i < rows.Count; i++)
        {
            var (errors, draft) = ValidateRow(rows[i], version.Variables, version.Questionnaire, version.Id, org, userId, today);
            if (draft is not null)
                drafts.Add(draft);
            results.Add(new BulkRowResult(i + 1, null, null, errors.ToDictionary()));
        }

        var valid = results.Count(r => r.Errors.Count == 0);
        if (req.DryRun || valid < rows.Count)
            return new BulkContractsResult(rows.Count, valid, false, results);

        // Tudo certo: cria os rascunhos numa transação só (números sequenciais, sem buracos).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var created = new List<Contract>();
        foreach (var d in drafts)
        {
            var contract = new Contract(orgId, await NextNumberAsync(orgId, ct), d.Title, version.Id, d.Message, userId);
            contract.SetDepartment(department);
            contract.UpdateDraft(d.Title, d.Values, d.ExpiresAt, d.Mode, d.Message);
            foreach (var signer in d.Signers)
                contract.AddSigner(signer);
            await contacts.LinkExistingAsync(contract.Signers, ct);
            db.Contracts.Add(contract);
            db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.Created, actorUserId: userId,
                payload: new() { ["template"] = template.Name, ["bulk"] = "true" }));
            created.Add(contract);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        foreach (var c in created)
            await RefreshSearchAsync(c.Id, ct);

        return new BulkContractsResult(rows.Count, valid, true,
            results.Select((r, i) => r with { ContractId = created[i].Id, Number = created[i].Number }).ToList());
    }

    /// <summary>Confere uma linha inteira (dados, variáveis obrigatórias, signatários e canais do plano) sem gravar nada.</summary>
    /// <param name="questionnaire">Do template ou do envelope, no questionário guiado: só as perguntas que aparecem com as respostas da linha contam.</param>
    private static (ValidationErrors Errors, BulkDraft? Draft) ValidateRow(
        BulkContractRow row, IReadOnlyList<TemplateVariable> variables, Questionnaire? questionnaire, Guid versionId,
        Domain.Organizations.Organization org, Guid userId, DateOnly today)
    {
        var mode = row.SigningMode ?? SigningMode.Parallel;
        var errors = ContractValidator.ValidateDraft(
            new UpdateContractRequest(row.Title, row.VariableValues, row.ExpiresAt, mode, row.Message), variables, today, questionnaire);
        var values = ContractValidator.CleanValues(row.VariableValues, variables, questionnaire);
        var active = questionnaire?.ActiveKeys(variables, values);
        foreach (var v in variables.Where(v => v.Required && !values.ContainsKey(v.Key) && (active is null || active.Contains(v.Key))))
            errors.Add($"variableValues.{v.Key}", $"Preencha “{v.Label}”.");

        // Signatários: validados um a um contra os anteriores da mesma linha (e-mail repetido etc.).
        var probe = new Contract(org.Id, 0, "lote", versionId, null, userId);
        var signers = row.Signers ?? [];
        if (signers.Count == 0)
            errors.Add("signers", "Adicione ao menos um signatário.");
        if (signers.Count > Contract.MaxSigners)
            errors.Add("signers", $"Um contrato tem no máximo {Contract.MaxSigners} signatários.");
        var data = new List<SignerData>();
        for (var j = 0; j < signers.Count && j < Contract.MaxSigners; j++)
        {
            var s = signers[j];
            var signerErrors = ContractValidator.ValidateSigner(s, probe.Signers);
            var method = s.DeliveryMethod ?? DeliveryMethod.Email;
            if (Enum.IsDefined(method) && !org.Plan.Allows(method))
                signerErrors.Add("deliveryMethod", UsageMeter.ChannelNotInPlan(org.Plan, method));
            if (!signerErrors.IsEmpty)
            {
                foreach (var (field, messages) in signerErrors.ToDictionary())
                    foreach (var message in messages)
                        errors.Add($"signers[{j}].{field}", message);
                continue;
            }
            var d = ToData(s, s.SignOrder ?? j + 1);
            probe.AddSigner(d);
            data.Add(d);
        }

        if (!errors.IsEmpty)
            return (errors, null);
        var expiresAt = row.ExpiresAt is { } date
            ? new DateTimeOffset(date.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.FromHours(-3)).ToUniversalTime()
            : (DateTimeOffset?)null;
        return (errors, new BulkDraft(row.Title!.Trim(), values, expiresAt, mode,
            string.IsNullOrWhiteSpace(row.Message) ? org.Settings.DefaultMessage : row.Message, data));
    }

    // ---------- Contrato completo (API pública) ----------

    public async Task<Result<CreatedContract>> CreateCompleteAsync(CompleteContractRequest req, string? idempotencyKey, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var orgId = tenant.RequireOrganizationId();

        // Mesma chave de antes: devolve o que foi criado na primeira vez (a rede caiu, o cliente repetiu).
        // Inclui a lixeira: a chave continua ocupada (índice único) enquanto o contrato não for apagado de vez.
        if (idempotencyKey is not null
            && await db.Contracts.IgnoreQueryFilters([AppDbContext.Filters.Trash]).Include(c => c.Signers)
                .SingleOrDefaultAsync(c => c.ApiIdempotencyKey == idempotencyKey, ct) is { } existing)
        {
            if (existing.IsInTrash)
                return Error.Conflict("O contrato criado com esta Idempotency-Key está na lixeira. Restaure-o ou use outra chave.", "in_trash");
            return SameDocumentSource(existing, req) ? new CreatedContract(await DetailAsync(existing, ct), true) : KeyReused;
        }

        var org = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
        // Modo de teste não cobra nada, então não para por pagamento atrasado.
        var test = tenant.IsTestMode;
        if (org.IsPaymentOverdue && !test)
            return UsageMeter.PaymentOverdue("criar contratos");

        // O documento: um template (com os do envelope) ou um PDF pronto, nunca os dois.
        Template? template = null;
        List<ResolvedDocument> extra = [];
        var versionIds = new List<Guid>();
        if (req.Pdf is not null)
        {
            if (req.TemplateId != Guid.Empty || req.AdditionalTemplateIds is { Count: > 0 })
                return Error.Validation("templateId", "Envie um template ou um arquivo PDF, não os dois.");
            if (req.Row.VariableValues is { Count: > 0 })
                return Error.Validation("variableValues", "Um PDF pronto não tem variáveis para preencher.");
        }
        else
        {
            template = req.TemplateId == Guid.Empty ? null : await db.Templates.SingleOrDefaultAsync(t => t.Id == req.TemplateId, ct);
            if (template is null || !await departments.CanSeeTemplateAsync(template, ct))
                return Error.Validation("templateId", "Template não encontrado.");
            if (template.ArchivedAt is not null || template.CurrentVersionId is null)
                return Error.Validation("templateId", "Este template não tem versão publicada ativa.");
            var resolved = await ResolveDocumentsAsync(req.AdditionalTemplateIds ?? [], [], "additionalTemplateIds", template.Id, ct);
            if (!resolved.IsSuccess)
                return resolved.Error!;
            extra = resolved.Value!;
            versionIds.Add(template.CurrentVersionId.Value);
            versionIds.AddRange(extra.Select(d => d.VersionId));
        }
        var versions = await VersionsAsync(versionIds, ct);

        var row = req.Row with { Title = string.IsNullOrWhiteSpace(req.Row.Title) ? template?.Name ?? TitleFromFile(req.Pdf!.FileName) : req.Row.Title };
        var userId = tenant.RequireUserId();
        var (errors, draft) = ValidateRow(row, Envelope.Variables(versions), Envelope.Questionnaire(versions), versionIds.FirstOrDefault(), org, userId,
            ContractValidator.TodayInBrazil(clock.GetUtcNow()));
        if (req.ExternalReference is { Length: > Contract.ExternalReferenceMaxLength })
            errors.Add("externalReference", $"Use no máximo {Contract.ExternalReferenceMaxLength} caracteres.");
        var labelled = await labels.PrepareAsync([], new Dictionary<string, string>(), req.Tags, req.CustomFields, ct);
        errors.Merge(labelled.Errors);
        if (await departments.CheckChoiceAsync(req.DepartmentId, ct) is { } departmentError)
            errors.Add("departmentId", departmentError);
        if (draft is null || !errors.IsEmpty)
            return Error.Validation(errors);

        // O arquivo vai para o storage antes da transação: ela trava o contador da organização.
        var contractId = Guid.CreateVersion7();
        UploadedPdf? uploaded = null;
        if (req.Pdf is not null)
        {
            var stored = await StorePdfAsync(req.Pdf, orgId, contractId, ct);
            if (!stored.IsSuccess)
                return stored.Error!;
            uploaded = stored.Value!;
        }
        var saved = false;
        Contract contract;
        try
        {
            // Numa transação: se a gravação falhar, o número do contrato não fica pulado.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var number = await NextNumberAsync(orgId, ct, test);
            contract = uploaded is null
                ? new Contract(orgId, number, draft.Title, versionIds[0], draft.Message, userId)
                : Contract.FromPdf(contractId, orgId, number, draft.Title, uploaded, draft.Message, userId);
            if (test)
                contract.MarkAsTest();
            if (uploaded is null)
                contract.SetDocuments(versionIds);
            contract.UpdateDraft(draft.Title, draft.Values, draft.ExpiresAt, draft.Mode, draft.Message);
            foreach (var signer in draft.Signers)
                contract.AddSigner(signer);
            await contacts.LinkExistingAsync(contract.Signers, ct);
            contract.SetIntegration(req.ExternalReference, idempotencyKey);
            contract.SetLabels(labelled.Tags, labelled.CustomFields);
            contract.SetDepartment(req.DepartmentId ?? await departments.DefaultForNewContractAsync(template?.DepartmentId, ct));
            db.Contracts.Add(contract);
            db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.Created, actorUserId: userId,
                payload: uploaded is null ? CreatedPayload(template!.Name, extra) : PdfPayload(uploaded)));
            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                saved = true;
            }
            catch (DbUpdateException e) when (idempotencyKey is not null && e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
            {
                // Duas chamadas com a mesma chave ao mesmo tempo: a outra criou primeiro.
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                var winner = await db.Contracts.Include(c => c.Signers).SingleAsync(c => c.ApiIdempotencyKey == idempotencyKey, ct);
                return SameDocumentSource(winner, req) ? new CreatedContract(await DetailAsync(winner, ct), true) : KeyReused;
            }
        }
        finally
        {
            if (!saved && uploaded is not null)
                await DiscardPdfAsync(uploaded.Key);
        }
        await RefreshSearchAsync(contract.Id, ct);
        var detail = await DetailAsync(contract, ct);
        // A busca regravou a linha (nova versão): quem enviar em seguida, na mesma requisição, carrega de novo.
        db.ChangeTracker.Clear();
        return new CreatedContract(detail, false);
    }

    // ---------- Rascunho ----------

    public async Task<Result<ContractDetail>> CreateAsync(CreateContractRequest req, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;

        if (await meter.CheckNotOverdueAsync(tenant.RequireOrganizationId(), "criar contratos", ct) is { } overdue)
            return overdue;
        var template = await db.Templates.SingleOrDefaultAsync(t => t.Id == req.TemplateId, ct);
        if (template is null || !await departments.CanSeeTemplateAsync(template, ct))
            return Error.Validation("templateId", "Escolha um template.");
        if (template.ArchivedAt is not null || template.CurrentVersionId is null)
            return Error.Validation("templateId", "Este template não tem versão publicada ativa.");
        if (await departments.CheckChoiceAsync(req.DepartmentId, ct) is { } departmentError)
            return Error.Validation("departmentId", departmentError);

        var title = string.IsNullOrWhiteSpace(req.Title) ? template.Name : req.Title.Trim();
        if (title.Length > Contract.TitleMaxLength)
            return Error.Validation("title", $"Use no máximo {Contract.TitleMaxLength} caracteres.");
        var extra = await ResolveDocumentsAsync(req.AdditionalTemplateIds ?? [], [], "additionalTemplateIds", template.Id, ct);
        if (!extra.IsSuccess)
            return extra.Error!;

        var orgId = tenant.RequireOrganizationId();
        var org = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
        var number = await NextNumberAsync(orgId, ct);

        var contract = new Contract(orgId, number, title, template.CurrentVersionId.Value, org.Settings.DefaultMessage, tenant.RequireUserId());
        contract.SetDepartment(req.DepartmentId);
        if (extra.Value!.Count > 0)
            contract.SetDocuments([template.CurrentVersionId.Value, .. extra.Value.Select(d => d.VersionId)]);
        db.Contracts.Add(contract);
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.Created, actorUserId: tenant.UserId,
            payload: CreatedPayload(template.Name, extra.Value)));
        await db.SaveChangesAsync(ct);
        await RefreshSearchAsync(contract.Id, ct);
        return await DetailAsync(contract, ct);
    }

    // ---------- PDF enviado ----------

    public async Task<Result<ContractDetail>> CreateFromPdfAsync(CreatePdfContractRequest req, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var orgId = tenant.RequireOrganizationId();
        if (await meter.CheckNotOverdueAsync(orgId, "criar contratos", ct) is { } overdue)
            return overdue;
        if (await departments.CheckChoiceAsync(req.DepartmentId, ct) is { } departmentError)
            return Error.Validation("departmentId", departmentError);
        var title = string.IsNullOrWhiteSpace(req.Title) ? TitleFromFile(req.File.FileName) : req.Title.Trim();
        if (title.Length > Contract.TitleMaxLength)
            return Error.Validation("title", $"Use no máximo {Contract.TitleMaxLength} caracteres.");

        var id = Guid.CreateVersion7();
        var stored = await StorePdfAsync(req.File, orgId, id, ct);
        if (!stored.IsSuccess)
            return stored.Error!;
        var pdfFile = stored.Value!;

        Contract contract;
        var saved = false;
        try
        {
            var org = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            contract = Contract.FromPdf(id, orgId, await NextNumberAsync(orgId, ct), title, pdfFile, org.Settings.DefaultMessage, tenant.RequireUserId());
            contract.SetDepartment(req.DepartmentId);
            db.Contracts.Add(contract);
            db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.Created, actorUserId: tenant.UserId, payload: PdfPayload(pdfFile)));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            saved = true;
        }
        finally
        {
            if (!saved)
                await DiscardPdfAsync(pdfFile.Key);
        }
        await RefreshSearchAsync(contract.Id, ct);
        return await DetailAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> ReplacePdfAsync(Guid id, PdfFile file, CancellationToken ct)
    {
        var (contract, error) = await LoadEditableDraftAsync(id, ct);
        if (contract is null)
            return error!;
        if (contract.UploadedPdf is not { } before)
            return NotUploaded;
        var stored = await StorePdfAsync(file, contract.OrganizationId, contract.Id, ct);
        if (!stored.IsSuccess)
            return stored.Error!;

        contract.ReplacePdf(stored.Value!);
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.DocumentsChanged, actorUserId: tenant.UserId,
            payload: PdfPayload(stored.Value!)));
        var result = await SaveAndDetailAsync(contract, ct);
        // Sobra um arquivo só: o novo se gravou, o antigo se não. Numa exceção ficam os dois: pode ter falhado depois de
        // gravar, e apagar o errado perderia o documento (a exclusão do contrato limpa a pasta inteira).
        await DiscardPdfAsync(result.IsSuccess ? before.Key : stored.Value!.Key);
        return result;
    }

    public async Task<Result<FileResult>> GetPdfAsync(Guid id, CancellationToken ct)
    {
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (contract.UploadedPdf is not { } file)
            return Error.NotFound("Este contrato usa um template, não um PDF enviado.");
        return await storage.OpenReadAsync(file.Key, ct) is { } stream
            ? new FileResult(stream, file.FileName)
            : Error.NotFound("Arquivo não encontrado no storage.");
    }

    public async Task<Result<ContractDetail>> SetSignaturePlacesAsync(Guid id, SignaturePlacesRequest req, CancellationToken ct)
    {
        var (contract, error) = await LoadEditableDraftAsync(id, ct);
        if (contract is null)
            return error!;
        if (contract.UploadedPdf is not { } file)
            return NotUploaded;
        var places = req.Places ?? [];
        if (places.Count > Contract.MaxSignaturePlaces)
            return Error.Validation("places", $"Marque no máximo {Contract.MaxSignaturePlaces} lugares.");
        if (places.Any(p => contract.Signers.All(s => s.Id != p.SignerId)))
            return Error.Validation("places", "Um dos lugares é de alguém que não está mais entre os signatários. Recarregue a página.");
        if (places.Any(p => p.Page < 1 || p.Page > file.Pages || p.X is < 0 or > 100 || p.Y is < 0 or > 100))
            return Error.Validation("places", "Um dos lugares está fora do documento.");

        contract.SetSignaturePlaces(places.Select(p => p with { X = Math.Round(p.X, 2), Y = Math.Round(p.Y, 2) }).ToList(), req.InitialsOnEveryPage);
        return await SaveAndDetailAsync(contract, ct);
    }

    private static readonly Error NotUploaded = Error.Conflict("Este contrato usa um template, não um PDF enviado.", "not_uploaded_pdf");
    private static readonly Error KeyReused = Error.Conflict(
        "Esta Idempotency-Key já foi usada para criar um contrato com outro documento. Use uma chave nova.", "idempotency_key_reused");

    /// <summary>
    /// A chave repetida é mesmo o mesmo pedido? Devolver o contrato de outro arquivo faria o cliente mandar para
    /// assinatura um documento achando que é outro.
    /// </summary>
    private static bool SameDocumentSource(Contract existing, CompleteContractRequest req) =>
        existing.UploadedPdf?.Sha256 == (req.Pdf is null ? null : Sha256Of(req.Pdf.Content));

    private static string Sha256Of(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    /// <summary>Confere o arquivo e guarda. Quem chama descarta se não conseguir gravar o contrato.</summary>
    private async Task<Result<UploadedPdf>> StorePdfAsync(PdfFile file, Guid organizationId, Guid contractId, CancellationToken ct)
    {
        if (file.Content.Length > options.Value.MaxDocumentBytes)
            return Error.Validation("file", $"O PDF passou do limite de {options.Value.MaxDocumentBytes / 1024 / 1024} MB.");
        var info = inspector.Inspect(file.Content);
        if (!info.IsSuccess)
            return info.Error!;
        var key = StorageKeys.Uploaded(organizationId, contractId);
        using (var stream = new MemoryStream(file.Content, writable: false))
            await storage.PutAsync(key, stream, "application/pdf", ct);
        return new UploadedPdf(key, CleanFileName(file.FileName), info.Value!.Pages, file.Content.Length, Sha256Of(file.Content), info.Value.HasDigitalSignature);
    }

    /// <summary>Limpeza de arquivo sem dono: não falha o pedido (nem é cancelada com ele), só fica no log.</summary>
    private async Task DiscardPdfAsync(string key)
    {
        try
        {
            await storage.DeletePrefixAsync(key, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "PDF sem uso ficou no storage: {Key}", key);
        }
    }

    /// <summary>Só o nome, sem caminho nem caracteres de controle (ele volta em cabeçalho no download).</summary>
    private static string CleanFileName(string? raw)
    {
        var name = new string((raw ?? "").Split('/', '\\')[^1].Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (name.Length == 0)
            return "documento.pdf";
        return name.Length <= UploadedPdf.FileNameMaxLength ? name : name[..(UploadedPdf.FileNameMaxLength - 4)] + ".pdf";
    }

    /// <summary>"Contrato_aluguel.pdf" → "Contrato aluguel".</summary>
    private static string TitleFromFile(string? fileName)
    {
        var name = CleanFileName(fileName);
        if (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        name = name.Replace('_', ' ').Trim();
        return name.Length < 2 ? "Documento" : name;
    }

    private static Dictionary<string, string?> PdfPayload(UploadedPdf file) => new() { ["file"] = file.FileName };

    // ---------- Edição do rascunho ----------

    public async Task<Result<ContractDetail>> UpdateAsync(Guid id, UpdateContractRequest req, uint? expectedRowVersion, CancellationToken ct)
    {
        var (contract, error) = await LoadEditableDraftAsync(id, ct);
        if (contract is null)
            return error!;

        var documents = await DocumentsAsync(contract, ct);
        var variables = Envelope.Variables(documents);
        var questionnaire = Envelope.Questionnaire(documents);
        var errors = ContractValidator.ValidateDraft(req, variables, ContractValidator.TodayInBrazil(clock.GetUtcNow()), questionnaire);
        if (!errors.IsEmpty)
            return Error.Validation(errors);

        if (expectedRowVersion is { } expected)
            db.Entry(contract).Property(c => c.RowVersion).OriginalValue = expected;

        // Do questionário guiado, ficam só as respostas das perguntas que aparecem.
        var values = ContractValidator.CleanValues(req.VariableValues, variables, questionnaire);
        // Expira ao fim do dia escolhido (horário de Brasília).
        var expiresAt = req.ExpiresAt is { } date
            ? new DateTimeOffset(date.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.FromHours(-3)).ToUniversalTime()
            : (DateTimeOffset?)null;

        contract.UpdateDraft(req.Title!, values, expiresAt, req.SigningMode ?? contract.SigningMode, req.Message);
        return await SaveAndDetailAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> UpdateLabelsAsync(Guid id, UpdateLabelsRequest req, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;

        var prepared = await labels.PrepareAsync(contract.Tags, contract.CustomFields, req.Tags, req.CustomFields, ct);
        if (!prepared.Errors.IsEmpty)
            return Error.Validation(prepared.Errors);
        if (!contract.SetLabels(prepared.Tags, prepared.CustomFields))
            return await DetailAsync(contract, ct);
        if (prepared.Event is { } payload)
            db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.LabelsChanged, actorUserId: tenant.UserId, payload: payload));
        return await SaveAndDetailAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> SetDepartmentAsync(Guid id, SetContractDepartmentRequest req, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (await departments.CheckChoiceAsync(req.DepartmentId, ct) is { } error)
            return Error.Validation("departmentId", error);

        var before = contract.DepartmentId;
        if (!contract.SetDepartment(req.DepartmentId))
            return await DetailAsync(contract, ct);
        var names = await departments.NamesAsync(ct);
        string NameOf(Guid? d) => d is { } x ? names.GetValueOrDefault(x) ?? "" : "";
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.DepartmentChanged, actorUserId: tenant.UserId,
            payload: new() { ["from"] = NameOf(before), ["to"] = NameOf(req.DepartmentId) }));
        // Editor só escolhe um dos próprios departamentos: quem mudou continua vendo o contrato.
        return await SaveAndDetailAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> SetDocumentsAsync(Guid id, SetDocumentsRequest req, CancellationToken ct)
    {
        var (contract, error) = await LoadEditableDraftAsync(id, ct);
        if (contract is null)
            return error!;
        if (contract.UploadedPdf is not null)
            return Error.Conflict("Um contrato de PDF enviado não usa templates. Para trocar o documento, envie outro arquivo.", "uploaded_pdf");

        var current = await DocumentsAsync(contract, ct);
        var resolved = await ResolveDocumentsAsync(req.TemplateIds ?? [], current, "templateIds", null, ct);
        if (!resolved.IsSuccess)
            return resolved.Error!;
        var documents = resolved.Value!;
        if (documents.Count == 0)
            return Error.Validation("templateIds", "O contrato precisa de ao menos um documento.");
        var versionIds = documents.Select(d => d.VersionId).ToList();
        if (versionIds.SequenceEqual(contract.DocumentVersionIds))
            return await DetailAsync(contract, ct);

        contract.SetDocuments(versionIds);
        var versions = await VersionsAsync(versionIds, ct);
        var variables = Envelope.Variables(versions);
        // Fica o que os documentos novos usam (e, no questionário guiado, o que as perguntas visíveis pedem).
        IReadOnlySet<string> keys = Envelope.Questionnaire(versions) is { } questionnaire
            ? questionnaire.ActiveKeys(variables, contract.VariableValues)
            : variables.Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        contract.KeepValuesFor(keys);
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.DocumentsChanged, actorUserId: tenant.UserId,
            payload: new() { ["documents"] = string.Join(" + ", documents.Select(d => d.Name)) }));
        return await SaveAndDetailAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> AddSignerAsync(Guid id, SignerRequest req, CancellationToken ct)
    {
        var (contract, error) = await LoadEditableDraftAsync(id, ct);
        if (contract is null)
            return error!;

        var errors = ContractValidator.ValidateSigner(req, contract.Signers);
        await CheckChannelAsync(req, errors, ct);
        await CheckContactAsync(req, errors, ct);
        if (!errors.IsEmpty)
            return Error.Validation(errors);
        if (contract.Signers.Count >= Contract.MaxSigners)
            return Error.Conflict($"Um contrato tem no máximo {Contract.MaxSigners} signatários.", "too_many_signers");

        var data = ToData(req, contract.Signers.Count == 0 ? 1 : contract.Signers.Max(s => s.SignOrder) + 1);
        var signer = contract.AddSigner(data);
        await contacts.SyncAsync(contract.OrganizationId, signer, req.ContactId, req.SaveContact == true, ct);
        db.ContractSigners.Add(signer);
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.SignerAdded, signer.Id, tenant.UserId,
            new() { ["signerName"] = signer.Name }));
        return await SaveAndDetailAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> UpdateSignerAsync(Guid id, Guid signerId, SignerRequest req, CancellationToken ct)
    {
        var (contract, error) = await LoadEditableDraftAsync(id, ct);
        if (contract is null)
            return error!;
        var current = contract.Signers.SingleOrDefault(s => s.Id == signerId);
        if (current is null)
            return Error.NotFound("Signatário não encontrado.");

        var errors = ContractValidator.ValidateSigner(req, contract.Signers.Where(s => s.Id != signerId));
        if (req.DeliveryMethod != current.DeliveryMethod)
            await CheckChannelAsync(req, errors, ct);
        await CheckContactAsync(req, errors, ct);
        if (!errors.IsEmpty)
            return Error.Validation(errors);

        contract.UpdateSigner(signerId, ToData(req, current.SignOrder));
        await contacts.SyncAsync(contract.OrganizationId, current, req.ContactId, req.SaveContact == true, ct);
        return await SaveAndDetailAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> RemoveSignerAsync(Guid id, Guid signerId, CancellationToken ct)
    {
        var (contract, error) = await LoadEditableDraftAsync(id, ct);
        if (contract is null)
            return error!;
        if (contract.Signers.All(s => s.Id != signerId))
            return Error.NotFound("Signatário não encontrado.");

        var removed = contract.RemoveSigner(signerId);
        db.ContractSigners.Remove(removed);
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.SignerRemoved, null, tenant.UserId,
            new() { ["signerName"] = removed.Name }));
        return await SaveAndDetailAsync(contract, ct);
    }

    // ---------- Envio e ciclo de vida ----------

    public async Task<Result<ContractDetail>> SendAsync(Guid id, string? idempotencyKey, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;

        if (!contract.IsDraft)
        {
            // Duplo clique com a mesma chave: responde como se fosse a primeira vez.
            if (idempotencyKey is not null && contract.SendIdempotencyKey == idempotencyKey)
                return await DetailAsync(contract, ct);
            return NotSendable(contract);
        }

        var documents = await DocumentsAsync(contract, ct);
        var errors = ContractValidator.ValidateSend(contract, Envelope.Variables(documents), clock.GetUtcNow(), Envelope.Questionnaire(documents));
        if (!errors.IsEmpty)
            return Error.Validation(errors, "Ainda falta algo para enviar.");

        // Plano: canais (pode ter mudado depois do rascunho) e cota, antes de gerar o PDF.
        var org = await db.Organizations.SingleAsync(o => o.Id == contract.OrganizationId, ct);
        if (org.IsPaymentOverdue && !contract.IsTest)
            return UsageMeter.PaymentOverdue("enviar contratos");

        // Aprovação: só sai daqui aprovado. Quem pode aprovar direto (o Admin, no fluxo padrão) aprova no próprio envio.
        var approval = await ApprovalStateAsync(contract, ct);
        if (approval is not null && approval.Stage.Kind != ApprovalStageKind.Approved && approval.AutoSend is null)
            return ApprovalRequired(approval);
        // A API pública envia direto, mas não passa por cima de uma análise que alguém pediu na tela: quem revisa decide.
        if (approval is null && tenant.ApiKeyId is not null && contract.ApprovalStageKind == ApprovalStageKind.Review)
            return Error.Conflict($"O contrato está em “{contract.ApprovalStageName}”, esperando aprovação na tela. "
                + "A API não pula essa etapa: envie depois que ele for aprovado.", "approval_required");
        var blocked = contract.Signers.Select(s => s.DeliveryMethod).Where(m => !org.Plan.Allows(m)).Distinct().ToList();
        if (blocked.Count > 0)
            return Error.Conflict(UsageMeter.ChannelNotInPlan(org.Plan, blocked[0]) + " Troque o canal dos signatários ou mude de plano.", "channel_not_in_plan");
        // Contrato de teste não gasta cota nem crédito (e envia mesmo sem saldo).
        if (!contract.IsTest && await meter.PrecheckSendAsync(org, ct) is { } noQuota)
            return noQuota;

        byte[] document;
        try
        {
            if (contract.UploadedPdf is { } uploaded)
            {
                if (await ReadPdfAsync(uploaded, ct) is not { } content)
                    return Error.Conflict("O arquivo PDF deste contrato não foi encontrado. Envie o arquivo de novo.", "pdf_failed");
                document = content;
            }
            else
                document = await pdf.RenderAsync(RenderDocument(contract, documents), ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            logger.LogError(e, "Falha ao gerar o PDF do contrato {ContractId}", contract.Id);
            return Error.Conflict("Não foi possível gerar o PDF agora. Tente de novo em instantes.", "pdf_failed");
        }
        if (document.Length > options.Value.MaxDocumentBytes)
            return Error.Validation("document", $"O PDF passou do limite de {options.Value.MaxDocumentBytes / 1024 / 1024} MB.");

        var key = StorageKeys.Original(contract.OrganizationId, contract.Id);
        using (var stream = new MemoryStream(document))
            await storage.PutAsync(key, stream, "application/pdf", ct);
        var sha = Sha256Of(document);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var consumed = contract.IsTest ? Result<UsageSource>.Ok(UsageSource.Plan) : await meter.ConsumeAsync(org, contract.Id, ct);
        if (!consumed.IsSuccess)
        {
            // Outro envio levou a última vaga entre a checagem e agora.
            await tx.RollbackAsync(ct);
            await storage.DeletePrefixAsync(key, ct);
            return consumed.Error!;
        }

        if (approval?.AutoSend is { } auto)
        {
            contract.MoveInApproval(approval.Flow, auto);
            db.ContractEvents.Add(ApprovalEvent(contract.Id, approval.Stage, approval.Flow.Stage(auto.To)!, auto, null));
        }
        contract.MarkSent(key, sha, idempotencyKey);
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.Sent, actorUserId: tenant.UserId,
            payload: new()
            {
                ["sha256"] = sha,
                ["signers"] = contract.Signers.Count.ToString(),
                ["documents"] = Math.Max(1, documents.Count).ToString(),
                ["usage"] = contract.IsTest ? "test" : consumed.Value == UsageSource.Credit ? "credit" : "plan",
            }));
        db.Enqueue(OutboxTypes.SendContract, new ContractMessage(contract.Id));

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Outra requisição enviou primeiro (duplo clique sem chave, outra aba). A transação desfaz o consumo.
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            var current = await LoadAsync(id, ct);
            return current is { IsDraft: false } && current.SendIdempotencyKey == idempotencyKey && idempotencyKey is not null
                ? await DetailAsync(current, ct)
                : NotSendable(current ?? contract);
        }
        return await DetailAsync(contract, ct);
    }

    private async Task<byte[]?> ReadPdfAsync(UploadedPdf file, CancellationToken ct)
    {
        await using var stream = await storage.OpenReadAsync(file.Key, ct);
        if (stream is null)
            return null;
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private static Error ApprovalRequired(ApprovalState approval)
    {
        if (approval.Stage.Kind == ApprovalStageKind.Review)
            return Error.Conflict($"O contrato está em “{approval.Stage.Name}” e precisa ser aprovado antes do envio.", "approval_required");
        var next = approval.Available.FirstOrDefault(t => approval.Flow.Stage(t.To)?.Kind != ApprovalStageKind.Start);
        return Error.Conflict(next is null
            ? "Este contrato precisa ser aprovado antes do envio, e seu perfil não pode pedir a aprovação. Fale com um Admin."
            : $"Este contrato precisa ser aprovado antes do envio. Use “{next.Name}”.", "approval_required");
    }

    // ---------- Aprovação ----------

    public async Task<Result<ContractDetail>> MoveApprovalAsync(Guid id, MoveApprovalRequest req, CancellationToken ct)
    {
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (!contract.IsDraft)
            return NotSendable(contract);
        var approval = await ApprovalStateAsync(contract, ct);
        if (approval is null)
            return Error.Conflict("O fluxo de aprovação está desligado. O contrato pode ser enviado direto.", "approval_off");

        var transition = req.TransitionId is null ? null : approval.Flow.Transition(req.TransitionId);
        if (transition is null || transition.From != approval.Stage.Id || approval.Flow.Stage(transition.To) is not { } target)
            return Error.Conflict("Esta ação não está mais disponível para o contrato. Recarregue a página.", "transition_unavailable");
        if (!approval.Available.Contains(transition))
            return Error.Forbidden(transition.BlockCreator && contract.CreatedBy == tenant.UserId
                ? "Quem criou o contrato não pode fazer esta ação."
                : "Seu usuário não pode fazer esta ação neste contrato.");

        var comment = string.IsNullOrWhiteSpace(req.Comment) ? null : req.Comment.Trim();
        if (comment is { Length: > Contract.MessageMaxLength })
            return Error.Validation("comment", $"Use no máximo {Contract.MessageMaxLength} caracteres.");
        if (transition.RequiresComment && comment is null)
            return Error.Validation("comment", "Escreva um comentário: ele vai junto com a ação.");

        // Sair do rascunho é pedir para alguém olhar: precisa estar completo, como no envio.
        if (approval.Stage.Kind == ApprovalStageKind.Start && target.Kind != ApprovalStageKind.Start)
        {
            var documents = await DocumentsAsync(contract, ct);
            var errors = ContractValidator.ValidateSend(contract, Envelope.Variables(documents), clock.GetUtcNow(), Envelope.Questionnaire(documents));
            if (!errors.IsEmpty)
                return Error.Validation(errors, "Ainda falta algo antes de pedir a aprovação.");
        }

        contract.MoveInApproval(approval.Flow, transition);
        db.ContractEvents.Add(ApprovalEvent(contract.Id, approval.Stage, target, transition, comment));
        db.Enqueue(OutboxTypes.ApprovalNotify, new ApprovalNotifyMessage(
            contract.Id, target.Id, target.Name, target.Kind, transition.Name, tenant.UserId, comment));
        return await SaveAndDetailAsync(contract, ct);
    }

    private ContractEvent ApprovalEvent(Guid contractId, ApprovalStage from, ApprovalStage to, ApprovalTransition transition, string? comment)
    {
        var payload = new Dictionary<string, string?>
        {
            ["transition"] = transition.Name,
            ["from"] = from.Name,
            ["to"] = to.Name,
            ["toKind"] = to.Kind.ToString(),
        };
        if (comment is not null)
            payload["comment"] = comment;
        return new ContractEvent(contractId, ContractEventTypes.ApprovalMoved, actorUserId: tenant.UserId, payload: payload);
    }

    /// <param name="Available">Ações do status atual que quem está vendo pode fazer.</param>
    /// <param name="AutoSend">Ação que leva direto a um aprovado, feita sozinha no envio (ex.: "Aprovar direto" do Admin).</param>
    private sealed record ApprovalState(ApprovalFlow Flow, ApprovalStage Stage, IReadOnlyList<ApprovalTransition> Available, ApprovalTransition? AutoSend);

    private (bool Active, ApprovalFlow Flow)? _workflow;
    /// <summary>Departamentos de quem está fazendo a requisição (carregados uma vez).</summary>
    private IReadOnlyCollection<Guid>? _departments;

    /// <summary>
    /// Onde o contrato está no fluxo e o que quem está vendo pode fazer. Nulo quando o fluxo não vale: desligado,
    /// contrato já enviado, ou chamada da API pública (a chave é criada por um Admin e envia direto).
    /// </summary>
    private async Task<ApprovalState?> ApprovalStateAsync(Contract c, CancellationToken ct)
    {
        if (!c.IsDraft || tenant.ApiKeyId is not null || tenant.UserId is not { } userId)
            return null;
        _workflow ??= await ApprovalWorkflows.CurrentAsync(db, c.OrganizationId, ct);
        if (!_workflow.Value.Active)
            return null;

        var flow = c.FlowFor(_workflow.Value.Flow);
        var stage = c.CurrentStage(flow);
        _departments ??= await ApprovalWorkflows.DepartmentsOfAsync(db, userId, ct);
        var available = flow.From(stage.Id)
            .Where(t => flow.Stage(t.To) is not null && ApprovalWorkflows.CanPerform(t, userId, tenant.Role, c.CreatedBy, _departments))
            .ToList();
        var auto = stage.Kind == ApprovalStageKind.Approved || !tenant.CanEditContracts()
            ? null
            : available.FirstOrDefault(t => flow.Stage(t.To)!.Kind == ApprovalStageKind.Approved && !t.RequiresComment);
        return new ApprovalState(flow, stage, available, auto);
    }

    private async Task<ContractApproval?> ApprovalDtoAsync(Contract c, ApprovalState? state, CancellationToken ct)
    {
        if (state is null)
            return null;
        static ApprovalStageDto Dto(ApprovalStage s) => new(s.Id, s.Name, s.Kind);

        var waiting = Array.Empty<string>() as IReadOnlyList<string>;
        if (state.Stage.Kind == ApprovalStageKind.Review)
        {
            var outgoing = state.Flow.From(state.Stage.Id).ToList();
            var ids = outgoing.SelectMany(t => t.UserIds).Distinct().ToList();
            var departmentIds = outgoing.SelectMany(t => t.Departments).Distinct().ToList();
            var names = ids.Count == 0
                ? new Dictionary<Guid, string>()
                : await db.Users.Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);
            if (departmentIds.Count > 0)
                foreach (var d in await db.Departments.Where(d => departmentIds.Contains(d.Id)).Select(d => new { d.Id, d.Name }).ToListAsync(ct))
                    names[d.Id] = d.Name;
            waiting = ApprovalWorkflows.DescribeActors(outgoing, names);
        }

        ApprovalComment? last = null;
        var lastMove = await db.ContractEvents.AsNoTracking()
            .Where(e => e.ContractId == c.Id && e.Type == ContractEventTypes.ApprovalMoved)
            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        if (lastMove?.Payload.GetValueOrDefault("comment") is { Length: > 0 } text)
        {
            var author = lastMove.ActorUserId is { } a ? await db.Users.Where(u => u.Id == a).Select(u => u.Name).SingleOrDefaultAsync(ct) : null;
            last = new ApprovalComment(text, author, lastMove.Payload.GetValueOrDefault("transition") ?? "", lastMove.OccurredAt);
        }

        return new ContractApproval(
            Dto(state.Stage),
            state.Flow.InFlowOrder().Select(Dto).ToList(),
            state.Available.Select(t => new ApprovalActionDto(t.Id, t.Name, Dto(state.Flow.Stage(t.To)!), t.RequiresComment)).ToList(),
            waiting, last);
    }

    /// <summary>Já saiu do rascunho: em andamento (já enviado) ou finalizado, inclusive cancelado sem nunca ter saído.</summary>
    private static Error NotSendable(Contract contract) => contract.IsFinal
        ? Error.Conflict("Este contrato já foi finalizado.", "already_final")
        : Error.Conflict("Este contrato já foi enviado.", "already_sent");

    public async Task<Result<ContractDetail>> ReturnToDraftAsync(Guid id, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        var documentKey = contract.DocumentKey;
        if (!contract.ReturnToDraft())
            return Error.Conflict("Só um contrato com erro no envio, que ainda não chegou ao provedor, volta para rascunho.", "cannot_return_to_draft");

        if (documentKey is not null)
            await storage.DeletePrefixAsync(documentKey, ct);
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.ReturnedToDraft, actorUserId: tenant.UserId));
        // Não chegou ao provedor: o envio não conta e o crédito, se foi um, volta.
        return await SaveWithRefundAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> RetrySendAsync(Guid id, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (contract.Status != ContractStatus.Sent || contract.AutentiqueDocumentId is not null || contract.SendError is null)
            return Error.Conflict("Não há envio com erro para repetir.", "nothing_to_retry");

        contract.ClearSendFailure();
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.SendRetried, actorUserId: tenant.UserId));
        db.Enqueue(OutboxTypes.SendContract, new ContractMessage(contract.Id));
        return await SaveAndDetailAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> CancelAsync(Guid id, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (!contract.Cancel())
            return Error.Conflict("Este contrato já foi finalizado.", "already_final");

        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.Cancelled, actorUserId: tenant.UserId));
        // A Autentique não tem "cancelar": o documento é removido lá, e o histórico fica aqui.
        if (contract.AutentiqueDocumentId is { } documentId)
        {
            db.Enqueue(OutboxTypes.DeleteProviderDocument, new ProviderDocumentMessage(documentId));
            return await SaveAndDetailAsync(contract, ct);
        }
        // Cancelado antes de chegar ao provedor (nada foi cobrado lá): devolve a cota ou o crédito.
        return await SaveWithRefundAsync(contract, ct);
    }

    public async Task<Result<ContractDetail>> ResendAsync(Guid id, Guid signerId, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        var signer = contract.Signers.SingleOrDefault(s => s.Id == signerId);
        if (signer is null)
            return Error.NotFound("Signatário não encontrado.");
        if (!contract.IsOpen || !signer.CanResend)
            return Error.Conflict("Não dá para reenviar o link para este signatário agora.", "cannot_resend");

        // Na hora, e não pela outbox: quem clicou precisa saber se a mensagem saiu. A Autentique recusa
        // reenviar um link que acabou de sair, e "Link reenviado" sem e-mail nenhum engana.
        try
        {
            if (!await providers.For(contract).ResendAsync([signer.AutentiquePublicId!], ct))
                return Error.Conflict(
                    $"O link foi enviado há pouco para {signer.Name}, e a Autentique ainda não permite reenviar. O link enviado continua valendo; tente de novo mais tarde.",
                    "resend_too_soon");
        }
        catch (SignatureProviderException e) when (e.Permanent)
        {
            return Error.Conflict($"A Autentique recusou o reenvio: {e.Message}", "cannot_resend");
        }
        catch (Exception e) when (e is SignatureProviderException or HttpRequestException
            || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Autentique fora do ar ou no limite de requisições: a outbox tenta de novo.
            logger.LogWarning(e, "Reenvio do contrato {ContractId} adiado para a outbox", contract.Id);
            db.Enqueue(OutboxTypes.ResendSignature, new ResendMessage(contract.Id, signer.Id));
        }

        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.LinkResent, signer.Id, tenant.UserId,
            new() { ["channel"] = signer.DeliveryMethod.ToString() }));
        return await SaveAndDetailAsync(contract, ct);
    }

    public async Task<Result> DeleteAsync(Guid id, bool alsoInProvider, CancellationToken ct)
    {
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (!CanDelete(contract))
            return Error.Forbidden("Só um Admin ou quem criou o contrato pode excluí-lo.");
        if (contract.IsOpen)
            return Error.Conflict("Cancele o contrato antes de mandá-lo para a lixeira: os links de assinatura ainda valem.", "cancel_first");

        contract.MoveToTrash(tenant.RequireUserId(), clock.GetUtcNow(), alsoInProvider);
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.MovedToTrash, actorUserId: tenant.UserId));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Error.Concurrency();
        }
        logger.LogInformation("Contrato {ContractId} na lixeira", contract.Id);
        return Result.Ok();
    }

    // ---------- Lixeira ----------

    /// <summary>Contratos na lixeira: o Admin vê todos; os outros, os que criaram ou mandaram para lá.</summary>
    public async Task<IReadOnlyList<TrashItem>> ListTrashAsync(CancellationToken ct)
    {
        var query = Trash().Where(c => c.DeletedAt != null);
        if (!tenant.IsAdmin())
        {
            var me = tenant.RequireUserId();
            query = query.Where(c => c.CreatedBy == me || c.DeletedBy == me);
        }
        var rows = await query.AsNoTracking()
            .OrderByDescending(c => c.DeletedAt)
            .Take(500)
            .Select(c => new
            {
                c.Id, c.Number, c.Title, c.Status, c.CreatedBy, DeletedAt = c.DeletedAt!.Value, c.DeletedBy, c.DeleteInProviderOnPurge,
                Sent = c.SentAt != null,
            })
            .ToListAsync(ct);
        var userIds = rows.Select(r => r.CreatedBy).Concat(rows.Where(r => r.DeletedBy != null).Select(r => r.DeletedBy!.Value)).Distinct().ToList();
        var names = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);
        return rows.Select(r => new TrashItem(
            r.Id, r.Number, r.Title, r.Status, r.DeletedAt, r.DeletedBy is { } by ? names.GetValueOrDefault(by) : null,
            names.GetValueOrDefault(r.CreatedBy), ContractTrash.PurgeAt(r.DeletedAt), r.DeleteInProviderOnPurge, r.Sent,
            tenant.IsAdmin() || r.CreatedBy == tenant.UserId)).ToList();
    }

    public async Task<Result<ContractDetail>> RestoreAsync(Guid id, CancellationToken ct)
    {
        var contract = await LoadTrashedAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (!CanDelete(contract))
            return Error.Forbidden("Só um Admin ou quem criou o contrato pode restaurá-lo.");
        contract.Restore();
        db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.RestoredFromTrash, actorUserId: tenant.UserId));
        return await SaveAndDetailAsync(contract, ct);
    }

    /// <summary>Apaga de vez um contrato da lixeira, sem esperar os 30 dias. Pede o número, como confirmação.</summary>
    public async Task<Result> PurgeAsync(Guid id, int confirmNumber, CancellationToken ct)
    {
        var contract = await LoadTrashedAsync(id, ct);
        if (contract is null)
            return NotFound;
        if (!CanDelete(contract))
            return Error.Forbidden("Só um Admin ou quem criou o contrato pode apagá-lo.");
        if (confirmNumber != contract.Number)
            return Error.Validation("confirmNumber", "Digite o número do contrato para confirmar.");
        await trash.PurgeAsync(db, contract, tenant.RequireUserId(), ct);
        return Result.Ok();
    }

    private bool CanDelete(Contract c) => tenant.IsAdmin() || c.CreatedBy == tenant.UserId;

    /// <summary>Só a lixeira: o filtro de organização (e de modo de teste) continua valendo.</summary>
    private IQueryable<Contract> Trash() => db.Contracts.IgnoreQueryFilters([AppDbContext.Filters.Trash]);

    private Task<Contract?> LoadTrashedAsync(Guid id, CancellationToken ct) =>
        Trash().Include(c => c.Signers).SingleOrDefaultAsync(c => c.Id == id && c.DeletedAt != null, ct);

    // ---------- Busca ----------

    /// <summary>
    /// Número exato, texto completo (título, valores, signatários; com prefixo e sem acento)
    /// ou trecho de nome/e-mail de signatário (trigram).
    /// </summary>
    private IQueryable<Contract> ApplySearch(IQueryable<Contract> query, string term)
    {
        var number = int.TryParse(term.TrimStart('#').TrimStart('0'), out var n) ? n : -1;
        var like = SearchText.Contains(term);
        var tsQuery = PrefixTsQuery(term);

        return tsQuery is null
            ? query.Where(c => c.Number == number
                || c.Signers.Any(s => EF.Functions.ILike(AppDbContext.ImmutableUnaccent(s.Name), like) || EF.Functions.ILike(s.Email!, like)))
            : query.Where(c => c.Number == number
                || EF.Property<NpgsqlTsVector>(c, Persistence.Configurations.ContractConfiguration.SearchVector)
                    .Matches(EF.Functions.ToTsQuery("pt_unaccent", tsQuery))
                || c.Signers.Any(s => EF.Functions.ILike(AppDbContext.ImmutableUnaccent(s.Name), like) || EF.Functions.ILike(s.Email!, like)));
    }

    /// <summary>"café aur" → "café:* &amp; aur:*". Só letras e números entram: nada de sintaxe de tsquery vinda do usuário.</summary>
    internal static string? PrefixTsQuery(string term)
    {
        var tokens = System.Text.RegularExpressions.Regex.Matches(term, @"[\p{L}\p{N}]+")
            .Select(m => m.Value).Where(t => t.Length > 0).Take(8).ToList();
        return tokens.Count == 0 ? null : string.Join(" & ", tokens.Select(t => $"{t}:*"));
    }

    /// <summary>Meia-noite em Brasília, em UTC (o Npgsql só grava timestamptz com offset zero).</summary>
    private static DateTimeOffset StartOfDayBrt(DateOnly date) =>
        new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(-3)).ToUniversalTime();

    /// <summary>search_vector é recalculado no banco, a partir do estado salvo de contrato e signatários.</summary>
    private Task RefreshSearchAsync(Guid contractId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT contracts_search_refresh({contractId})", ct);

    // ---------- Documentos (envelope) ----------

    private sealed record ResolvedDocument(Guid TemplateId, string Name, Guid VersionId);

    /// <summary>Versões dos documentos do contrato, na ordem do PDF (o principal primeiro).</summary>
    private Task<List<TemplateVersion>> DocumentsAsync(Contract c, CancellationToken ct) => VersionsAsync(c.DocumentVersionIds, ct);

    private async Task<List<TemplateVersion>> VersionsAsync(IReadOnlyList<Guid> versionIds, CancellationToken ct)
    {
        var ids = versionIds.ToList();
        var found = await db.TemplateVersions.Where(v => ids.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct);
        return ids.Select(id => found[id]).ToList();
    }

    /// <summary>
    /// Templates escolhidos → versões, na ordem. Quem já está no contrato (<paramref name="current"/>) mantém a versão
    /// que usava; quem entra agora usa a publicada. <paramref name="mainTemplateId"/>: o principal, que não pode repetir.
    /// </summary>
    private async Task<Result<List<ResolvedDocument>>> ResolveDocumentsAsync(IReadOnlyList<Guid> templateIds,
        IReadOnlyList<TemplateVersion> current, string field, Guid? mainTemplateId, CancellationToken ct)
    {
        var total = templateIds.Count + (mainTemplateId is null ? 0 : 1);
        if (total > Contract.MaxDocuments)
            return Error.Validation(field, $"Um envelope tem no máximo {Contract.MaxDocuments} documentos.");
        if (templateIds.Distinct().Count() != templateIds.Count || (mainTemplateId is { } main && templateIds.Contains(main)))
            return Error.Validation(field, "O mesmo template foi escolhido duas vezes.");

        var ids = templateIds.ToList();
        var templates = await (await departments.VisibleTemplatesAsync(db.Templates, ct))
            .Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
        var resolved = new List<ResolvedDocument>();
        foreach (var id in ids)
        {
            if (!templates.TryGetValue(id, out var t))
                return Error.Validation(field, "Template não encontrado.");
            if (current.FirstOrDefault(v => v.TemplateId == id) is { } kept)
            {
                resolved.Add(new ResolvedDocument(t.Id, t.Name, kept.Id));
                continue;
            }
            if (t.ArchivedAt is not null || t.CurrentVersionId is null)
                return Error.Validation(field, $"O template “{t.Name}” não tem versão publicada ativa.");
            resolved.Add(new ResolvedDocument(t.Id, t.Name, t.CurrentVersionId.Value));
        }
        return resolved;
    }

    /// <summary>O questionário do contrato para a tela (null quando é preenchido pelo formulário).</summary>
    private static ContractQuestionnaire? QuestionnaireDto(IReadOnlyList<TemplateVersion> versions) =>
        Envelope.Questionnaire(versions) is { } q ? new ContractQuestionnaire(q.Questions) : null;

    private string RenderDocument(Contract c, IReadOnlyList<TemplateVersion> documents) =>
        renderer.Render(c.Title, documents.Select(v => v.BodyHtml).ToList(), Envelope.Variables(documents), c.VariableValues);

    private static Dictionary<string, string?> CreatedPayload(string mainName, IReadOnlyList<ResolvedDocument> extra)
    {
        var payload = new Dictionary<string, string?> { ["template"] = mainName };
        if (extra.Count > 0)
            payload["documents"] = string.Join(" + ", [mainName, .. extra.Select(d => d.Name)]);
        return payload;
    }

    // ---------- Apoio ----------

    private async Task<Contract?> LoadAsync(Guid id, CancellationToken ct) =>
        await db.Contracts.Include(c => c.Signers).SingleOrDefaultAsync(c => c.Id == id, ct)
        ?? await LoadForApproverAsync(id, ct);

    /// <summary>
    /// Contrato de outro departamento que está em análise esperando uma ação de quem pede: o filtro de departamento
    /// o esconderia, mas quem aprova precisa abrir, ver o documento e agir. Null em qualquer outro caso.
    /// </summary>
    private async Task<Contract?> LoadForApproverAsync(Guid id, CancellationToken ct)
    {
        if (db.CurrentDepartmentScopedUserId is not { } me)
            return null;
        var contract = await db.Contracts.IgnoreQueryFilters([AppDbContext.Filters.Department]).Include(c => c.Signers)
            .SingleOrDefaultAsync(c => c.Id == id && c.Status == ContractStatus.Draft && c.ApprovalStageKind == ApprovalStageKind.Review, ct);
        if (contract?.ApprovalFlow is not { } flow || contract.ApprovalStageId is not { } stage)
            return null;
        var mine = await departments.MineAsync(ct);
        return flow.From(stage).Any(t => ApprovalWorkflows.CanPerform(t, me, tenant.Role, contract.CreatedBy, mine)) ? contract : null;
    }

    private async Task<(Contract?, Error?)> LoadEditableDraftAsync(Guid id, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return (null, CannotEdit);
        var contract = await LoadAsync(id, ct);
        if (contract is null)
            return (null, NotFound);
        if (!contract.IsDraft)
            return (null, Error.Conflict("O contrato já foi enviado e não pode mais ser alterado.", "not_draft"));
        if (contract.IsInApproval && await ApprovalStateAsync(contract, ct) is not null)
            return (null, Error.Conflict(
                $"O contrato está em “{contract.ApprovalStageName}” e não pode ser alterado. Para editar, ele precisa voltar para o rascunho.",
                "approval_locked"));
        return (contract, null);
    }

    private async Task<Result<ContractDetail>> SaveAndDetailAsync(Contract contract, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Error.Concurrency();
        }
        await RefreshSearchAsync(contract.Id, ct);
        return await DetailAsync(contract, ct);
    }

    private async Task<Result<ContractDetail>> SaveWithRefundAsync(Contract contract, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await meter.RefundAsync(contract.Id, ct);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(ct);
            return Error.Concurrency();
        }
        await RefreshSearchAsync(contract.Id, ct);
        return await DetailAsync(contract, ct);
    }

    private async Task CheckChannelAsync(SignerRequest req, ValidationErrors errors, CancellationToken ct)
    {
        var method = req.DeliveryMethod ?? DeliveryMethod.Email;
        var plan = await meter.PlanOfAsync(tenant.RequireOrganizationId(), ct);
        if (!plan.Allows(method))
            errors.Add("deliveryMethod", UsageMeter.ChannelNotInPlan(plan, method));
    }

    private async Task CheckContactAsync(SignerRequest req, ValidationErrors errors, CancellationToken ct)
    {
        if (req.ContactId is { } contactId && !await contacts.ExistsAsync(contactId, ct))
            errors.Add("contactId", "Este contato não está mais na agenda.");
    }

    /// <summary>Número sequencial por organização, sem buracos por concorrência (UPDATE ... RETURNING trava a linha).</summary>
    /// <summary>Próximo número da organização; os contratos de teste têm sequência própria (a de verdade não pula números).</summary>
    private async Task<int> NextNumberAsync(Guid organizationId, CancellationToken ct, bool test = false)
    {
        var numbers = test
            ? await db.Database
                .SqlQuery<int>($"UPDATE organizations SET test_contract_counter = test_contract_counter + 1 WHERE id = {organizationId} RETURNING test_contract_counter AS \"Value\"")
                .ToListAsync(ct)
            : await db.Database
                .SqlQuery<int>($"UPDATE organizations SET contract_counter = contract_counter + 1 WHERE id = {organizationId} RETURNING contract_counter AS \"Value\"")
                .ToListAsync(ct);
        return numbers.Single();
    }

    private static SignerData ToData(SignerRequest req, int defaultOrder) => new(
        req.Name!.Trim(), req.Email, ContractValidator.NormalizePhone(req.Phone) is { Length: > 0 } p ? p : null,
        req.Cpf, req.DeliveryMethod ?? DeliveryMethod.Email, req.Role, req.Action ?? SignerAction.Sign, req.SignOrder ?? defaultOrder);

    private async Task<ContractDetail> DetailAsync(Contract c, CancellationToken ct)
    {
        var versions = await DocumentsAsync(c, ct);
        var version = versions.FirstOrDefault();
        var templateIds = versions.Select(v => v.TemplateId).Distinct().ToList();
        var names = await db.Templates.Where(t => templateIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var createdBy = await db.Users.Where(u => u.Id == c.CreatedBy).Select(u => u.Name).SingleOrDefaultAsync(ct);

        var canEdit = tenant.CanEditContracts();
        var approval = await ApprovalStateAsync(c, ct);
        var locked = approval is not null && c.IsInApproval;
        var permissions = new ContractPermissions(
            CanEdit: canEdit && c.IsDraft && !locked,
            CanSend: canEdit && c.IsDraft
                && (approval is null || approval.Stage.Kind == ApprovalStageKind.Approved || approval.AutoSend is not null),
            CanCancel: canEdit && !c.IsFinal,
            CanDelete: CanDelete(c) && c.CanMoveToTrash,
            CanResend: canEdit && c.IsOpen,
            CanSimulate: canEdit && c.IsOpen && providers.For(c).Name == FakeSignatureProvider.ProviderName && c.AutentiqueDocumentId is not null,
            CanReturnToDraft: canEdit && c.CanReturnToDraft,
            CanEditLabels: canEdit,
            CanChangeDepartment: canEdit);

        return new ContractDetail(
            c.Id, c.Number, c.Title, c.Status, c.SigningMode, c.ExpiresAt, c.Message, c.VariableValues,
            version is null ? null : new ContractTemplateInfo(version.TemplateId, names.GetValueOrDefault(version.TemplateId) ?? "—", version.Id, version.Version,
                Envelope.Variables(versions), Envelope.SignerRoles(versions), QuestionnaireDto(versions)),
            c.Signers.OrderBy(s => s.SignOrder).ThenBy(s => s.Id).Select(s => new SignerDto(
                s.Id, s.Name, s.Email, s.Phone, s.Cpf, s.DeliveryMethod, s.Role, s.Action, s.SignOrder, s.Status, s.ShortLink,
                s.ViewedAt, s.SignedAt, s.DeclinedAt, s.DeclineReason, c.IsOpen && s.CanResend, s.ContactId)).ToList(),
            c.DocumentKey is not null, c.SignedDocumentKey is not null, c.DocumentSha256, c.SendError,
            createdBy, c.CreatedAt, c.UpdatedAt, c.SentAt, c.CompletedAt, c.CancelledAt, permissions, c.RowVersion, c.ExternalReference,
            await ApprovalDtoAsync(c, approval, ct),
            versions.Select(v => new ContractDocumentInfo(v.TemplateId, names.GetValueOrDefault(v.TemplateId) ?? "—", v.Id, v.Version)).ToList(),
            c.IsTest,
            await MySignerIdAsync(c, ct),
            c.IsDraft && c.ApprovalStageKind is { } kind ? new ApprovalStageDto(c.ApprovalStageId!, c.ApprovalStageName!, kind) : null,
            c.Tags, c.CustomFields,
            c.DepartmentId is { } departmentId
                ? new ContractDepartmentDto(departmentId, (await departments.NamesAsync(ct)).GetValueOrDefault(departmentId) ?? "—")
                : null,
            ContractPdfInfo.From(c));
    }

    /// <summary>O signatário que é quem está vendo (pelo e-mail) e já pode assinar.</summary>
    private async Task<Guid?> MySignerIdAsync(Contract c, CancellationToken ct)
    {
        if (!c.IsOpen || tenant.UserId is not { } me || tenant.IsTestMode)
            return null;
        var email = await db.Users.Where(u => u.Id == me).Select(u => u.Email).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(email))
            return null;
        return c.Signers
            .Where(s => string.Equals(s.Email, email.Trim(), StringComparison.OrdinalIgnoreCase) && c.IsTurnOf(s))
            .OrderBy(s => s.SignOrder)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefault();
    }
}

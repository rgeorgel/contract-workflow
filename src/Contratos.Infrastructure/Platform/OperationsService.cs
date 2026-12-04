using System.Globalization;
using System.Text.Json;
using Contratos.Application.Common;
using Contratos.Application.Platform;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Integrations;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Contratos.Infrastructure.Signatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contratos.Infrastructure.Platform;

/// <summary>
/// Painel de operação do portal super admin: filas (outbox, webhooks recebidos e entregues), contratos em
/// "Erro no envio", saldo do provedor, health checks e o worker. Junta tudo num retrato e lista os problemas
/// numa frase cada. O worker e o saldo são medidos na instância que responde; as filas, no banco (todas).
/// </summary>
internal sealed class OperationsService(
    AppDbContext db,
    BackgroundProcessor worker,
    ProviderBalanceMonitor balance,
    SignatureProviders providers,
    HealthCheckService health,
    PlatformAuditWriter audit,
    IOptions<WorkerOptions> workerOptions,
    TimeProvider clock,
    ILogger<OperationsService> logger) : IOperationsService
{
    /// <summary>Fila parada há mais que isso é problema (o worker roda a cada poucos segundos).</summary>
    public static readonly TimeSpan BacklogAfter = TimeSpan.FromMinutes(10);
    /// <summary>Sem rodada completa há mais que isso, o worker desta instância está travado ou caindo.</summary>
    public static readonly TimeSpan WorkerStalledAfter = TimeSpan.FromMinutes(5);
    /// <summary>Janela para "o provedor parou de mandar webhooks": envios nela e nenhum webhook recebido.</summary>
    public static readonly TimeSpan ProviderSilentAfter = TimeSpan.FromHours(72);
    public const int ProviderSilentMinSends = 3;
    private const int ListLimit = 20;

    private static readonly Dictionary<string, string> HealthLabels = new()
    {
        ["database"] = "Banco de dados",
        ["gotenberg"] = "Gotenberg (geração de PDF)",
        ["storage"] = "Storage S3",
        ["signature-balance"] = "Saldo no provedor de assinatura",
    };

    /// <summary>Tentativas até a mensagem do inbox desistir (mesma regra do processador).</summary>
    private int InboxMaxAttempts => workerOptions.Value.Delays.Length + 1;

    public async Task<OperationsDto> GetAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var day = now.AddDays(-1);
        var week = now.AddDays(-7);

        // ---------- Outbox ----------
        var outboxRows = await db.OutboxMessages.AsNoTracking()
            .Where(m => m.ProcessedAt == null || (m.ProcessedAt >= week && m.LastError != null))
            .Select(m => new { m.Type, m.Attempts, m.NextAttemptAt, m.ProcessedAt })
            .ToListAsync(ct);
        var outboxPending = outboxRows.Where(m => m.ProcessedAt is null).ToList();
        var outboxDue = outboxPending.Where(m => m.NextAttemptAt <= now).ToList();
        var outbox = new OpsQueue(
            outboxPending.Count, outboxDue.Count, outboxPending.Count(m => m.Attempts > 0),
            outboxDue.Count == 0 ? null : outboxDue.Min(m => m.NextAttemptAt),
            outboxRows.Count(m => m.ProcessedAt >= day), outboxRows.Count(m => m.ProcessedAt is not null));
        var byType = outboxRows.GroupBy(m => m.Type)
            .Select(g => new OpsTypeCount(g.Key, g.Count(m => m.ProcessedAt is null),
                g.Count(m => m.ProcessedAt is null && m.Attempts > 0), g.Count(m => m.ProcessedAt is not null)))
            .OrderByDescending(t => t.Pending).ThenByDescending(t => t.Failed7d).ThenBy(t => t.Type, StringComparer.Ordinal)
            .ToList();
        var failedMessages = await db.OutboxMessages.AsNoTracking()
            .Where(m => m.ProcessedAt >= week && m.LastError != null)
            .OrderByDescending(m => m.ProcessedAt).Take(ListLimit)
            .ToListAsync(ct);
        var owners = await ResolveOwnersAsync(failedMessages.Select(m => m.Payload), ct);
        var outboxFailures = failedMessages.Select(m =>
        {
            var owner = owners.GetValueOrDefault(m.Payload);
            return new OpsFailure(m.Id, m.Type, m.Attempts, m.LastError, m.ProcessedAt!.Value,
                owner?.OrganizationId, owner?.OrganizationName, owner?.Reference, CanRetryOutbox(m));
        }).ToList();

        // ---------- Contratos em "Erro no envio" ----------
        var sendErrorQuery = db.Contracts.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.Status == ContractStatus.Sent && c.SendError != null && !c.IsTest);
        var sendErrorCount = await sendErrorQuery.CountAsync(ct);
        var sendErrors = await sendErrorQuery
            .Join(db.Organizations, c => c.OrganizationId, o => o.Id,
                (c, o) => new { c.Id, c.Number, c.Title, c.OrganizationId, OrgName = o.Name, c.SendError, c.SentAt, c.UpdatedAt })
            .OrderByDescending(x => x.UpdatedAt).Take(ListLimit)
            .ToListAsync(ct);

        // ---------- Reconciliação ----------
        var afterHours = workerOptions.Value.ReconcileAfterHours;
        var overdueCutoff = now.AddHours(-2 * afterHours);
        var openQuery = db.Contracts.IgnoreQueryFilters()
            .Where(c => (c.Status == ContractStatus.Sent || c.Status == ContractStatus.PartiallySigned)
                && !c.IsTest && c.AutentiqueDocumentId != null);
        var reconciliation = new OpsReconciliation(
            await openQuery.CountAsync(ct),
            await openQuery.CountAsync(c => c.SentAt < overdueCutoff && (c.ProviderCheckedAt == null || c.ProviderCheckedAt < overdueCutoff), ct),
            afterHours);

        // ---------- Webhooks recebidos (provedores) ----------
        var max = InboxMaxAttempts;
        var inboxPendingRows = await db.WebhookInbox.AsNoTracking().Where(w => w.ProcessedAt == null)
            .Select(w => new { w.Provider, w.Attempts, w.ReceivedAt }).ToListAsync(ct);
        var inboxFailedCount24 = await db.WebhookInbox.CountAsync(w => w.ProcessedAt >= day && w.Attempts >= max, ct);
        var inboxFailedRows = await db.WebhookInbox.AsNoTracking()
            .Where(w => w.ProcessedAt >= week && w.Attempts >= max)
            .OrderByDescending(w => w.ProcessedAt)
            .Select(w => new { w.Id, w.Provider, w.ExternalEventId, w.Attempts, w.LastError, w.ProcessedAt })
            .ToListAsync(ct);
        var inbox = new OpsQueue(
            inboxPendingRows.Count, inboxPendingRows.Count, inboxPendingRows.Count(w => w.Attempts > 0),
            inboxPendingRows.Count == 0 ? null : inboxPendingRows.Min(w => w.ReceivedAt),
            inboxFailedCount24, inboxFailedRows.Count);
        var perProvider = await db.WebhookInbox.AsNoTracking()
            .GroupBy(w => w.Provider)
            .Select(g => new { Provider = g.Key, Last = g.Max(w => w.ReceivedAt), Recent = g.Count(w => w.ReceivedAt >= day) })
            .ToListAsync(ct);
        var liveProvider = providers.Live.Name;
        var providerNames = perProvider.Select(p => p.Provider).Append(liveProvider).Distinct(StringComparer.Ordinal).ToList();
        var providerWebhooks = providerNames
            .Select(name =>
            {
                var stats = perProvider.SingleOrDefault(p => p.Provider == name);
                return new OpsProviderWebhooks(name, stats?.Last, stats?.Recent ?? 0,
                    inboxPendingRows.Count(w => w.Provider == name), inboxFailedRows.Count(w => w.Provider == name));
            })
            .OrderBy(p => p.Provider == liveProvider ? 0 : 1).ThenBy(p => p.Provider, StringComparer.Ordinal)
            .ToList();
        var inboxFailures = inboxFailedRows.Take(ListLimit)
            .Select(w => new OpsFailure(w.Id, w.Provider, w.Attempts, w.LastError, w.ProcessedAt!.Value, null, null, w.ExternalEventId, true))
            .ToList();

        // ---------- Webhooks entregues (clientes) ----------
        var deliveries = await db.WebhookDeliveries.AsNoTracking()
            .Where(d => d.Status == WebhookDeliveryStatus.Pending
                || (d.Status == WebhookDeliveryStatus.Succeeded && d.DeliveredAt >= day)
                || (d.Status == WebhookDeliveryStatus.Failed && d.LastAttemptAt >= week))
            .GroupBy(d => 1)
            .Select(g => new
            {
                Pending = g.Count(d => d.Status == WebhookDeliveryStatus.Pending),
                Due = g.Count(d => d.Status == WebhookDeliveryStatus.Pending && d.NextAttemptAt <= now),
                OldestDue = g.Where(d => d.Status == WebhookDeliveryStatus.Pending && d.NextAttemptAt <= now).Min(d => (DateTimeOffset?)d.NextAttemptAt),
                Delivered = g.Count(d => d.Status == WebhookDeliveryStatus.Succeeded),
                Failed24 = g.Count(d => d.Status == WebhookDeliveryStatus.Failed && d.LastAttemptAt >= day),
                Failed7 = g.Count(d => d.Status == WebhookDeliveryStatus.Failed),
            })
            .SingleOrDefaultAsync(ct);
        var failingEndpoints = await db.WebhookEndpoints.AsNoTracking()
            .Where(e => e.FailureStreak > 0 && !e.IsTest)
            .Join(db.Organizations, e => e.OrganizationId, o => o.Id, (e, o) => new
            {
                e.Id, e.OrganizationId, OrgName = o.Name, e.Url, e.Enabled, e.FailureStreak, e.LastFailureAt, e.LastSuccessAt,
                LastError = db.WebhookDeliveries.Where(d => d.EndpointId == e.Id && d.Status == WebhookDeliveryStatus.Failed)
                    .OrderByDescending(d => d.Id).Select(d => d.LastError).FirstOrDefault(),
            })
            .OrderByDescending(e => e.Enabled).ThenByDescending(e => e.LastFailureAt).Take(30)
            .ToListAsync(ct);
        var clientWebhooks = new OpsClientWebhooks(
            deliveries?.Pending ?? 0, deliveries?.Due ?? 0, deliveries?.Delivered ?? 0, deliveries?.Failed24 ?? 0, deliveries?.Failed7 ?? 0,
            failingEndpoints.Select(e => new OpsFailingEndpoint(e.Id, e.OrganizationId, e.OrgName,
                Uri.TryCreate(e.Url, UriKind.Absolute, out var u) ? u.Host : e.Url, e.Enabled,
                e.FailureStreak, e.LastFailureAt, e.LastSuccessAt, e.LastError)).ToList());

        // ---------- Worker, saldo e health checks ----------
        var workerDto = new OpsWorker(workerOptions.Value.Enabled, worker.StartedAt, worker.LastRoundAt, worker.LastRoundMs,
            worker.LastError, worker.LastErrorAt);
        var balanceDto = new OpsBalance(liveProvider, balance.Last?.Documents, balance.Last?.Credits, balance.IsLow,
            balance.OutOfCredits, balance.LowThreshold, balance.CheckedAt);
        var report = await health.CheckHealthAsync(r => r.Tags.Contains("ready"), ct);
        var healthEntries = report.Entries
            .Select(kv => new OpsHealthEntry(kv.Key, kv.Value.Status.ToString(), kv.Value.Description,
                Math.Round(kv.Value.Duration.TotalMilliseconds, 1)))
            .OrderBy(e => e.Name, StringComparer.Ordinal).ToList();

        // ---------- Problemas ----------
        var issues = new List<OpsIssue>();
        foreach (var entry in healthEntries.Where(e => e.Name != "signature-balance" && e.Status != nameof(HealthStatus.Healthy)))
        {
            var label = HealthLabels.GetValueOrDefault(entry.Name, entry.Name);
            issues.Add(new(entry.Status == nameof(HealthStatus.Unhealthy) ? OpsSeverity.Danger : OpsSeverity.Warning,
                $"health_{entry.Name}", $"{label}: {entry.Description ?? "com problema"}.", "saude"));
        }

        if (workerDto.Enabled)
        {
            var lastOk = worker.LastRoundAt ?? worker.StartedAt;
            if (now - lastOk > WorkerStalledAfter)
                issues.Add(new(OpsSeverity.Danger, "worker_stalled",
                    worker.LastRoundAt is null
                        ? $"O worker desta instância não completou nenhuma rodada desde que ela subiu, {Ago(now - lastOk)}."
                        : $"O worker desta instância não completa uma rodada {Ago(now - lastOk)}.", "worker"));
            if (worker.LastErrorAt is { } errAt && (worker.LastRoundAt is null || errAt > worker.LastRoundAt))
                issues.Add(new(OpsSeverity.Danger, "worker_failing", $"A última rodada do worker falhou: {worker.LastError}", "worker"));
        }

        if (balance.OutOfCredits)
            issues.Add(new(OpsSeverity.Danger, "balance_out",
                "O provedor de assinatura recusou um envio por falta de créditos. Nenhum cliente consegue enviar.", "worker"));
        else if (balance.IsLow)
            issues.Add(new(OpsSeverity.Warning, "balance_low",
                $"Saldo baixo no provedor de assinatura: restam {balance.Last?.Documents?.ToString(CultureInfo.InvariantCulture) ?? "?"} documentos.", "worker"));

        if (outbox.OldestDueAt is { } outboxOldest && now - outboxOldest > BacklogAfter)
            issues.Add(new(OpsSeverity.Danger, "outbox_backlog",
                $"{Plural(outbox.Due, "mensagem atrasada", "mensagens atrasadas")} na outbox; a mais antiga espera {Ago(now - outboxOldest)}.", "outbox"));
        if (outbox.Failed24h > 0)
            issues.Add(new(OpsSeverity.Warning, "outbox_failed",
                $"{Plural(outbox.Failed24h, "mensagem da outbox desistiu", "mensagens da outbox desistiram")} nas últimas 24 h.", "outbox"));
        if (sendErrorCount > 0)
            issues.Add(new(OpsSeverity.Warning, "send_errors",
                $"{Plural(sendErrorCount, "contrato está", "contratos estão")} em \"Erro no envio\".", "envio"));
        if (reconciliation.Overdue > 0)
            issues.Add(new(OpsSeverity.Warning, "reconcile_overdue",
                $"{Plural(reconciliation.Overdue, "contrato em aberto está", "contratos em aberto estão")} sem consulta ao provedor há mais de {2 * afterHours} h.", "envio"));

        if (inbox.OldestDueAt is { } inboxOldest && now - inboxOldest > BacklogAfter)
            issues.Add(new(OpsSeverity.Danger, "inbox_backlog",
                $"{Plural(inbox.Pending, "webhook recebido espera", "webhooks recebidos esperam")} processamento; o mais antigo chegou {Ago(now - inboxOldest)}.", "recebidos"));
        if (inbox.Failed7d > 0)
            issues.Add(new(OpsSeverity.Warning, "inbox_failed",
                $"{Plural(inbox.Failed7d, "webhook recebido falhou", "webhooks recebidos falharam")} em todas as tentativas nos últimos 7 dias.", "recebidos"));
        if (liveProvider != FakeSignatureProvider.ProviderName)
        {
            var since = now - ProviderSilentAfter;
            var lastFromProvider = providerWebhooks.Single(p => p.Provider == liveProvider).LastReceivedAt;
            if (lastFromProvider is null || lastFromProvider < since)
            {
                var recentSends = await db.Contracts.IgnoreQueryFilters()
                    .CountAsync(c => !c.IsTest && c.AutentiqueDocumentId != null && c.SentAt >= since, ct);
                if (recentSends >= ProviderSilentMinSends)
                    issues.Add(new(OpsSeverity.Warning, "provider_webhooks_silent",
                        $"Nenhum webhook do provedor ({liveProvider}) em {ProviderSilentAfter.TotalHours:0} h, com {recentSends} contratos enviados no período. Confira a URL e o segredo do webhook lá.", "recebidos"));
            }
        }

        if (deliveries?.OldestDue is { } hookOldest && now - hookOldest > BacklogAfter)
            issues.Add(new(OpsSeverity.Warning, "webhook_backlog",
                $"{Plural(clientWebhooks.Due, "entrega de webhook atrasada", "entregas de webhook atrasadas")} para os clientes; a mais antiga espera {Ago(now - hookOldest)}.", "clientes"));
        var failingEnabled = clientWebhooks.FailingEndpoints.Count(e => e.Enabled);
        if (failingEnabled > 0)
            issues.Add(new(OpsSeverity.Info, "client_webhooks_failing",
                $"{Plural(failingEnabled, "endpoint de cliente está", "endpoints de clientes estão")} recusando webhooks (problema do lado do cliente).", "clientes"));

        var status = issues.Any(i => i.Severity == OpsSeverity.Danger) ? OpsSeverity.Danger
            : issues.Any(i => i.Severity == OpsSeverity.Warning) ? OpsSeverity.Warning
            : OpsSeverity.Ok;
        var ordered = issues.OrderBy(i => i.Severity switch { OpsSeverity.Danger => 0, OpsSeverity.Warning => 1, _ => 2 }).ToList();

        return new OperationsDto(status, now, ordered, workerDto, healthEntries, balanceDto,
            outbox, byType, outboxFailures,
            sendErrors.Select(x => new OpsSendError(x.Id, x.Number, x.Title, x.OrganizationId, x.OrgName, x.SendError!, x.SentAt)).ToList(),
            reconciliation, inbox, providerWebhooks, inboxFailures, clientWebhooks);
    }

    // ---------- Ações ----------

    /// <summary>
    /// O envio de contrato fica de fora: quando ele desiste, o contrato vai para "Erro no envio" e o cliente
    /// corrige e tenta de novo pelo app (pôr a mensagem de volta aqui enviaria com o contrato mostrando o erro).
    /// </summary>
    private static bool CanRetryOutbox(OutboxMessage m) =>
        m.ProcessedAt is not null && m.LastError is not null && m.Type != OutboxTypes.SendContract;

    public async Task<Result<OperationsDto>> RetryOutboxAsync(long id, CancellationToken ct)
    {
        var message = await db.OutboxMessages.SingleOrDefaultAsync(m => m.Id == id, ct);
        if (message is null)
            return Error.NotFound("Mensagem não encontrada.");
        if (!CanRetryOutbox(message))
            return Error.Conflict(message.Type == OutboxTypes.SendContract
                ? "O envio de contrato se tenta de novo pelo próprio contrato, no app."
                : "Só dá para tentar de novo uma mensagem que desistiu.", "not_retryable");

        var owner = (await ResolveOwnersAsync([message.Payload], ct)).GetValueOrDefault(message.Payload);
        message.ProcessedAt = null;
        message.Attempts = 0;
        message.NextAttemptAt = clock.GetUtcNow();
        if (owner is not null)
            await audit.AddAsync(owner.OrganizationId, PlatformActions.OutboxRetried, $"{message.Type} #{message.Id}", ct);
        else
            logger.LogInformation("Mensagem {Type} #{Id} da outbox posta de novo na fila pelo portal", message.Type, message.Id);
        await db.SaveChangesAsync(ct);
        return await GetAsync(ct);
    }

    public async Task<Result<OperationsDto>> ReprocessInboxAsync(long id, CancellationToken ct)
    {
        var item = await db.WebhookInbox.SingleOrDefaultAsync(w => w.Id == id, ct);
        if (item is null)
            return Error.NotFound("Webhook não encontrado.");
        if (item.ProcessedAt is null || item.Attempts < InboxMaxAttempts)
            return Error.Conflict("Só dá para processar de novo um webhook que falhou em todas as tentativas.", "not_retryable");

        item.ProcessedAt = null;
        item.Attempts = 0;
        // Sem organização conhecida (o webhook só vira contrato ao processar): fica no log, não na auditoria de um cliente.
        logger.LogInformation("Webhook {Provider} #{Id} posto de novo na fila pelo portal", item.Provider, item.Id);
        await db.SaveChangesAsync(ct);
        return await GetAsync(ct);
    }

    // ---------- Apoio ----------

    private sealed record Owner(Guid OrganizationId, string OrganizationName, string? Reference);

    /// <summary>
    /// De quem é cada mensagem, pelo que vier no corpo: <c>organizationId</c>, <c>contractId</c> ou <c>userId</c>
    /// (os corpos são os records de <see cref="OutboxTypes"/>, em camelCase).
    /// </summary>
    private async Task<Dictionary<string, Owner>> ResolveOwnersAsync(IEnumerable<string> payloads, CancellationToken ct)
    {
        var parsed = payloads.Distinct(StringComparer.Ordinal).Select(p => (Payload: p, Ids: ReadIds(p))).ToList();
        var contractIds = parsed.Select(p => p.Ids.ContractId).OfType<Guid>().Distinct().ToList();
        var userIds = parsed.Select(p => p.Ids.UserId).OfType<Guid>().Distinct().ToList();

        var contracts = contractIds.Count == 0 ? [] : await db.Contracts.IgnoreQueryFilters().AsNoTracking()
            .Where(c => contractIds.Contains(c.Id)).Select(c => new { c.Id, c.OrganizationId, c.Number })
            .ToDictionaryAsync(c => c.Id, ct);
        var users = userIds.Count == 0 ? [] : await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id)).Select(u => new { u.Id, u.OrganizationId, u.Name })
            .ToDictionaryAsync(u => u.Id, ct);

        var orgIds = parsed.Select(p => p.Ids.OrganizationId).OfType<Guid>()
            .Concat(contracts.Values.Select(c => c.OrganizationId))
            .Concat(users.Values.Select(u => u.OrganizationId))
            .Distinct().ToList();
        var orgs = orgIds.Count == 0 ? [] : await db.Organizations.AsNoTracking()
            .Where(o => orgIds.Contains(o.Id)).Select(o => new { o.Id, o.Name })
            .ToDictionaryAsync(o => o.Id, o => o.Name, ct);

        var result = new Dictionary<string, Owner>(StringComparer.Ordinal);
        foreach (var (payload, ids) in parsed)
        {
            Guid? orgId = ids.OrganizationId;
            string? reference = null;
            if (ids.ContractId is { } cid && contracts.TryGetValue(cid, out var c))
                (orgId, reference) = (orgId ?? c.OrganizationId, $"#{c.Number:0000}");
            else if (ids.UserId is { } uid && users.TryGetValue(uid, out var u))
                (orgId, reference) = (orgId ?? u.OrganizationId, u.Name);
            if (orgId is { } org && orgs.TryGetValue(org, out var name))
                result[payload] = new Owner(org, name, reference);
        }
        return result;
    }

    private static (Guid? OrganizationId, Guid? ContractId, Guid? UserId) ReadIds(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return default;
            Guid? Read(string name) =>
                doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetGuid(out var g) ? g : null;
            return (Read("organizationId"), Read("contractId"), Read("userId"));
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string Plural(int n, string one, string many) =>
        $"{n.ToString("N0", CultureInfo.GetCultureInfo("pt-BR"))} {(n == 1 ? one : many)}";

    /// <summary>"há 12 min", "há 3 h", "há 2 dias".</summary>
    internal static string Ago(TimeSpan span) =>
        span.TotalMinutes < 60 ? $"há {Math.Max(1, (int)span.TotalMinutes)} min"
        : span.TotalHours < 48 ? $"há {(int)span.TotalHours} h"
        : $"há {(int)span.TotalDays} dias";
}

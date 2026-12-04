using Contratos.Application.Common;

namespace Contratos.Application.Platform;

/// <summary>Gravidade de um ponto do painel de operação. <c>info</c> aparece, mas não muda a situação geral.</summary>
public static class OpsSeverity
{
    public const string Ok = "ok";
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Danger = "danger";
}

/// <summary>Um problema, numa frase, para o topo do painel. <paramref name="Section"/> é a âncora da seção com o detalhe.</summary>
public sealed record OpsIssue(string Severity, string Code, string Message, string Section);

/// <param name="Status">Healthy, Degraded ou Unhealthy (o mesmo do /health/ready).</param>
public sealed record OpsHealthEntry(string Name, string Status, string? Description, double DurationMs);

/// <summary>
/// Laço de processamento (webhooks recebidos, outbox, reconciliação, entregas). Medido <b>nesta instância</b>:
/// com várias instâncias, cada uma tem o seu.
/// </summary>
public sealed record OpsWorker(
    bool Enabled, DateTimeOffset StartedAt, DateTimeOffset? LastRoundAt, double? LastRoundMs,
    string? LastError, DateTimeOffset? LastErrorAt);

/// <param name="Documents">Documentos restantes na conta da plataforma; null quando o provedor não informa (fake).</param>
/// <param name="CheckedAt">Última consulta do saldo nesta instância (a cada poucas horas).</param>
public sealed record OpsBalance(
    string Provider, int? Documents, int? Credits, bool IsLow, bool OutOfCredits, int LowThreshold, DateTimeOffset? CheckedAt);

/// <param name="Due">Pendentes cujo horário já chegou (deviam estar sendo processadas).</param>
/// <param name="Retrying">Pendentes que já falharam ao menos uma vez e esperam a próxima tentativa.</param>
/// <param name="OldestDueAt">Desde quando a mais antiga das <paramref name="Due"/> espera.</param>
/// <param name="Failed24h">Desistiram (esgotaram as tentativas ou erro permanente) nas últimas 24 h.</param>
public sealed record OpsQueue(int Pending, int Due, int Retrying, DateTimeOffset? OldestDueAt, int Failed24h, int Failed7d);

public sealed record OpsTypeCount(string Type, int Pending, int Retrying, int Failed7d);

/// <summary>Mensagem que desistiu. <paramref name="CanRetry"/>: dá para pôr de volta na fila pelo portal.</summary>
public sealed record OpsFailure(
    long Id, string Type, int Attempts, string? Error, DateTimeOffset At,
    Guid? OrganizationId, string? OrganizationName, string? Reference, bool CanRetry);

/// <summary>Contrato em "Erro no envio": o cliente vê o erro e o botão "Tentar de novo" no app.</summary>
public sealed record OpsSendError(
    Guid ContractId, int Number, string Title, Guid OrganizationId, string OrganizationName, string Error, DateTimeOffset? SentAt);

/// <summary>Webhooks recebidos de um provedor (Autentique, Stripe): a última chegada mostra se continuam vindo.</summary>
public sealed record OpsProviderWebhooks(string Provider, DateTimeOffset? LastReceivedAt, int Received24h, int Pending, int Failed7d);

/// <summary>Endpoint de um cliente com entregas perdidas desde a última que deu certo.</summary>
public sealed record OpsFailingEndpoint(
    Guid EndpointId, Guid OrganizationId, string OrganizationName, string Host, bool Enabled,
    int FailureStreak, DateTimeOffset? LastFailureAt, DateTimeOffset? LastSuccessAt, string? LastError);

public sealed record OpsClientWebhooks(
    int Pending, int Due, int Delivered24h, int Failed24h, int Failed7d, IReadOnlyList<OpsFailingEndpoint> FailingEndpoints);

/// <param name="Open">Contratos em aberto no provedor (fora os de teste).</param>
/// <param name="Overdue">Em aberto e sem consulta ao provedor há mais que o dobro do prazo da reconciliação.</param>
public sealed record OpsReconciliation(int Open, int Overdue, int AfterHours);

/// <summary>Painel de operação do portal: o que pode estar travando os envios de todos os clientes.</summary>
/// <param name="Status">Pior gravidade entre os <paramref name="Issues"/> (ok, warning ou danger).</param>
public sealed record OperationsDto(
    string Status, DateTimeOffset GeneratedAt, IReadOnlyList<OpsIssue> Issues,
    OpsWorker Worker, IReadOnlyList<OpsHealthEntry> Health, OpsBalance Balance,
    OpsQueue Outbox, IReadOnlyList<OpsTypeCount> OutboxByType, IReadOnlyList<OpsFailure> OutboxFailures,
    IReadOnlyList<OpsSendError> SendErrors, OpsReconciliation Reconciliation,
    OpsQueue Inbox, IReadOnlyList<OpsProviderWebhooks> ProviderWebhooks, IReadOnlyList<OpsFailure> InboxFailures,
    OpsClientWebhooks ClientWebhooks);

public interface IOperationsService
{
    Task<OperationsDto> GetAsync(CancellationToken ct);
    /// <summary>Põe de volta na fila uma mensagem da outbox que desistiu (o envio de contrato tem o "Tentar de novo" do app).</summary>
    Task<Result<OperationsDto>> RetryOutboxAsync(long id, CancellationToken ct);
    /// <summary>Processa de novo um webhook recebido que falhou.</summary>
    Task<Result<OperationsDto>> ReprocessInboxAsync(long id, CancellationToken ct);
}

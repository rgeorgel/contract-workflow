using Contratos.Domain.Contracts;
using Contratos.Domain.Templates;

namespace Contratos.Application.Dashboard;

public sealed record StaleContract(Guid Id, int Number, string Title, DateTimeOffset SentAt, int Days, int SignersSigned, int SignersTotal);
public sealed record RecentContract(Guid Id, int Number, string Title, DateTimeOffset CompletedAt);
/// <summary>Rascunho em análise que espera uma ação de quem está vendo o painel.</summary>
public sealed record AwaitingApprovalContract(Guid Id, int Number, string Title, string Stage, string? CreatedByName, DateTimeOffset UpdatedAt);

/// <summary>Contrato em aberto em que já é a vez de quem está vendo assinar.</summary>
public sealed record AwaitingSignatureContract(Guid Id, int Number, string Title, string? Role, SignerAction Action,
    DateTimeOffset? SentAt, DateTimeOffset? ExpiresAt);

public sealed record DashboardSummary(
    IReadOnlyDictionary<string, int> Counts,
    int Open, int SendErrors, int SentThisMonth, int CompletedThisMonth, int StaleDays,
    IReadOnlyList<StaleContract> Stale, IReadOnlyList<RecentContract> RecentlyCompleted,
    bool HasPublishedTemplate,
    int AwaitingMyApprovalCount = 0, IReadOnlyList<AwaitingApprovalContract>? AwaitingMyApproval = null, int InApproval = 0,
    int AwaitingMySignatureCount = 0, IReadOnlyList<AwaitingSignatureContract>? AwaitingMySignature = null,
    IReadOnlyList<ExpiringContract>? ExpiringSoon = null, int ExpiringSoonCount = 0);

public sealed record MemberDto(Guid Id, string Name);

/// <summary>Contrato em aberto com o prazo de assinatura chegando.</summary>
public sealed record ExpiringContract(Guid Id, int Number, string Title, DateTimeOffset ExpiresAt, int DaysLeft, int SignersSigned, int SignersTotal);

/// <summary>Um intervalo do gráfico de volume (dia, semana ou mês, no horário de Brasília).</summary>
public sealed record VolumePoint(DateOnly Start, int Sent, int Completed);

/// <summary>Signatários dos contratos enviados no período, pelo ponto a que chegaram.</summary>
public sealed record SignerFunnel(int Total, int Viewed, int Signed, int Declined, int DeliveryFailed);

public sealed record RankedItem(Guid Id, string Name, int Count);

/// <summary>Números do período escolhido no painel, com o período anterior de mesmo tamanho para comparar.</summary>
public sealed record DashboardAnalytics(
    int Days, string Granularity, DateOnly From, DateOnly To,
    IReadOnlyList<VolumePoint> Volume,
    int Sent, int SentPrevious, int Completed, int CompletedPrevious,
    /// <summary>Onde estão hoje os enviados no período, por status (todos os status, zero quando não há).</summary>
    IReadOnlyDictionary<string, int> Outcomes,
    /// <summary>Dos enviados no período, quantos já foram concluídos (0–1; nulo sem envios).</summary>
    double? CompletionRate,
    /// <summary>Dias do envio à conclusão, dos concluídos no período.</summary>
    double? AvgDaysToComplete, double? MedianDaysToComplete, double? AvgDaysToCompletePrevious,
    SignerFunnel Signers,
    IReadOnlyList<RankedItem> TopTemplates, IReadOnlyList<RankedItem> TopCreators);

public interface IDashboardService
{
    /// <param name="staleDays">Enviados há mais que isso, sem concluir, entram em "pendentes antigos".</param>
    Task<DashboardSummary> GetSummaryAsync(int staleDays, CancellationToken ct);
    Task<IReadOnlyList<MemberDto>> MembersAsync(CancellationToken ct);
    /// <param name="days">Tamanho do período (7 a 365), terminando hoje.</param>
    Task<DashboardAnalytics> GetAnalyticsAsync(int days, CancellationToken ct);
}

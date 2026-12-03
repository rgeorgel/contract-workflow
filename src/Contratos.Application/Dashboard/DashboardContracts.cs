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
    int AwaitingMySignatureCount = 0, IReadOnlyList<AwaitingSignatureContract>? AwaitingMySignature = null);

public sealed record MemberDto(Guid Id, string Name);

public interface IDashboardService
{
    /// <param name="staleDays">Enviados há mais que isso, sem concluir, entram em "pendentes antigos".</param>
    Task<DashboardSummary> GetSummaryAsync(int staleDays, CancellationToken ct);
    Task<IReadOnlyList<MemberDto>> MembersAsync(CancellationToken ct);
}

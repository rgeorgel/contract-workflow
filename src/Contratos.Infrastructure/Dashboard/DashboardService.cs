using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Application.Dashboard;
using Contratos.Domain.Approvals;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Approvals;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Dashboard;

internal sealed class DashboardService(AppDbContext db, ICurrentTenant tenant, TimeProvider clock, IMySignaturesService signatures) : IDashboardService
{
    public async Task<DashboardSummary> GetSummaryAsync(int staleDays, CancellationToken ct)
    {
        staleDays = Math.Clamp(staleDays, 1, 365);
        var now = clock.GetUtcNow();
        // Mês corrente no horário de Brasília.
        var brt = now.ToOffset(TimeSpan.FromHours(-3));
        var monthStart = new DateTimeOffset(brt.Year, brt.Month, 1, 0, 0, 0, TimeSpan.FromHours(-3)).ToUniversalTime();
        var staleBefore = now.AddDays(-staleDays);

        var counts = await db.Contracts.GroupBy(c => c.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Status, x => x.Count, ct);
        foreach (var status in Enum.GetValues<ContractStatus>())
            counts.TryAdd(status, 0);
        var countsByName = counts.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value);

        var open = db.Contracts.Where(c => c.Status == ContractStatus.Sent || c.Status == ContractStatus.PartiallySigned);
        var stale = await open
            .Where(c => c.SentAt != null && c.SentAt < staleBefore)
            .OrderBy(c => c.SentAt)
            .Take(10)
            .Select(c => new
            {
                c.Id, c.Number, c.Title, SentAt = c.SentAt!.Value,
                Signed = c.Signers.Count(s => s.Status == SignerStatus.Signed),
                Total = c.Signers.Count,
            })
            .ToListAsync(ct);

        var recent = await db.Contracts
            .Where(c => c.Status == ContractStatus.Completed && c.CompletedAt != null)
            .OrderByDescending(c => c.CompletedAt)
            .Take(5)
            .Select(c => new RecentContract(c.Id, c.Number, c.Title, c.CompletedAt!.Value))
            .ToListAsync(ct);

        // Aprovação: o que espera quem está vendo (pelas regras de cada ação) e quantos estão em análise.
        var awaitingIds = tenant.UserId is { } me ? await ApprovalWorkflows.AwaitingAsync(db, me, tenant.Role, 1000, ct) : [];
        var firstAwaiting = awaitingIds.Take(10).ToList();
        var awaiting = await db.Contracts
            .Where(c => firstAwaiting.Contains(c.Id))
            .OrderBy(c => c.UpdatedAt)
            .Select(c => new AwaitingApprovalContract(c.Id, c.Number, c.Title, c.ApprovalStageName ?? "Em aprovação",
                db.Users.Where(u => u.Id == c.CreatedBy).Select(u => u.Name).FirstOrDefault(), c.UpdatedAt))
            .ToListAsync(ct);
        // Assinaturas: o que já é a vez de quem está vendo (o link não vem aqui; a fila tem a própria tela).
        var toSign = (await signatures.ListAsync(impersonating: true, ct)).Items.Where(i => i.MyTurn).ToList();

        var inApproval = await db.Contracts.CountAsync(c => c.Status == ContractStatus.Draft && c.ApprovalStageKind == ApprovalStageKind.Review, ct);

        return new DashboardSummary(
            countsByName,
            Open: counts[ContractStatus.Sent] + counts[ContractStatus.PartiallySigned],
            SendErrors: await open.CountAsync(c => c.SendError != null, ct),
            SentThisMonth: await db.Contracts.CountAsync(c => c.SentAt >= monthStart, ct),
            CompletedThisMonth: await db.Contracts.CountAsync(c => c.CompletedAt >= monthStart, ct),
            StaleDays: staleDays,
            Stale: stale.Select(s => new StaleContract(s.Id, s.Number, s.Title, s.SentAt, (int)(now - s.SentAt).TotalDays, s.Signed, s.Total)).ToList(),
            RecentlyCompleted: recent,
            HasPublishedTemplate: await db.Templates.AnyAsync(t => t.CurrentVersionId != null && t.ArchivedAt == null, ct),
            AwaitingMyApprovalCount: awaitingIds.Count,
            AwaitingMyApproval: awaiting,
            InApproval: inApproval,
            AwaitingMySignatureCount: toSign.Count,
            AwaitingMySignature: toSign.Take(5)
                .Select(i => new AwaitingSignatureContract(i.ContractId, i.Number, i.Title, i.Role, i.Action, i.SentAt, i.ExpiresAt))
                .ToList());
    }

    public async Task<IReadOnlyList<MemberDto>> MembersAsync(CancellationToken ct)
    {
        var orgId = tenant.RequireOrganizationId();
        return await db.Users
            .Where(u => u.OrganizationId == orgId && u.PasswordHash != null)
            .OrderBy(u => u.Name)
            .Select(u => new MemberDto(u.Id, u.Name))
            .ToListAsync(ct);
    }
}

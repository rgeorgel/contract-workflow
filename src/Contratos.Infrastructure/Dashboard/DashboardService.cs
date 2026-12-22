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
        // Os ids já vêm conferidos: quem aprova vê também os de outros departamentos.
        var awaiting = await db.Contracts.IgnoreQueryFilters([AppDbContext.Filters.Department])
            .Where(c => firstAwaiting.Contains(c.Id))
            .OrderBy(c => c.UpdatedAt)
            .Select(c => new AwaitingApprovalContract(c.Id, c.Number, c.Title, c.ApprovalStageName ?? "Em aprovação",
                db.Users.Where(u => u.Id == c.CreatedBy).Select(u => u.Name).FirstOrDefault(), c.UpdatedAt))
            .ToListAsync(ct);
        // Assinaturas: o que já é a vez de quem está vendo (o link não vem aqui; a fila tem a própria tela).
        var toSign = (await signatures.ListAsync(impersonating: true, ct)).Items.Where(i => i.MyTurn).ToList();

        // Prazo vencendo: abertos que expiram nos próximos 7 dias (data de Brasília: 0 = hoje).
        var expiringQuery = open.Where(c => c.ExpiresAt != null && c.ExpiresAt > now && c.ExpiresAt <= now.AddDays(ExpiringWindowDays));
        var expiring = await expiringQuery
            .OrderBy(c => c.ExpiresAt)
            .Take(5)
            .Select(c => new
            {
                c.Id, c.Number, c.Title, ExpiresAt = c.ExpiresAt!.Value,
                Signed = c.Signers.Count(s => s.Status == SignerStatus.Signed),
                Total = c.Signers.Count,
            })
            .ToListAsync(ct);
        var today = BrtDate(now);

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
                .ToList(),
            ExpiringSoon: expiring.Select(e => new ExpiringContract(e.Id, e.Number, e.Title, e.ExpiresAt,
                BrtDate(e.ExpiresAt).DayNumber - today.DayNumber, e.Signed, e.Total)).ToList(),
            ExpiringSoonCount: await expiringQuery.CountAsync(ct));
    }

    private const int ExpiringWindowDays = 7;
    private static readonly TimeSpan Brt = TimeSpan.FromHours(-3);
    private static DateOnly BrtDate(DateTimeOffset t) => DateOnly.FromDateTime(t.ToOffset(Brt).DateTime);

    public async Task<DashboardAnalytics> GetAnalyticsAsync(int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 7, 365);
        var now = clock.GetUtcNow();
        var today = BrtDate(now);
        // Até 31 dias, um ponto por dia; até 120, por semana (começando na segunda); acima disso, por mês, com o
        // período começando no dia 1 para o primeiro mês não sair pela metade.
        var granularity = days <= 31 ? "day" : days <= 120 ? "week" : "month";
        var firstDay = granularity == "month"
            ? new DateOnly(today.Year, today.Month, 1).AddMonths(-(int)Math.Round(days / 30.4) + 1)
            : today.AddDays(-(days - 1));
        days = today.DayNumber - firstDay.DayNumber + 1;
        var from = new DateTimeOffset(firstDay.ToDateTime(TimeOnly.MinValue), Brt).ToUniversalTime();
        var previousFrom = from.AddDays(-days);

        DateOnly BucketOf(DateOnly d) => granularity switch
        {
            "day" => d,
            "week" => d.AddDays(-(((int)d.DayOfWeek + 6) % 7)),
            _ => new DateOnly(d.Year, d.Month, 1),
        };

        // Só as datas: o agrupamento por dia de Brasília fica aqui, sem depender do fuso do banco.
        var sentTimes = await db.Contracts.Where(c => c.SentAt >= previousFrom)
            .Select(c => c.SentAt!.Value).ToListAsync(ct);
        var completions = await db.Contracts.Where(c => c.CompletedAt >= previousFrom && c.SentAt != null)
            .Select(c => new { SentAt = c.SentAt!.Value, CompletedAt = c.CompletedAt!.Value }).ToListAsync(ct);

        var sentByBucket = sentTimes.Where(t => t >= from).GroupBy(t => BucketOf(BrtDate(t))).ToDictionary(g => g.Key, g => g.Count());
        var completedByBucket = completions.Where(c => c.CompletedAt >= from).GroupBy(c => BucketOf(BrtDate(c.CompletedAt)))
            .ToDictionary(g => g.Key, g => g.Count());
        var volume = new List<VolumePoint>();
        for (var b = BucketOf(firstDay); b <= today; b = granularity switch { "day" => b.AddDays(1), "week" => b.AddDays(7), _ => b.AddMonths(1) })
            volume.Add(new VolumePoint(b, sentByBucket.GetValueOrDefault(b), completedByBucket.GetValueOrDefault(b)));

        // Onde estão hoje os enviados no período.
        var outcomes = await db.Contracts.Where(c => c.SentAt >= from)
            .GroupBy(c => c.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Status, x => x.Count, ct);
        int Outcome(ContractStatus s) => outcomes.GetValueOrDefault(s);
        var sent = outcomes.Values.Sum();

        static double? Average(IEnumerable<double> xs) => xs.Any() ? Math.Round(xs.Average(), 1) : null;
        var durations = completions.Where(c => c.CompletedAt >= from)
            .Select(c => Math.Max(0, (c.CompletedAt - c.SentAt).TotalDays)).Order().ToList();
        double? median = durations.Count == 0 ? null
            : Math.Round(durations.Count % 2 == 1 ? durations[durations.Count / 2]
                : (durations[durations.Count / 2 - 1] + durations[durations.Count / 2]) / 2, 1);

        var signerRows = await db.Contracts.Where(c => c.SentAt >= from)
            .SelectMany(c => c.Signers)
            .GroupBy(s => new { s.Status, Seen = s.ViewedAt != null })
            .Select(g => new { g.Key.Status, g.Key.Seen, Count = g.Count() })
            .ToListAsync(ct);
        var funnel = new SignerFunnel(
            Total: signerRows.Sum(r => r.Count),
            Viewed: signerRows.Where(r => r.Seen || r.Status is SignerStatus.Viewed or SignerStatus.Signed or SignerStatus.Declined).Sum(r => r.Count),
            Signed: signerRows.Where(r => r.Status == SignerStatus.Signed).Sum(r => r.Count),
            Declined: signerRows.Where(r => r.Status == SignerStatus.Declined).Sum(r => r.Count),
            DeliveryFailed: signerRows.Where(r => r.Status == SignerStatus.DeliveryFailed).Sum(r => r.Count));

        // Templates e pessoas que mais enviaram no período (o template pelo documento principal).
        var byTemplate = await db.Contracts.Where(c => c.SentAt >= from)
            .Join(db.TemplateVersions, c => c.TemplateVersionId, v => (Guid?)v.Id, (c, v) => v.TemplateId)
            .GroupBy(id => id)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .Take(5)
            .ToListAsync(ct);
        var templateIds = byTemplate.Select(x => x.Id).ToList();
        var templateNames = await db.Templates.Where(t => templateIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, ct);

        var byCreator = await db.Contracts.Where(c => c.SentAt >= from)
            .GroupBy(c => c.CreatedBy)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .Take(5)
            .ToListAsync(ct);
        var creatorIds = byCreator.Select(x => x.Id).ToList();
        var creatorNames = await db.Users.Where(u => creatorIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        return new DashboardAnalytics(
            Days: days, Granularity: granularity, From: firstDay, To: today,
            Volume: volume,
            Sent: sent,
            SentPrevious: sentTimes.Count(t => t < from),
            Completed: durations.Count,
            CompletedPrevious: completions.Count(c => c.CompletedAt < from),
            Outcomes: Enum.GetValues<ContractStatus>().Where(st => st != ContractStatus.Draft).ToDictionary(st => st.ToString(), Outcome),
            CompletionRate: sent == 0 ? null : Math.Round((double)Outcome(ContractStatus.Completed) / sent, 3),
            AvgDaysToComplete: Average(durations),
            MedianDaysToComplete: median,
            AvgDaysToCompletePrevious: Average(completions.Where(c => c.CompletedAt < from).Select(c => Math.Max(0, (c.CompletedAt - c.SentAt).TotalDays))),
            Signers: funnel,
            TopTemplates: byTemplate.Select(x => new RankedItem(x.Id, templateNames.GetValueOrDefault(x.Id) ?? "Template excluído", x.Count))
                .OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.CurrentCulture).ToList(),
            TopCreators: byCreator.Select(x => new RankedItem(x.Id, creatorNames.GetValueOrDefault(x.Id) ?? "Integração (API)", x.Count))
                .OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.CurrentCulture).ToList());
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

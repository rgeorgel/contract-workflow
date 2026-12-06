using Contratos.Application.Common;
using Contratos.Application.Platform;
using Contratos.Domain.Billing;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Feedback;

/// <summary>
/// Portal super admin: uso das funcionalidades (contagem por organização e dia), pesquisa de satisfação e sugestões.
/// </summary>
internal sealed class ProductInsightsService(AppDbContext db, TimeProvider clock) : IProductInsightsService
{
    private const int MaxOrganizations = 200;
    private const int MaxResponses = 100;
    private const int MaxSuggestions = 300;
    private const int TenantItems = 10;

    public static int ClampDays(int days) => Math.Clamp(days, 1, 365);

    /// <summary>Período [from, to] de <paramref name="days"/> dias terminando hoje, e o anterior do mesmo tamanho.</summary>
    private (DateOnly From, DateOnly To, DateOnly PreviousFrom) Period(int days)
    {
        var today = FeatureUsageRecorder.Today(clock.GetUtcNow());
        var from = today.AddDays(1 - days);
        return (from, today, from.AddDays(-days));
    }

    private sealed record OrgRow(string Feature, Guid OrganizationId, int Current, int Previous);

    private async Task<List<OrgRow>> RowsAsync(DateOnly from, DateOnly previousFrom, string? feature, CancellationToken ct)
    {
        var q = db.FeatureUsage.AsNoTracking().Where(u => u.Day >= previousFrom);
        if (feature is not null)
            q = q.Where(u => u.Feature == feature);
        return await q
            .GroupBy(u => new { u.Feature, u.OrganizationId })
            .Select(g => new OrgRow(g.Key.Feature, g.Key.OrganizationId,
                g.Sum(u => u.Day >= from ? u.Count : 0),
                g.Sum(u => u.Day < from ? u.Count : 0)))
            .ToListAsync(ct);
    }

    private async Task<Dictionary<string, DateOnly>> LastUsedAsync(CancellationToken ct) =>
        await db.FeatureUsage.AsNoTracking()
            .GroupBy(u => u.Feature)
            .Select(g => new { Feature = g.Key, Last = g.Max(u => u.Day) })
            .ToDictionaryAsync(x => x.Feature, x => x.Last, ct);

    private static FeatureUsageItem Item(Feature f, IEnumerable<OrgRow> rows, Dictionary<string, DateOnly> last)
    {
        var mine = rows.Where(r => r.Feature == f.Key).ToList();
        return new FeatureUsageItem(f.Key, f.Name, f.Area, f.Description, f.Baseline,
            mine.Count(r => r.Current > 0), mine.Count(r => r.Previous > 0), mine.Sum(r => r.Current),
            last.TryGetValue(f.Key, out var d) ? d : null);
    }

    public async Task<FeatureUsageOverview> FeaturesAsync(int days, CancellationToken ct)
    {
        days = ClampDays(days);
        var (from, to, previousFrom) = Period(days);
        // Só as chaves do catálogo: uma funcionalidade tirada do catálogo some do painel (o histórico fica no banco).
        var rows = (await RowsAsync(from, previousFrom, null, ct)).Where(r => FeatureCatalog.Find(r.Feature) is not null).ToList();
        var last = await LastUsedAsync(ct);
        var since = await db.FeatureUsage.AsNoTracking().MinAsync(u => (DateOnly?)u.Day, ct);

        return new FeatureUsageOverview(days, from, to,
            rows.Where(r => r.Current > 0).Select(r => r.OrganizationId).Distinct().Count(),
            rows.Where(r => r.Previous > 0).Select(r => r.OrganizationId).Distinct().Count(),
            since,
            FeatureCatalog.All.Select(f => Item(f, rows, last)).ToList());
    }

    public async Task<Result<FeatureUsageDetail>> FeatureAsync(string key, int days, CancellationToken ct)
    {
        if (FeatureCatalog.Find(key) is not { } feature)
            return Error.NotFound("Funcionalidade não encontrada.");
        days = ClampDays(days);
        var (from, _, previousFrom) = Period(days);
        var rows = await RowsAsync(from, previousFrom, key, ct);
        var last = await LastUsedAsync(ct);

        var uses = await db.FeatureUsage.AsNoTracking()
            .Where(u => u.Feature == key && u.Day >= from)
            .GroupBy(u => u.OrganizationId)
            .Select(g => new { OrganizationId = g.Key, Uses = g.Sum(u => u.Count), Last = g.Max(u => u.Day) })
            .OrderByDescending(x => x.Uses).ThenByDescending(x => x.Last)
            .Take(MaxOrganizations)
            .ToListAsync(ct);
        var ids = uses.Select(x => x.OrganizationId).ToList();
        var orgs = await db.Organizations.AsNoTracking().Where(o => ids.Contains(o.Id))
            .Select(o => new { o.Id, o.Name, o.PlanId })
            .ToDictionaryAsync(o => o.Id, ct);

        return new FeatureUsageDetail(Item(feature, rows, last), uses
            .Where(x => orgs.ContainsKey(x.OrganizationId))
            .Select(x =>
            {
                var o = orgs[x.OrganizationId];
                var plan = Plans.Get(o.PlanId);
                return new FeatureOrganizationUsage(x.OrganizationId, o.Name, plan.Id, plan.Name, x.Uses, x.Last);
            })
            .ToList());
    }

    public async Task<Result<TenantProductDto>> TenantAsync(Guid organizationId, int days, CancellationToken ct)
    {
        if (!await db.Organizations.AnyAsync(o => o.Id == organizationId, ct))
            return Error.NotFound("Organização não encontrada.");
        days = ClampDays(days);
        var (from, _, _) = Period(days);

        var usage = await db.FeatureUsage.AsNoTracking()
            .Where(u => u.OrganizationId == organizationId)
            .GroupBy(u => u.Feature)
            .Select(g => new { Feature = g.Key, Uses = g.Sum(u => u.Day >= from ? u.Count : 0), Last = g.Max(u => u.Day) })
            .ToDictionaryAsync(x => x.Feature, ct);

        var features = FeatureCatalog.All.Select(f => usage.TryGetValue(f.Key, out var u)
                ? new TenantFeatureUse(f.Key, f.Name, f.Area, f.Baseline, u.Uses, u.Last)
                : new TenantFeatureUse(f.Key, f.Name, f.Area, f.Baseline, 0, null))
            .ToList();

        var nps = await ResponsesAsync(organizationId, null, TenantItems, ct);
        var suggestions = await SuggestionsAsync(organizationId, null, null, TenantItems, ct);
        return new TenantProductDto(days, features, nps, suggestions);
    }

    public async Task<VoiceOfCustomerDto> VoiceAsync(int days, CancellationToken ct)
    {
        days = ClampDays(days);
        var now = clock.GetUtcNow();
        var from = now.AddDays(-days);
        var previousFrom = from.AddDays(-days);

        var scores = await db.NpsResponses.AsNoTracking()
            .Where(r => r.CreatedAt > previousFrom)
            .Select(r => new { r.Score, r.CreatedAt })
            .ToListAsync(ct);
        var current = scores.Where(s => s.CreatedAt > from).ToList();
        var answered = current.Where(s => s.Score is not null).Select(s => s.Score!.Value).ToList();
        var previous = scores.Where(s => s.CreatedAt <= from && s.Score is not null).Select(s => s.Score!.Value).ToList();

        var distribution = new int[11];
        foreach (var s in answered)
            distribution[s]++;

        var summary = new NpsSummary(
            answered.Count, Nps(answered),
            answered.Count(s => s >= 9), answered.Count(s => s is 7 or 8), answered.Count(s => s <= 6),
            current.Count(s => s.Score is null), distribution, Nps(previous), previous.Count);

        var responses = await ResponsesAsync(null, from, MaxResponses, ct);
        return new VoiceOfCustomerDto(days, summary, responses);
    }

    /// <summary>% de promotores (9–10) menos % de detratores (0–6), arredondado.</summary>
    public static int? Nps(IReadOnlyCollection<int> scores) =>
        scores.Count == 0 ? null
            : (int)Math.Round((scores.Count(s => s >= 9) - scores.Count(s => s <= 6)) * 100.0 / scores.Count, MidpointRounding.AwayFromZero);

    public async Task<SuggestionListDto> SuggestionsAsync(string? status, CancellationToken ct)
    {
        var counts = await db.Suggestions.AsNoTracking()
            .GroupBy(s => s.Status)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var allCounts = SuggestionStatus.All.ToDictionary(s => s, s => counts.GetValueOrDefault(s));

        // Sem filtro (ou "open"): as que ainda pedem ação. "all" traz todas.
        var statuses = status switch
        {
            null or "" or "open" => SuggestionStatus.Open,
            "all" => SuggestionStatus.All,
            _ when SuggestionStatus.All.Contains(status) => [status],
            _ => SuggestionStatus.Open,
        };
        var items = await SuggestionsAsync(null, statuses, null, MaxSuggestions, ct);
        return new SuggestionListDto(allCounts, items);
    }

    public async Task<Result<SuggestionItem>> SetSuggestionStatusAsync(Guid id, SuggestionStatusRequest req, CancellationToken ct)
    {
        if (req.Status is not { } status || !SuggestionStatus.All.Contains(status))
            return Error.Validation("status", "Situação inválida.");
        var suggestion = await db.Suggestions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (suggestion is null)
            return Error.NotFound("Sugestão não encontrada.");
        if (suggestion.Status != status)
        {
            suggestion.Status = status;
            suggestion.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }
        return (await SuggestionsAsync(null, null, id, 1, ct))[0];
    }

    // ---------- Consultas com organização e pessoa ----------

    private async Task<List<NpsResponseItem>> ResponsesAsync(Guid? organizationId, DateTimeOffset? since, int take, CancellationToken ct)
    {
        var q = db.NpsResponses.AsNoTracking().Where(r => r.Score != null);
        if (organizationId is { } orgId)
            q = q.Where(r => r.OrganizationId == orgId);
        if (since is { } s)
            q = q.Where(r => r.CreatedAt > s);
        var rows = await (
                from r in q
                join o in db.Organizations on r.OrganizationId equals o.Id
                join u in db.Users on r.UserId equals u.Id
                orderby r.CreatedAt descending
                select new { r.Id, r.Score, r.Comment, r.CreatedAt, OrgId = o.Id, OrgName = o.Name, UserId = u.Id, u.Name, u.Email, u.Role })
            .Take(take).ToListAsync(ct);
        return rows.Select(x => new NpsResponseItem(x.Id, x.Score!.Value, x.Comment, x.CreatedAt, x.OrgId, x.OrgName,
            new FeedbackPerson(x.UserId, x.Name, x.Email ?? "", x.Role.ToString()))).ToList();
    }

    private async Task<List<SuggestionItem>> SuggestionsAsync(
        Guid? organizationId, IReadOnlyList<string>? statuses, Guid? id, int take, CancellationToken ct)
    {
        var q = db.Suggestions.AsNoTracking();
        if (organizationId is { } orgId)
            q = q.Where(s => s.OrganizationId == orgId);
        if (statuses is not null)
            q = q.Where(s => statuses.Contains(s.Status));
        if (id is { } suggestionId)
            q = q.Where(s => s.Id == suggestionId);
        var rows = await (
                from s in q
                join o in db.Organizations on s.OrganizationId equals o.Id
                join u in db.Users on s.UserId equals u.Id
                orderby s.CreatedAt descending
                select new { s.Id, s.Text, s.Page, s.Status, s.CreatedAt, s.UpdatedAt, OrgId = o.Id, OrgName = o.Name, o.PlanId, UserId = u.Id, u.Name, u.Email, u.Role })
            .Take(take).ToListAsync(ct);
        return rows.Select(x =>
        {
            var plan = Plans.Get(x.PlanId);
            return new SuggestionItem(x.Id, x.Text, x.Page, x.Status, x.CreatedAt, x.UpdatedAt, x.OrgId, x.OrgName, plan.Id, plan.Name,
                new FeedbackPerson(x.UserId, x.Name, x.Email ?? "", x.Role.ToString()));
        }).ToList();
    }
}

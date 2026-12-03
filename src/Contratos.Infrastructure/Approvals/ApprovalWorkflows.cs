using Contratos.Domain.Approvals;
using Contratos.Domain.Contracts;
using Contratos.Domain.Users;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Approvals;

/// <summary>Consultas do fluxo de aprovação usadas por contratos, painel e avisos.</summary>
internal static class ApprovalWorkflows
{
    /// <summary>Fluxo vigente da organização. Sem nada salvo, vale o padrão, ligado.</summary>
    public static async Task<(bool Active, ApprovalFlow Flow)> CurrentAsync(AppDbContext db, Guid organizationId, CancellationToken ct)
    {
        // Filtro explícito pela organização: serve também ao worker, que não tem tenant.
        var saved = await db.ApprovalWorkflows.IgnoreQueryFilters().AsNoTracking()
            .Where(w => w.OrganizationId == organizationId)
            .Select(w => new { w.Active, w.Flow })
            .SingleOrDefaultAsync(ct);
        return saved is null ? (true, ApprovalFlow.Default) : (saved.Active, saved.Flow);
    }

    /// <summary>Rascunhos em análise que esperam uma ação de quem está vendo (perfil, pessoa ou "quem criou").</summary>
    public static async Task<List<Guid>> AwaitingAsync(AppDbContext db, Guid userId, UserRole? role, int limit, CancellationToken ct)
    {
        // Poucos por organização (só os em análise): a regra de quem pode agir é avaliada aqui, não no banco.
        var candidates = await db.Contracts.AsNoTracking()
            .Where(c => c.Status == ContractStatus.Draft && c.ApprovalStageKind == ApprovalStageKind.Review)
            .OrderBy(c => c.UpdatedAt)
            .Select(c => new { c.Id, c.ApprovalFlow, c.ApprovalStageId, c.CreatedBy })
            .Take(1000)
            .ToListAsync(ct);
        return candidates
            .Where(c => c.ApprovalFlow is not null && c.ApprovalStageId is not null
                && c.ApprovalFlow.From(c.ApprovalStageId).Any(t => CanPerform(t, userId, role, c.CreatedBy)))
            .Select(c => c.Id)
            .Take(limit)
            .ToList();
    }

    public static bool CanPerform(ApprovalTransition t, Guid userId, UserRole? role, Guid contractCreator) =>
        role is { } r ? t.CanBePerformedBy(userId, r, contractCreator) : t.UserIds.Contains(userId) && !(t.BlockCreator && userId == contractCreator);

    public static string RolePlural(UserRole role) => role switch
    {
        UserRole.Admin => "Admins",
        UserRole.Editor => "Editores",
        UserRole.Leitor => "Leitores",
        _ => role.ToString(),
    };

    /// <summary>"Admins", "Marina Costa", "quem criou o contrato": quem pode fazer alguma destas ações.</summary>
    public static IReadOnlyList<string> DescribeActors(IEnumerable<ApprovalTransition> transitions, IReadOnlyDictionary<Guid, string> names)
    {
        var list = transitions.ToList();
        var parts = new List<string>();
        foreach (var role in list.SelectMany(t => t.Roles).Distinct().Order())
            parts.Add(RolePlural(role));
        foreach (var id in list.SelectMany(t => t.UserIds).Distinct())
            if (names.TryGetValue(id, out var name))
                parts.Add(name);
        if (list.Any(t => t.Creator))
            parts.Add("quem criou o contrato");
        return parts.Distinct().ToList();
    }
}

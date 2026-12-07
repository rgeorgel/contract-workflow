using Contratos.Application.Common;
using Contratos.Domain.Templates;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Users;

/// <summary>
/// Visibilidade por departamento do lado do código. Os contratos já vêm filtrados pelo filtro global
/// (<see cref="AppDbContext.Filters.Department"/>); aqui ficam os templates, a escolha do departamento de um
/// contrato e o departamento padrão de um contrato novo.
/// </summary>
internal sealed class DepartmentScope(AppDbContext db, ICurrentTenant tenant)
{
    private bool? _restricted;
    private IReadOnlyCollection<Guid>? _mine;

    /// <summary>A visão de quem está pedindo é limitada aos departamentos (opção ligada e não é Admin)?</summary>
    public async Task<bool> IsRestrictedAsync(CancellationToken ct)
    {
        if (_restricted is { } known)
            return known;
        if (db.CurrentDepartmentScopedUserId is null || tenant.OrganizationId is not { } orgId)
            return (_restricted = false).Value;
        return (_restricted = await db.Organizations.AsNoTracking()
            .AnyAsync(o => o.Id == orgId && o.DepartmentVisibility, ct)).Value;
    }

    /// <summary>Departamentos de quem está pedindo (vazio sem usuário: chave de API, worker).</summary>
    public async Task<IReadOnlyCollection<Guid>> MineAsync(CancellationToken ct)
    {
        if (_mine is not null)
            return _mine;
        if (tenant.UserId is not { } me)
            return _mine = [];
        return _mine = await db.DepartmentMembers.AsNoTracking().Where(m => m.UserId == me).Select(m => m.DepartmentId).ToListAsync(ct);
    }

    /// <summary>Templates que quem está pedindo enxerga: os de toda a empresa, os dos departamentos dele e os que criou.</summary>
    public async Task<IQueryable<Template>> VisibleTemplatesAsync(IQueryable<Template> query, CancellationToken ct)
    {
        if (!await IsRestrictedAsync(ct))
            return query;
        var mine = await MineAsync(ct);
        var me = tenant.UserId;
        return query.Where(t => t.DepartmentId == null || t.CreatedBy == me || mine.Contains(t.DepartmentId.Value));
    }

    public async Task<bool> CanSeeTemplateAsync(Template template, CancellationToken ct) =>
        template.DepartmentId is not { } id
        || template.CreatedBy == tenant.UserId
        || !await IsRestrictedAsync(ct)
        || (await MineAsync(ct)).Contains(id);

    /// <summary>
    /// Confere o departamento escolhido para um contrato ou template. Null (toda a empresa) sempre vale; Admin
    /// (e a chave de API) escolhe qualquer um; Editor só um dos departamentos dele. Devolve a mensagem de erro.
    /// </summary>
    public async Task<string?> CheckChoiceAsync(Guid? departmentId, CancellationToken ct)
    {
        if (departmentId is not { } id)
            return null;
        if (!await db.Departments.AsNoTracking().AnyAsync(d => d.Id == id, ct))
            return "O departamento não existe mais. Recarregue a página.";
        if (tenant.IsAdmin() || tenant.UserId is null)
            return null;
        return (await MineAsync(ct)).Contains(id) ? null : "Escolha um dos seus departamentos ou toda a empresa.";
    }

    /// <summary>
    /// Departamento de um contrato novo quando ninguém escolheu: o do template; senão, o único departamento de quem
    /// cria, se ele for de um só. Assim os contratos já nascem separados, e ligar a visibilidade depois não abre nada.
    /// </summary>
    public async Task<Guid?> DefaultForNewContractAsync(Guid? templateDepartmentId, CancellationToken ct)
    {
        if (templateDepartmentId is { } fromTemplate)
            return fromTemplate;
        // Pela API, o "usuário" é o dono da chave: o departamento dele não diz nada sobre o contrato.
        if (tenant.ApiKeyId is not null)
            return null;
        var mine = await MineAsync(ct);
        return mine.Count == 1 ? mine.First() : null;
    }

    /// <summary>Nomes dos departamentos pelo id (para as telas e a linha do tempo).</summary>
    public async Task<Dictionary<Guid, string>> NamesAsync(CancellationToken ct) =>
        await db.Departments.AsNoTracking().ToDictionaryAsync(d => d.Id, d => d.Name, ct);
}

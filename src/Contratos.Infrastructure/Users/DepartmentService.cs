using System.Globalization;
using System.Text;
using Contratos.Application.Common;
using Contratos.Application.Users;
using Contratos.Domain.Contracts;
using Contratos.Domain.Users;
using Contratos.Infrastructure.Approvals;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Users;

internal sealed class DepartmentService(AppDbContext db, ICurrentTenant tenant) : IDepartmentService
{
    private static readonly Error NotFound = Error.NotFound("Departamento não encontrado.");

    public async Task<IReadOnlyList<DepartmentDto>> ListAsync(CancellationToken ct)
    {
        var departments = await db.Departments.AsNoTracking().OrderBy(d => d.Name).ToListAsync(ct);
        var members = await db.DepartmentMembers.AsNoTracking().ToListAsync(ct);
        var (_, flow) = await ApprovalWorkflows.CurrentAsync(db, tenant.RequireOrganizationId(), ct);
        // Admin: o filtro de departamento não esconde nada (e os de teste da API ficam fora pelo filtro da organização).
        var contracts = await db.Contracts.Where(c => c.DepartmentId != null)
            .GroupBy(c => c.DepartmentId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var templates = await db.Templates.Where(t => t.DepartmentId != null && t.ArchivedAt == null)
            .GroupBy(t => t.DepartmentId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        return departments.Select(d => new DepartmentDto(
            d.Id, d.Name, d.Description,
            members.Where(m => m.DepartmentId == d.Id).Select(m => m.UserId).ToList(),
            flow.Transitions.Where(t => t.Departments.Contains(d.Id)).Select(t => t.Name).ToList(),
            contracts.GetValueOrDefault(d.Id), templates.GetValueOrDefault(d.Id))).ToList();
    }

    public async Task<DepartmentOptions> OptionsAsync(CancellationToken ct)
    {
        var orgId = tenant.RequireOrganizationId();
        var visibility = await db.Organizations.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DepartmentVisibility).SingleAsync(ct);
        var me = tenant.UserId;
        var mine = await db.DepartmentMembers.AsNoTracking().Where(m => m.UserId == me).Select(m => m.DepartmentId).ToListAsync(ct);
        var all = await db.Departments.AsNoTracking().OrderBy(d => d.Name).Select(d => new { d.Id, d.Name }).ToListAsync(ct);
        return new DepartmentOptions(visibility, tenant.IsAdmin(),
            all.Select(d => new DepartmentOption(d.Id, d.Name, mine.Contains(d.Id))).ToList());
    }

    public async Task<Result<DepartmentOptions>> SetVisibilityAsync(SetDepartmentVisibilityRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return Error.Forbidden("Só um Admin liga ou desliga a visibilidade por departamento.");
        var orgId = tenant.RequireOrganizationId();
        var org = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
        org.SetDepartmentVisibility(req.Enabled);
        await db.SaveChangesAsync(ct);
        return await OptionsAsync(ct);
    }

    public async Task<Result<DepartmentDto>> CreateAsync(SaveDepartmentRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return Error.Forbidden("Só um Admin cuida dos departamentos.");
        var errors = await ValidateAsync(req, null, ct);
        if (await db.Departments.CountAsync(ct) >= Department.MaxPerOrganization)
            errors.Add("name", $"Use no máximo {Department.MaxPerOrganization} departamentos.");
        if (!errors.IsEmpty)
            return Error.Validation(errors);

        var department = new Department(tenant.RequireOrganizationId(), req.Name!, req.Description);
        db.Departments.Add(department);
        if (await SaveAsync(ct) is { } conflict)
            return conflict;
        return await DtoAsync(department.Id, ct);
    }

    public async Task<Result<DepartmentDto>> UpdateAsync(Guid id, SaveDepartmentRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return Error.Forbidden("Só um Admin cuida dos departamentos.");
        var department = await db.Departments.SingleOrDefaultAsync(d => d.Id == id, ct);
        if (department is null)
            return NotFound;
        var errors = await ValidateAsync(req, id, ct);
        if (!errors.IsEmpty)
            return Error.Validation(errors);

        department.Rename(req.Name!, req.Description);
        if (await SaveAsync(ct) is { } conflict)
            return conflict;
        return await DtoAsync(id, ct);
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return Error.Forbidden("Só um Admin cuida dos departamentos.");
        var department = await db.Departments.SingleOrDefaultAsync(d => d.Id == id, ct);
        if (department is null)
            return NotFound;

        // Sem o departamento, a ação do fluxo poderia ficar sem ninguém para fazê-la e o contrato, preso.
        var (_, flow) = await ApprovalWorkflows.CurrentAsync(db, department.OrganizationId, ct);
        var actions = flow.Transitions.Where(t => t.Departments.Contains(id)).Select(t => $"“{t.Name}”").ToList();
        if (actions.Count > 0)
            return Error.Conflict(
                $"O departamento {department.Name} está no fluxo de aprovação ({string.Join(", ", actions)}). Tire-o do fluxo antes de excluir.",
                "department_in_use");
        var inFlight = (await db.Contracts.AsNoTracking()
                .Where(c => c.Status == ContractStatus.Draft && c.ApprovalFlow != null)
                .Select(c => c.ApprovalFlow)
                .ToListAsync(ct))
            .Count(f => f!.Transitions.Any(t => t.Departments.Contains(id)));
        if (inFlight > 0)
            return Error.Conflict(
                $"{(inFlight == 1 ? "Um contrato em aprovação depende" : $"{inFlight} contratos em aprovação dependem")} do departamento {department.Name}. Exclua depois que eles forem aprovados ou devolvidos.",
                "department_in_use");

        db.Departments.Remove(department); // as participações vão em cascata
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }

    public async Task<Result<UserListItem>> SetUserDepartmentsAsync(Guid userId, SetUserDepartmentsRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return Error.Forbidden("Só um Admin muda os departamentos das pessoas.");
        var orgId = tenant.RequireOrganizationId();
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == userId && u.OrganizationId == orgId, ct);
        if (user is null)
            return Error.NotFound("Usuário não encontrado.");

        var wanted = (req.DepartmentIds ?? []).Distinct().ToList();
        if (await UnknownAsync(wanted, ct))
            return Error.Validation("departmentIds", "Um dos departamentos não existe mais. Recarregue a página.");

        var current = await db.DepartmentMembers.Where(m => m.UserId == userId).ToListAsync(ct);
        db.DepartmentMembers.RemoveRange(current.Where(m => !wanted.Contains(m.DepartmentId)));
        foreach (var id in wanted.Where(id => current.All(m => m.DepartmentId != id)))
            db.DepartmentMembers.Add(new DepartmentMember(orgId, id, userId));
        await db.SaveChangesAsync(ct);

        return UserService.ToItem(user, tenant.UserId, wanted);
    }

    /// <summary>Algum dos ids não é um departamento desta organização?</summary>
    internal async Task<bool> UnknownAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        ids.Count > 0 && await db.Departments.CountAsync(d => ids.Contains(d.Id), ct) != ids.Count;

    private async Task<ValidationErrors> ValidateAsync(SaveDepartmentRequest req, Guid? id, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        var name = req.Name?.Trim() ?? "";
        if (name.Length < 2)
            errors.Add("name", "Dê um nome ao departamento, ex.: Jurídico.");
        else if (name.Length > Department.NameMaxLength)
            errors.Add("name", $"Use no máximo {Department.NameMaxLength} caracteres.");
        else
        {
            var key = Comparable(name);
            var names = await db.Departments.Where(d => d.Id != id).Select(d => d.Name).ToListAsync(ct);
            if (names.Any(n => Comparable(n) == key))
                errors.Add("name", "Já existe um departamento com este nome.");
        }
        if (req.Description?.Trim().Length > Department.DescriptionMaxLength)
            errors.Add("description", $"Use no máximo {Department.DescriptionMaxLength} caracteres.");
        return errors;
    }

    /// <summary>"Jurídico" e "juridico" são o mesmo departamento.</summary>
    private static string Comparable(string name)
    {
        var decomposed = name.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        return new string(decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    }

    private async Task<Error?> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            return Error.Validation("name", "Já existe um departamento com este nome.");
        }
    }

    private async Task<DepartmentDto> DtoAsync(Guid id, CancellationToken ct) => (await ListAsync(ct)).Single(d => d.Id == id);
}

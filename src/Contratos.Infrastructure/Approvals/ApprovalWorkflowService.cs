using Contratos.Application.Approvals;
using Contratos.Application.Common;
using Contratos.Domain.Approvals;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Approvals;

internal sealed class ApprovalWorkflowService(AppDbContext db, ICurrentTenant tenant) : IApprovalWorkflowService
{
    public async Task<ApprovalWorkflowDto> GetAsync(CancellationToken ct)
    {
        var saved = await db.ApprovalWorkflows.AsNoTracking().SingleOrDefaultAsync(ct);
        return await ToDtoAsync(saved, ct);
    }

    public async Task<Result<ApprovalWorkflowDto>> SaveAsync(SaveApprovalWorkflowRequest req, uint? expectedRowVersion, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return Error.Forbidden("Só um Admin muda o fluxo de aprovação.");
        if (req.Flow is null)
            return Error.Validation("flow", "Envie o desenho do fluxo.");

        var flow = Sanitize(req.Flow);
        var errors = new ValidationErrors();
        foreach (var message in flow.Validate())
            errors.Add("flow", message);

        // As pessoas escolhidas precisam ser da organização (e ativas: desativado não aprova nada).
        var orgId = tenant.RequireOrganizationId();
        var userIds = flow.Transitions.SelectMany(t => t.UserIds).Distinct().ToList();
        if (userIds.Count > 0)
        {
            var known = await db.Users
                .Where(u => u.OrganizationId == orgId && userIds.Contains(u.Id) && u.DeactivatedAt == null && u.PasswordHash != null)
                .Select(u => u.Id).ToListAsync(ct);
            if (known.Count != userIds.Count)
                errors.Add("flow", "Uma das pessoas escolhidas não está mais ativa na organização. Revise quem pode fazer cada ação.");
        }
        var departmentIds = flow.Transitions.SelectMany(t => t.Departments).Distinct().ToList();
        if (departmentIds.Count > 0 && await db.Departments.CountAsync(d => departmentIds.Contains(d.Id), ct) != departmentIds.Count)
            errors.Add("flow", "Um dos departamentos escolhidos foi excluído. Revise quem pode fazer cada ação.");
        if (!errors.IsEmpty)
            return Error.Validation(errors, "O fluxo ainda não pode ser salvo.");

        var workflow = await db.ApprovalWorkflows.SingleOrDefaultAsync(ct);
        if (workflow is null)
        {
            // Primeiro salvamento: quem leu o padrão (versão 0) é quem pode criar.
            if (expectedRowVersion is { } v && v != 0)
                return Error.Concurrency();
            workflow = new ApprovalWorkflow(orgId);
            db.ApprovalWorkflows.Add(workflow);
        }
        else if (expectedRowVersion is { } expected)
            db.Entry(workflow).Property(w => w.RowVersion).OriginalValue = expected;

        var turningOff = workflow.Active && !req.Active;
        workflow.Update(flow, req.Active, tenant.RequireUserId());

        // Desligado: ninguém fica preso esperando uma aprovação que não existe mais.
        if (turningOff)
        {
            var inApproval = await db.Contracts
                .Where(c => c.Status == ContractStatus.Draft && c.ApprovalStageKind != null)
                .ToListAsync(ct);
            foreach (var contract in inApproval)
            {
                var stage = contract.ApprovalStageName;
                if (contract.ResetApproval())
                    db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.ApprovalReset, actorUserId: tenant.UserId,
                        payload: new() { ["from"] = stage }));
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException
            || e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            // Outra pessoa salvou antes (ou criou o primeiro registro ao mesmo tempo).
            return Error.Concurrency();
        }
        return await ToDtoAsync(workflow, ct);
    }

    /// <summary>Listas nulas viram vazias e os nomes perdem espaços sobrando, antes de validar.</summary>
    private static ApprovalFlow Sanitize(ApprovalFlow flow) => new ApprovalFlow(
        (flow.Stages ?? []).Where(s => s is not null).Select(s => s with { Id = s.Id ?? "", Name = s.Name ?? "" }).ToList(),
        (flow.Transitions ?? []).Where(t => t is not null).Select(t => t with
        {
            Id = t.Id ?? "", From = t.From ?? "", To = t.To ?? "", Name = t.Name ?? "",
            Roles = t.Roles ?? [], UserIds = t.UserIds ?? [], DepartmentIds = t.DepartmentIds ?? [],
        }).ToList()).Normalized();

    private async Task<ApprovalWorkflowDto> ToDtoAsync(ApprovalWorkflow? saved, CancellationToken ct)
    {
        var orgId = tenant.RequireOrganizationId();
        var members = await db.Users
            .Where(u => u.OrganizationId == orgId && u.DeactivatedAt == null && u.PasswordHash != null)
            .OrderBy(u => u.Name)
            .Select(u => new ApprovalMemberDto(u.Id, u.Name, u.Role))
            .ToListAsync(ct);
        // Pessoas não desativadas: quem ainda vai aceitar o convite também conta, porque já aprova ao entrar.
        var notDeactivated = await db.Users.Where(u => u.OrganizationId == orgId && u.DeactivatedAt == null).Select(u => u.Id).ToListAsync(ct);
        var memberships = await db.DepartmentMembers.AsNoTracking().ToListAsync(ct);
        var departments = (await db.Departments.AsNoTracking().OrderBy(d => d.Name).ToListAsync(ct))
            .Select(d => new ApprovalDepartmentDto(d.Id, d.Name, memberships.Count(m => m.DepartmentId == d.Id
                && notDeactivated.Contains(m.UserId))))
            .ToList();
        var inApproval = await db.Contracts.CountAsync(c => c.Status == ContractStatus.Draft && c.ApprovalStageKind != null, ct);
        var updatedBy = saved?.UpdatedBy is { } by
            ? await db.Users.Where(u => u.Id == by).Select(u => u.Name).SingleOrDefaultAsync(ct)
            : null;

        return new ApprovalWorkflowDto(
            saved?.Active ?? true, saved is null, saved?.Flow ?? ApprovalFlow.Default, ApprovalFlow.Default,
            members, inApproval, saved?.UpdatedAt, updatedBy, tenant.IsAdmin(), saved?.RowVersion ?? 0, departments);
    }
}

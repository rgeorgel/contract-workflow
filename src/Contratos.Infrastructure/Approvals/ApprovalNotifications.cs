using Contratos.Application.Email;
using Contratos.Domain.Approvals;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contratos.Infrastructure.Approvals;

/// <param name="StageId">Status de destino. Se o contrato já saiu dele quando o aviso for processado, ninguém é avisado.</param>
public sealed record ApprovalNotifyMessage(
    Guid ContractId, string StageId, string StageName, ApprovalStageKind StageKind,
    string ActionName, Guid? ActorUserId, string? Comment);

/// <summary>
/// E-mails do fluxo (pela outbox, depois da ação gravada): quem pode agir na etapa nova, ou quem criou o contrato
/// quando ele foi aprovado ou voltou para o rascunho. Quem fez a ação não recebe aviso da própria ação.
/// </summary>
internal static class ApprovalNotifications
{
    private const int MaxRecipients = 50;

    public static async Task SendAsync(IServiceProvider services, AppDbContext db, ApprovalNotifyMessage msg, CancellationToken ct)
    {
        var contract = await db.Contracts.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(c => c.Id == msg.ContractId, ct);
        if (contract is not { IsDraft: true, IsInTrash: false })
            return; // enviado, cancelado ou excluído antes do aviso sair
        var stillThere = msg.StageKind == ApprovalStageKind.Start
            ? contract.ApprovalStageId is null
            : contract.ApprovalStageId == msg.StageId;
        if (!stillThere)
            return; // já andou de novo: o aviso da ação seguinte é que vale

        var users = await db.Users
            .Where(u => u.OrganizationId == contract.OrganizationId && u.DeactivatedAt == null
                && u.PasswordHash != null && u.EmailConfirmed && u.Email != null)
            .Select(u => new { u.Id, u.Email, u.Name, u.Role })
            .ToListAsync(ct);
        var actorName = msg.ActorUserId is { } actorId
            ? await db.Users.Where(u => u.Id == actorId).Select(u => u.Name).SingleOrDefaultAsync(ct)
            : null;

        var app = services.GetRequiredService<IOptions<AppOptions>>().Value;
        var email = services.GetRequiredService<IEmailSender>();
        var link = $"{app.PublicBaseUrl.TrimEnd('/')}/contract.html?id={contract.Id}";

        if (msg.StageKind == ApprovalStageKind.Review)
        {
            var transitions = contract.ApprovalFlow?.From(msg.StageId).ToList() ?? [];
            // Sem tenant no worker: filtro explícito pela organização do contrato.
            var departments = (await db.DepartmentMembers.IgnoreQueryFilters().AsNoTracking()
                    .Where(m => m.OrganizationId == contract.OrganizationId)
                    .ToListAsync(ct))
                .ToLookup(m => m.UserId, m => m.DepartmentId);
            var recipients = users
                .Where(u => u.Id != msg.ActorUserId
                    && transitions.Any(t => t.CanBePerformedBy(u.Id, u.Role, contract.CreatedBy, departments[u.Id].ToList())))
                .Take(MaxRecipients);
            foreach (var u in recipients)
                await email.SendAsync(ApprovalEmails.Requested(app.ProductName, u.Email!, u.Name, contract.Number, contract.Title,
                    actorName, msg.StageName, msg.Comment, link), ct);
            return;
        }

        var creator = users.SingleOrDefault(u => u.Id == contract.CreatedBy);
        if (creator is null || creator.Id == msg.ActorUserId)
            return;
        await email.SendAsync(msg.StageKind == ApprovalStageKind.Approved
            ? ApprovalEmails.Approved(app.ProductName, creator.Email!, creator.Name, contract.Number, contract.Title, actorName, msg.StageName, msg.Comment, link)
            : ApprovalEmails.Returned(app.ProductName, creator.Email!, creator.Name, contract.Number, contract.Title, actorName, msg.ActionName, msg.Comment, link), ct);
    }
}

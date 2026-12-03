using Contratos.Application.Common;
using Contratos.Domain.Approvals;
using Contratos.Domain.Users;

namespace Contratos.Application.Approvals;

/// <summary>Quem pode aparecer nas ações do fluxo (usuários ativos da organização).</summary>
public sealed record ApprovalMemberDto(Guid Id, string Name, UserRole Role);

/// <summary>Departamento que pode aparecer nas ações do fluxo. <paramref name="MemberCount"/>: pessoas nele, ativas ou convidadas.</summary>
public sealed record ApprovalDepartmentDto(Guid Id, string Name, int MemberCount);

/// <param name="IsDefault">Nunca foi salvo: vale o fluxo padrão.</param>
/// <param name="DefaultFlow">Para o botão "Restaurar o padrão" do editor.</param>
/// <param name="ContractsInApproval">Rascunhos em análise ou aprovados agora (voltam a rascunho se o fluxo for desligado).</param>
/// <param name="CanEdit">Só o Admin muda o fluxo; os outros perfis veem o desenho.</param>
public sealed record ApprovalWorkflowDto(
    bool Active, bool IsDefault, ApprovalFlow Flow, ApprovalFlow DefaultFlow,
    IReadOnlyList<ApprovalMemberDto> Members, int ContractsInApproval,
    DateTimeOffset? UpdatedAt, string? UpdatedByName, bool CanEdit, uint RowVersion,
    IReadOnlyList<ApprovalDepartmentDto>? Departments = null);

public sealed record SaveApprovalWorkflowRequest(bool Active, ApprovalFlow? Flow);

public interface IApprovalWorkflowService
{
    Task<ApprovalWorkflowDto> GetAsync(CancellationToken ct);
    /// <summary>Grava o desenho (If-Match opcional). Desligar o fluxo devolve os contratos em análise ao rascunho.</summary>
    Task<Result<ApprovalWorkflowDto>> SaveAsync(SaveApprovalWorkflowRequest request, uint? expectedRowVersion, CancellationToken ct);
}

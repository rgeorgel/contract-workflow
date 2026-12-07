using Contratos.Application.Common;
using Contratos.Domain.Users;

namespace Contratos.Application.Users;

/// <param name="DepartmentIds">Departamentos da pessoa (Jurídico, Contabilidade...).</param>
public sealed record UserListItem(
    Guid Id, string Name, string Email, UserRole Role, string Status, DateTimeOffset CreatedAt, bool IsCurrentUser,
    IReadOnlyList<Guid>? DepartmentIds = null);

/// <param name="DepartmentIds">Departamentos em que a pessoa já entra (opcional).</param>
public sealed record InviteUserRequest(string? Name, string? Email, UserRole? Role, List<Guid>? DepartmentIds = null);
public sealed record UpdateUserRequest(UserRole? Role, bool? Active);

public sealed record InviteInfo(string OrganizationName, string Email, string Name);
public sealed record AcceptInviteRequest(Guid UserId, string? Token, string? Name, string? Password);

public static class UserStatus
{
    public const string Active = "Ativo";
    public const string Invited = "Convidado";
    public const string Deactivated = "Desativado";
}

/// <summary>Gestão de usuários da organização atual (Admin) e aceite de convites.</summary>
public interface IUserService
{
    Task<IReadOnlyList<UserListItem>> ListAsync(CancellationToken ct);
    Task<Result<UserListItem>> InviteAsync(InviteUserRequest request, CancellationToken ct);
    Task<Result> ResendInviteAsync(Guid userId, CancellationToken ct);
    Task<Result<UserListItem>> UpdateAsync(Guid userId, UpdateUserRequest request, CancellationToken ct);
    Task<Result> CancelInviteAsync(Guid userId, CancellationToken ct);

    Task<Result<InviteInfo>> GetInviteAsync(Guid userId, string token, CancellationToken ct);
    Task<Result<Guid>> AcceptInviteAsync(AcceptInviteRequest request, CancellationToken ct);
}

/// <param name="MemberIds">Pessoas do departamento (ativas, convidadas ou desativadas).</param>
/// <param name="ApprovalActions">Ações do fluxo de aprovação que o departamento pode fazer.</param>
/// <param name="ContractCount">Contratos do departamento (fora da lixeira): ao excluir, passam a ser de toda a empresa.</param>
/// <param name="TemplateCount">Templates do departamento: ao excluir, passam a ser de toda a empresa.</param>
public sealed record DepartmentDto(Guid Id, string Name, string? Description, IReadOnlyList<Guid> MemberIds, IReadOnlyList<string> ApprovalActions,
    int ContractCount = 0, int TemplateCount = 0);

/// <summary>Um departamento para escolher no contrato ou no template; <paramref name="Mine"/>: quem está vendo é dele.</summary>
public sealed record DepartmentOption(Guid Id, string Name, bool Mine);

/// <summary>
/// Para os seletores de departamento (qualquer perfil). <paramref name="Visibility"/>: a visibilidade por departamento
/// está ligada. <paramref name="CanChooseAny"/>: Admin escolhe qualquer departamento; os outros, só os seus.
/// </summary>
public sealed record DepartmentOptions(bool Visibility, bool CanChooseAny, IReadOnlyList<DepartmentOption> Departments);

public sealed record SetDepartmentVisibilityRequest(bool Enabled);

public sealed record SaveDepartmentRequest(string? Name, string? Description);
public sealed record SetUserDepartmentsRequest(List<Guid>? DepartmentIds);

/// <summary>
/// Departamentos da organização (Admin): áreas como Jurídico e Contabilidade, usadas no fluxo de aprovação.
/// Não mudam o perfil de acesso de ninguém.
/// </summary>
public interface IDepartmentService
{
    Task<IReadOnlyList<DepartmentDto>> ListAsync(CancellationToken ct);
    Task<Result<DepartmentDto>> CreateAsync(SaveDepartmentRequest request, CancellationToken ct);
    Task<Result<DepartmentDto>> UpdateAsync(Guid id, SaveDepartmentRequest request, CancellationToken ct);
    /// <summary>Recusa enquanto o fluxo de aprovação (ou um contrato em análise) depender do departamento.</summary>
    Task<Result> DeleteAsync(Guid id, CancellationToken ct);
    /// <summary>Troca os departamentos de uma pessoa (vale também para o próprio Admin).</summary>
    Task<Result<UserListItem>> SetUserDepartmentsAsync(Guid userId, SetUserDepartmentsRequest request, CancellationToken ct);
    /// <summary>Departamentos para escolher (qualquer perfil) e se a visibilidade por departamento está ligada.</summary>
    Task<DepartmentOptions> OptionsAsync(CancellationToken ct);
    /// <summary>Admin: liga ou desliga "cada departamento vê só o que é dele".</summary>
    Task<Result<DepartmentOptions>> SetVisibilityAsync(SetDepartmentVisibilityRequest request, CancellationToken ct);
}

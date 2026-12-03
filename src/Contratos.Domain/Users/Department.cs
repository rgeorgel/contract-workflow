namespace Contratos.Domain.Users;

/// <summary>
/// Área da empresa (Jurídico, Contabilidade...). Não muda o que a pessoa pode fazer no sistema, que continua sendo o
/// perfil (<see cref="UserRole"/>): serve para dizer, no fluxo de aprovação, que "alguém do Jurídico" aprova.
/// Quem entra ou sai do departamento passa a poder (ou deixa de poder) agir na hora, até em contratos já em análise.
/// </summary>
public sealed class Department
{
    public const int NameMaxLength = 40;
    public const int DescriptionMaxLength = 200;
    public const int MaxPerOrganization = 30;

    private Department() { } // EF Core

    public Department(Guid organizationId, string name, string? description)
    {
        Id = Guid.CreateVersion7();
        OrganizationId = organizationId;
        CreatedAt = DateTimeOffset.UtcNow;
        Rename(name, description);
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public string Name { get; private set; } = null!;
    public string? Description { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void Rename(string name, string? description)
    {
        Name = name.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }
}

/// <summary>Uma pessoa num departamento.</summary>
public sealed class DepartmentMember
{
    private DepartmentMember() { } // EF Core

    public DepartmentMember(Guid organizationId, Guid departmentId, Guid userId)
    {
        OrganizationId = organizationId;
        DepartmentId = departmentId;
        UserId = userId;
    }

    public Guid OrganizationId { get; private set; }
    public Guid DepartmentId { get; private set; }
    public Guid UserId { get; private set; }
}

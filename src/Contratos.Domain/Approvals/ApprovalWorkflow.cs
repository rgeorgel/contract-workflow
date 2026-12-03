namespace Contratos.Domain.Approvals;

/// <summary>
/// O fluxo de aprovação guardado de uma organização. Sem linha no banco vale o <see cref="ApprovalFlow.Default"/>,
/// ligado: a aprovação é o padrão de toda conta nova.
/// </summary>
public sealed class ApprovalWorkflow
{
    private ApprovalWorkflow() { } // EF Core

    public ApprovalWorkflow(Guid organizationId)
    {
        OrganizationId = organizationId;
        Flow = ApprovalFlow.Default;
        Active = true;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid OrganizationId { get; private set; }
    public bool Active { get; private set; }
    public ApprovalFlow Flow { get; private set; } = ApprovalFlow.Default;
    public DateTimeOffset UpdatedAt { get; private set; }
    public Guid? UpdatedBy { get; private set; }

    /// <summary>Concorrência otimista (coluna <c>xmin</c> do Postgres).</summary>
    public uint RowVersion { get; private set; }

    public void Update(ApprovalFlow flow, bool active, Guid userId)
    {
        Flow = flow;
        Active = active;
        UpdatedBy = userId;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

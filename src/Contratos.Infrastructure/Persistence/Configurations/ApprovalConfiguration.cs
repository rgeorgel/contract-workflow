using Contratos.Domain.Approvals;
using Contratos.Domain.Organizations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Contratos.Infrastructure.Persistence.Configurations;

internal sealed class ApprovalWorkflowConfiguration : IEntityTypeConfiguration<ApprovalWorkflow>
{
    public void Configure(EntityTypeBuilder<ApprovalWorkflow> b)
    {
        b.ToTable("approval_workflows");
        b.HasKey(w => w.OrganizationId);
        b.Property(w => w.OrganizationId).ValueGeneratedNever();
        b.Property(w => w.Flow).HasJsonConversion();
        b.Property(w => w.RowVersion).IsRowVersion();
        b.HasOne<Organization>().WithOne().HasForeignKey<ApprovalWorkflow>(w => w.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

using Contratos.Domain.Contracts;
using Contratos.Domain.Organizations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Contratos.Infrastructure.Persistence.Configurations;

internal sealed class ContractFieldConfiguration : IEntityTypeConfiguration<ContractField>
{
    public void Configure(EntityTypeBuilder<ContractField> b)
    {
        b.ToTable("contract_fields");
        b.HasKey(f => f.Id);
        b.Property(f => f.Id).ValueGeneratedNever();
        b.Property(f => f.Key).HasMaxLength(ContractField.KeyMaxLength).IsRequired();
        b.Property(f => f.Label).HasMaxLength(ContractField.LabelMaxLength).IsRequired();
        b.Property(f => f.Type).HasConversion<string>().HasMaxLength(20);
        b.Property(f => f.Options).IsRequired();
        // A chave é o que a API e os filtros usam: única na organização.
        b.HasIndex(f => new { f.OrganizationId, f.Key }).IsUnique();
        b.HasOne<Organization>().WithMany().HasForeignKey(f => f.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

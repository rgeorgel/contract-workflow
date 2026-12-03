using Contratos.Domain.Organizations;
using Contratos.Domain.Users;
using Contratos.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Contratos.Infrastructure.Persistence.Configurations;

internal sealed class DepartmentConfiguration : IEntityTypeConfiguration<Department>
{
    public void Configure(EntityTypeBuilder<Department> b)
    {
        b.ToTable("departments");
        b.HasKey(d => d.Id);
        b.Property(d => d.Id).ValueGeneratedNever();
        b.Property(d => d.Name).HasMaxLength(Department.NameMaxLength).IsRequired();
        b.Property(d => d.Description).HasMaxLength(Department.DescriptionMaxLength);
        // Nome único na organização (o serviço confere também sem diferença de maiúsculas e acentos).
        b.HasIndex(d => new { d.OrganizationId, d.Name }).IsUnique();
        b.HasOne<Organization>().WithMany().HasForeignKey(d => d.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class DepartmentMemberConfiguration : IEntityTypeConfiguration<DepartmentMember>
{
    public void Configure(EntityTypeBuilder<DepartmentMember> b)
    {
        b.ToTable("department_members");
        b.HasKey(m => new { m.DepartmentId, m.UserId });
        b.HasIndex(m => new { m.OrganizationId, m.UserId });
        b.HasOne<Department>().WithMany().HasForeignKey(m => m.DepartmentId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<AppUser>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

using Contratos.Domain.Contacts;
using Contratos.Domain.Contracts;
using Contratos.Domain.Organizations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Contratos.Infrastructure.Persistence.Configurations;

internal sealed class ContactConfiguration : IEntityTypeConfiguration<Contact>
{
    public void Configure(EntityTypeBuilder<Contact> b)
    {
        b.ToTable("contacts");
        b.HasKey(c => c.Id);
        b.Property(c => c.Id).ValueGeneratedNever();
        b.Property(c => c.Name).HasMaxLength(Contact.NameMaxLength).IsRequired();
        b.Property(c => c.Email).HasMaxLength(Contact.EmailMaxLength);
        b.Property(c => c.Phone).HasMaxLength(20);
        b.Property(c => c.Cpf).HasMaxLength(11);
        b.Property(c => c.DeliveryMethod).HasConversion<string>().HasMaxLength(20);

        // O e-mail (já em minúsculas) identifica a pessoa na agenda: dois contatos não dividem um e-mail.
        b.HasIndex(c => new { c.OrganizationId, c.Email }).IsUnique().HasFilter("email IS NOT NULL");
        b.HasIndex(c => new { c.OrganizationId, c.Cpf }).HasFilter("cpf IS NOT NULL");
        b.HasIndex(c => new { c.OrganizationId, c.Name });

        b.HasOne<Organization>().WithMany().HasForeignKey(c => c.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        // Excluir o contato não mexe nos contratos: os signatários só perdem o vínculo com a agenda.
        b.HasMany<ContractSigner>().WithOne().HasForeignKey(s => s.ContactId).OnDelete(DeleteBehavior.SetNull);
    }
}

using Contratos.Domain.Contracts;
using Contratos.Domain.Users;
using Contratos.Domain.Organizations;
using Contratos.Domain.Templates;
using Contratos.Infrastructure.Identity;
using Contratos.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NpgsqlTypes;

namespace Contratos.Infrastructure.Persistence.Configurations;

internal sealed class ContractConfiguration : IEntityTypeConfiguration<Contract>
{
    public void Configure(EntityTypeBuilder<Contract> b)
    {
        // O documento vem de um lugar só: ou do template, ou do PDF enviado.
        b.ToTable("contracts", t => t.HasCheckConstraint("ck_contracts_source", "(template_version_id IS NULL) <> (uploaded_pdf IS NULL)"));
        b.HasKey(c => c.Id);
        b.Property(c => c.Id).ValueGeneratedNever();
        b.Property(c => c.Title).HasMaxLength(Contract.TitleMaxLength).IsRequired();
        b.Property(c => c.Message).HasMaxLength(Contract.MessageMaxLength);
        b.Property(c => c.VariableValues).HasJsonConversion();
        // uuid[]: versões publicadas nunca são apagadas, então não precisa de chave estrangeira por item.
        b.Property(c => c.AdditionalTemplateVersionIds).IsRequired();
        b.Property(c => c.UploadedPdf).HasNullableJsonConversion();
        b.Property(c => c.SignaturePlaces).HasJsonConversion().HasDefaultValueSql("'[]'::jsonb");
        b.Property(c => c.InitialsOnEveryPage).HasDefaultValue(false);
        b.Ignore(c => c.Source);
        b.Property(c => c.Status).HasConversion<string>().HasMaxLength(20);
        b.Property(c => c.SigningMode).HasConversion<string>().HasMaxLength(20);
        b.Property(c => c.DocumentKey).HasMaxLength(300);
        b.Property(c => c.SignedDocumentKey).HasMaxLength(300);
        b.Property(c => c.DocumentSha256).HasMaxLength(64);
        b.Property(c => c.AutentiqueDocumentId).HasMaxLength(100);
        b.Property(c => c.SendError).HasMaxLength(500);
        b.Property(c => c.SendIdempotencyKey).HasMaxLength(100);
        b.Property(c => c.ExternalReference).HasMaxLength(Contract.ExternalReferenceMaxLength);
        b.Property(c => c.ApiIdempotencyKey).HasMaxLength(100);
        b.Property(c => c.RowVersion).IsRowVersion();
        b.Property(c => c.ApprovalFlow).HasNullableJsonConversion();
        b.Property(c => c.ApprovalStageId).HasMaxLength(Contratos.Domain.Approvals.ApprovalFlow.IdMaxLength);
        b.Property(c => c.ApprovalStageName).HasMaxLength(Contratos.Domain.Approvals.ApprovalFlow.NameMaxLength);
        b.Property(c => c.ApprovalStageKind).HasConversion<string>().HasMaxLength(20);
        // text[]: o filtro por etiqueta usa o índice GIN (tags @> ARRAY['x']).
        b.Property(c => c.Tags).IsRequired();
        b.HasIndex(c => c.Tags).HasMethod("GIN");
        b.Property(c => c.CustomFields).HasJsonConversion();

        b.HasIndex(c => new { c.OrganizationId, c.Status, c.CreatedAt }).IsDescending(false, false, true);
        // Contratos de teste têm a própria sequência de números.
        b.HasIndex(c => new { c.OrganizationId, c.IsTest, c.Number }).IsUnique();
        // Conferência periódica da API pública: GET /contracts?updatedFrom=…&sort=updated_asc.
        b.HasIndex(c => new { c.OrganizationId, c.UpdatedAt });
        // É por ele que o webhook encontra o contrato (e a organização).
        b.HasIndex(c => c.AutentiqueDocumentId).IsUnique();
        b.HasIndex(c => new { c.OrganizationId, c.ExternalReference }).HasFilter("external_reference IS NOT NULL");
        // Por modo: a mesma Idempotency-Key numa chave de teste e numa de produção são pedidos diferentes.
        b.HasIndex(c => new { c.OrganizationId, c.IsTest, c.ApiIdempotencyKey }).IsUnique().HasFilter("api_idempotency_key IS NOT NULL");

        b.HasOne<Organization>().WithMany().HasForeignKey(c => c.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<TemplateVersion>().WithMany().HasForeignKey(c => c.TemplateVersionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(c => c.CreatedBy).OnDelete(DeleteBehavior.Restrict);
        // Departamento excluído: o contrato passa a ser de toda a empresa (a tela avisa antes de excluir).
        b.HasOne<Department>().WithMany().HasForeignKey(c => c.DepartmentId).OnDelete(DeleteBehavior.SetNull);
        b.HasIndex(c => new { c.OrganizationId, c.DepartmentId }).HasFilter("department_id IS NOT NULL");
        b.HasMany(c => c.Signers).WithOne().HasForeignKey(s => s.ContractId).OnDelete(DeleteBehavior.Cascade);
        b.Navigation(c => c.Signers).UsePropertyAccessMode(PropertyAccessMode.Field);

        b.Ignore(c => c.IsDraft);
        b.Ignore(c => c.IsOpen);
        b.Ignore(c => c.IsFinal);
        b.Ignore(c => c.IsInApproval);
        b.Ignore(c => c.DocumentVersionIds);
        b.Ignore(c => c.IsEnvelope);
        b.Ignore(c => c.IsInTrash);
        b.Ignore(c => c.CanMoveToTrash);
        // Lixeira da organização e limpeza dos que passaram do prazo.
        b.HasIndex(c => new { c.OrganizationId, c.DeletedAt }).HasFilter("deleted_at IS NOT NULL");
        b.HasIndex(c => c.DeletedAt).HasFilter("deleted_at IS NOT NULL").HasDatabaseName("ix_contracts_trash_purge");
        // "Aguardando aprovação": rascunhos em análise, por organização.
        b.HasIndex(c => new { c.OrganizationId, c.ApprovalStageKind }).HasFilter("approval_stage_kind IS NOT NULL");

        // Busca: título, número, valores das variáveis, signatários, etiquetas e campos personalizados.
        // Preenchido por contracts_search_refresh().
        b.Property<NpgsqlTsVector>(SearchVector).HasColumnType("tsvector");
        b.HasIndex(SearchVector).HasMethod("GIN");
    }

    public const string SearchVector = "SearchVector";
}

internal sealed class ContractSignerConfiguration : IEntityTypeConfiguration<ContractSigner>
{
    public void Configure(EntityTypeBuilder<ContractSigner> b)
    {
        b.ToTable("contract_signers");
        b.HasKey(s => s.Id);
        b.Property(s => s.Id).ValueGeneratedNever();
        b.Property(s => s.Name).HasMaxLength(100).IsRequired();
        b.Property(s => s.Email).HasMaxLength(256);
        b.Property(s => s.Phone).HasMaxLength(20);
        b.Property(s => s.Cpf).HasMaxLength(11);
        b.Property(s => s.Role).HasMaxLength(60);
        b.Property(s => s.DeliveryMethod).HasConversion<string>().HasMaxLength(20);
        b.Property(s => s.Action).HasConversion<string>().HasMaxLength(20);
        b.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
        b.Property(s => s.AutentiquePublicId).HasMaxLength(100);
        b.Property(s => s.ShortLink).HasMaxLength(300);
        b.Property(s => s.DeclineReason).HasMaxLength(500);
        b.HasIndex(s => s.ContractId);
        b.HasIndex(s => s.AutentiquePublicId);
        b.HasIndex(s => s.ContactId).HasFilter("contact_id IS NOT NULL");
        b.Ignore(s => s.CanResend);
    }
}

internal sealed class ContractEventConfiguration : IEntityTypeConfiguration<ContractEvent>
{
    public void Configure(EntityTypeBuilder<ContractEvent> b)
    {
        b.ToTable("contract_events");
        b.HasKey(e => e.Id);
        b.Property(e => e.Id).UseIdentityByDefaultColumn();
        b.Property(e => e.Type).HasMaxLength(40).IsRequired();
        b.Property(e => e.Payload).HasJsonConversion();
        b.HasIndex(e => new { e.ContractId, e.OccurredAt });
        b.HasOne<Contract>().WithMany().HasForeignKey(e => e.ContractId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ContractNoteConfiguration : IEntityTypeConfiguration<ContractNote>
{
    public void Configure(EntityTypeBuilder<ContractNote> b)
    {
        b.ToTable("contract_notes");
        b.HasKey(n => n.Id);
        b.Property(n => n.Id).ValueGeneratedNever();
        b.Property(n => n.Text).HasMaxLength(ContractNote.TextMaxLength).IsRequired();
        b.Property(n => n.MentionedUserIds).IsRequired();
        b.HasIndex(n => new { n.ContractId, n.CreatedAt });
        b.HasOne<Contract>().WithMany().HasForeignKey(n => n.ContractId).OnDelete(DeleteBehavior.Cascade);
        // Quem escreveu continua na nota mesmo desativado (usuários não são apagados).
        b.HasOne<AppUser>().WithMany().HasForeignKey(n => n.AuthorId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> b)
    {
        b.ToTable("outbox_messages");
        b.HasKey(m => m.Id);
        b.Property(m => m.Type).HasMaxLength(60).IsRequired();
        b.Property(m => m.Payload).HasColumnType("jsonb");
        b.Property(m => m.LastError).HasMaxLength(2000);
        b.HasIndex(m => m.NextAttemptAt).HasFilter("processed_at IS NULL").HasDatabaseName("ix_outbox_messages_pending");
    }
}

internal sealed class WebhookInboxConfiguration : IEntityTypeConfiguration<WebhookInboxItem>
{
    public void Configure(EntityTypeBuilder<WebhookInboxItem> b)
    {
        b.ToTable("webhook_inbox");
        b.HasKey(w => w.Id);
        b.Property(w => w.Provider).HasMaxLength(30).IsRequired();
        b.Property(w => w.ExternalEventId).HasMaxLength(200).IsRequired();
        b.Property(w => w.Payload).HasColumnType("jsonb");
        b.Property(w => w.LastError).HasMaxLength(2000);
        b.HasIndex(w => new { w.Provider, w.ExternalEventId }).IsUnique();
        b.HasIndex(w => w.ReceivedAt).HasFilter("processed_at IS NULL").HasDatabaseName("ix_webhook_inbox_pending");
    }
}

internal sealed class DeletionLogConfiguration : IEntityTypeConfiguration<DeletionLogEntry>
{
    public void Configure(EntityTypeBuilder<DeletionLogEntry> b)
    {
        b.ToTable("deletion_log");
        b.HasKey(d => d.Id);
        b.Property(d => d.Id).ValueGeneratedNever();
        b.Property(d => d.ContractTitle).HasMaxLength(Contract.TitleMaxLength).IsRequired();
        b.HasIndex(d => new { d.OrganizationId, d.DeletedAt });
    }
}

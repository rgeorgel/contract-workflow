using Contratos.Application.Common;
using Contratos.Domain.Approvals;
using Contratos.Domain.Contacts;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Billing;
using Contratos.Infrastructure.Feedback;
using Contratos.Domain.Organizations;
using Contratos.Domain.Templates;
using Contratos.Domain.Users;
using Contratos.Infrastructure.Identity;
using Contratos.Infrastructure.Integrations;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Platform;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options, ICurrentTenant? tenant = null)
    : IdentityUserContext<AppUser, Guid>(options)
{
    /// <summary>
    /// Organização da requisição atual, usada pelos filtros globais. Sem tenant (worker, webhook)
    /// os filtros não deixam passar nada; quem precisa enxergar tudo usa <c>IgnoreQueryFilters()</c>.
    /// Atenção: <c>IgnoreQueryFilters()</c> vale para a consulta inteira, mesmo dentro de uma subconsulta.
    /// Use só em código sem tenant (worker, webhooks), nunca em consultas de uma requisição.
    /// </summary>
    public Guid? CurrentOrganizationId => tenant?.OrganizationId;
    /// <summary>Chave de API de teste: os contratos visíveis são só os de teste (e, fora dela, só os de verdade).</summary>
    public bool CurrentTestMode => tenant?.IsTestMode ?? false;

    /// <summary>
    /// Quem pode ter a visão limitada pelo departamento: Editor ou Leitor logado na tela. Admin, chave de API, embed
    /// e worker (sem tenant) dão null e enxergam a organização inteira. A regra em si está no filtro
    /// <see cref="Filters.Department"/> e só vale com <see cref="Organization.DepartmentVisibility"/> ligada.
    /// </summary>
    public Guid? CurrentDepartmentScopedUserId =>
        tenant is { UserId: { } id, Role: not null and not UserRole.Admin, ApiKeyId: null, ExternalUserName: null } ? id : null;

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Template> Templates => Set<Template>();
    public DbSet<TemplateVersion> TemplateVersions => Set<TemplateVersion>();
    public DbSet<Contract> Contracts => Set<Contract>();
    public DbSet<ContractSigner> ContractSigners => Set<ContractSigner>();
    public DbSet<ContractEvent> ContractEvents => Set<ContractEvent>();
    public DbSet<ContractNote> ContractNotes => Set<ContractNote>();
    public DbSet<ContractField> ContractFields => Set<ContractField>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<ApprovalWorkflow> ApprovalWorkflows => Set<ApprovalWorkflow>();
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<DepartmentMember> DepartmentMembers => Set<DepartmentMember>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<WebhookInboxItem> WebhookInbox => Set<WebhookInboxItem>();
    public DbSet<DeletionLogEntry> DeletionLog => Set<DeletionLogEntry>();
    public DbSet<CreditGrant> CreditGrants => Set<CreditGrant>();
    public DbSet<UsageRecord> UsageRecords => Set<UsageRecord>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<WebhookEndpoint> WebhookEndpoints => Set<WebhookEndpoint>();
    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<ApiRequestLog> ApiRequestLogs => Set<ApiRequestLog>();
    public DbSet<EmbedOrigin> EmbedOrigins => Set<EmbedOrigin>();
    public DbSet<EmbedSession> EmbedSessions => Set<EmbedSession>();
    public DbSet<PlatformAuditEntry> PlatformAudit => Set<PlatformAuditEntry>();
    public DbSet<PlatformAdmin> PlatformAdmins => Set<PlatformAdmin>();
    public DbSet<FeatureUsageDay> FeatureUsage => Set<FeatureUsageDay>();
    public DbSet<NpsResponse> NpsResponses => Set<NpsResponse>();
    public DbSet<Suggestion> Suggestions => Set<Suggestion>();

    /// <summary>
    /// Antes de gravar: eventos novos da linha do tempo viram eventos de webhook (na mesma transação),
    /// e os que vieram da API pública ganham o nome da chave.
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        await WebhookEventWriter.CollectAsync(this, tenant?.ApiKeyName, cancellationToken);
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>Nomes dos filtros globais com nome (contratos).</summary>
    public static class Filters
    {
        public const string Tenant = "Tenant";
        /// <summary>Esconde os contratos na lixeira.</summary>
        public const string Trash = "Trash";
        /// <summary>
        /// Visibilidade por departamento (ver <see cref="CurrentDepartmentScopedUserId"/>). Só o fluxo de aprovação o
        /// desliga, para quem precisa agir num contrato de outro departamento.
        /// </summary>
        public const string Department = "Department";
    }

    /// <summary><c>unaccent</c> marcada como IMMUTABLE, para poder ir em índice (criada na migration Search).</summary>
    public static string ImmutableUnaccent(string text) => throw new NotSupportedException("Só em consultas.");

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasPostgresExtension("unaccent");
        builder.HasPostgresExtension("pg_trgm");
        builder.HasDbFunction(typeof(AppDbContext).GetMethod(nameof(ImmutableUnaccent))!).HasName("immutable_unaccent");
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        // Isolamento por organização. Versões de template são lidas sempre a partir do template.
        builder.Entity<Template>().HasQueryFilter(t => t.OrganizationId == CurrentOrganizationId);
        // Filtros com nome: a lixeira desliga só o dela (IgnoreQueryFilters([Filters.Trash])) e continua isolada por organização.
        builder.Entity<Contract>().HasQueryFilter(Filters.Tenant, c => c.OrganizationId == CurrentOrganizationId && c.IsTest == CurrentTestMode);
        builder.Entity<Contract>().HasQueryFilter(Filters.Trash, c => c.DeletedAt == null);
        // Com a visibilidade por departamento ligada, Editor e Leitor veem: os contratos de toda a empresa (sem
        // departamento), os dos departamentos deles, os que criaram e aqueles em que assinam ("Para assinar").
        builder.Entity<Contract>().HasQueryFilter(Filters.Department, c =>
            CurrentDepartmentScopedUserId == null
            || c.DepartmentId == null
            || c.CreatedBy == CurrentDepartmentScopedUserId
            || !Set<Organization>().Any(o => o.Id == c.OrganizationId && o.DepartmentVisibility)
            || Set<DepartmentMember>().Any(m => m.UserId == CurrentDepartmentScopedUserId && m.DepartmentId == c.DepartmentId)
            || c.Signers.Any(s => s.Email != null
                && Users.Any(u => u.Id == CurrentDepartmentScopedUserId && u.NormalizedEmail == s.Email.ToUpper())));
        builder.Entity<ContractNote>().HasQueryFilter(n => n.OrganizationId == CurrentOrganizationId);
        builder.Entity<ContractField>().HasQueryFilter(f => f.OrganizationId == CurrentOrganizationId);
        builder.Entity<Contact>().HasQueryFilter(c => c.OrganizationId == CurrentOrganizationId);
        builder.Entity<ApprovalWorkflow>().HasQueryFilter(w => w.OrganizationId == CurrentOrganizationId);
        builder.Entity<Department>().HasQueryFilter(d => d.OrganizationId == CurrentOrganizationId);
        builder.Entity<DepartmentMember>().HasQueryFilter(m => m.OrganizationId == CurrentOrganizationId);
    }
}

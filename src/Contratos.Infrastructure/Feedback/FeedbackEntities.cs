using Contratos.Application.Feedback;
using Contratos.Application.Platform;
using Contratos.Domain.Organizations;
using Contratos.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Contratos.Infrastructure.Feedback;

/// <summary>
/// Quantas vezes uma organização usou uma funcionalidade num dia (horário de Brasília). Sem usuário nem conteúdo:
/// só a organização, a chave do <see cref="FeatureCatalog"/>, o dia e a contagem.
/// </summary>
public sealed class FeatureUsageDay
{
    public Guid OrganizationId { get; set; }
    public string Feature { get; set; } = null!;
    public DateOnly Day { get; set; }
    public int Count { get; set; }
}

/// <summary>
/// Resposta da pesquisa de satisfação. <see cref="Score"/> nulo = a pessoa fechou ("Agora não"): conta para não
/// perguntar de novo tão cedo, e entra no painel como "dispensada".
/// </summary>
public sealed class NpsResponse
{
    public long Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public int? Score { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Sugestão de melhoria enviada pelo botão do menu. A equipe muda a situação no portal.</summary>
public sealed class Suggestion
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public string Text { get; set; } = null!;
    public string? Page { get; set; }
    public string Status { get; set; } = SuggestionStatus.New;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Configuração da pesquisa de satisfação (seção <c>Feedback</c>).</summary>
public sealed class FeedbackOptions
{
    public const string Section = "Feedback";

    /// <summary>A primeira pergunta só depois de a pessoa ter esse tempo de conta (antes disso ela mal conhece o produto).</summary>
    public int NpsFirstAskAfterDays { get; set; } = 14;
    /// <summary>Depois de responder, a próxima pergunta vem depois disso.</summary>
    public int NpsIntervalDays { get; set; } = 90;
    /// <summary>Depois de "Agora não", pergunta de novo depois disso.</summary>
    public int NpsSnoozeDays { get; set; } = 30;
}

internal sealed class FeatureUsageDayConfiguration : IEntityTypeConfiguration<FeatureUsageDay>
{
    public void Configure(EntityTypeBuilder<FeatureUsageDay> b)
    {
        b.ToTable("feature_usage");
        b.HasKey(u => new { u.OrganizationId, u.Feature, u.Day });
        b.Property(u => u.Feature).HasMaxLength(60).IsRequired();
        // Para o portal: "quem usou isto no período" sem varrer todas as organizações.
        b.HasIndex(u => new { u.Feature, u.Day });
        b.HasOne<Organization>().WithMany().HasForeignKey(u => u.OrganizationId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class NpsResponseConfiguration : IEntityTypeConfiguration<NpsResponse>
{
    public void Configure(EntityTypeBuilder<NpsResponse> b)
    {
        b.ToTable("nps_responses");
        b.HasKey(r => r.Id);
        b.Property(r => r.Comment).HasMaxLength(FeedbackLimits.NpsCommentMaxLength);
        b.HasIndex(r => new { r.UserId, r.CreatedAt });
        b.HasIndex(r => r.CreatedAt);
        b.HasIndex(r => new { r.OrganizationId, r.CreatedAt });
        b.HasOne<Organization>().WithMany().HasForeignKey(r => r.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        // Usuários não são apagados (só desativados): a resposta continua com quem respondeu.
        b.HasOne<AppUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class SuggestionConfiguration : IEntityTypeConfiguration<Suggestion>
{
    public void Configure(EntityTypeBuilder<Suggestion> b)
    {
        b.ToTable("suggestions");
        b.HasKey(s => s.Id);
        b.Property(s => s.Id).ValueGeneratedNever();
        b.Property(s => s.Text).HasMaxLength(FeedbackLimits.SuggestionMaxLength).IsRequired();
        b.Property(s => s.Page).HasMaxLength(FeedbackLimits.PageMaxLength);
        b.Property(s => s.Status).HasMaxLength(20).IsRequired();
        b.HasIndex(s => new { s.Status, s.CreatedAt });
        b.HasIndex(s => new { s.UserId, s.CreatedAt });
        b.HasIndex(s => new { s.OrganizationId, s.CreatedAt });
        b.HasOne<Organization>().WithMany().HasForeignKey(s => s.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<AppUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Restrict);
    }
}

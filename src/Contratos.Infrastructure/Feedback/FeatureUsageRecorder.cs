using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Contratos.Infrastructure.Feedback;

/// <summary>
/// Soma 1 no uso de uma funcionalidade pela organização, no dia de hoje (Brasília). Um único INSERT … ON CONFLICT,
/// num escopo próprio: o DbContext da requisição pode ter mudanças que ela decidiu não salvar, e uma falha aqui
/// nunca derruba a resposta (vai para o log).
/// </summary>
public sealed class FeatureUsageRecorder(IServiceScopeFactory scopes, TimeProvider clock, ILogger<FeatureUsageRecorder> logger)
{
    /// <summary>O Brasil não tem horário de verão desde 2019: UTC−3 o ano todo, sem depender do tzdata da imagem.</summary>
    private static readonly TimeSpan Brasilia = TimeSpan.FromHours(-3);

    public static DateOnly Today(DateTimeOffset now) => DateOnly.FromDateTime(now.ToOffset(Brasilia).DateTime);

    public async Task RecordAsync(Guid organizationId, string feature)
    {
        var day = Today(clock.GetUtcNow());
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO feature_usage (organization_id, feature, day, count) VALUES ({organizationId}, {feature}, {day}, 1)
                ON CONFLICT (organization_id, feature, day) DO UPDATE SET count = feature_usage.count + 1
                """, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Falha ao contar o uso de {Feature} na organização {OrganizationId}", feature, organizationId);
        }
    }
}

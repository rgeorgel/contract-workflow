using System.Text.RegularExpressions;
using Contratos.Domain.Organizations;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Contratos.Infrastructure.Integrations;

/// <summary>
/// Uma chamada à API pública, para quem integra depurar pela tela de Integrações ("por que deu 422?").
/// Só o que ajuda a depurar sem guardar o conteúdo: método, caminho (sem a query string), status, tempo, o id da
/// requisição e, só quando deu erro, o começo da resposta (o Problem Details). O corpo enviado nunca é gravado.
/// </summary>
public sealed class ApiRequestLog
{
    public const int PathMaxLength = 300;
    public const int ErrorBodyMaxLength = 4000;
    public const int UserAgentMaxLength = 200;

    public long Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid ApiKeyId { get; set; }
    public bool IsTest { get; set; }
    public string Method { get; set; } = null!;
    public string Path { get; set; } = null!;
    public int StatusCode { get; set; }
    public int DurationMs { get; set; }
    /// <summary>O mesmo valor do cabeçalho <c>X-Request-Id</c> e do <c>traceId</c> dos erros.</summary>
    public string RequestId { get; set; } = null!;
    /// <summary>O <c>code</c> do Problem Details (<c>validation</c>, <c>quota_exceeded</c>…), quando deu erro.</summary>
    public string? ErrorCode { get; set; }
    public string? ErrorBody { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? UserAgent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Quanto tempo e quantas chamadas guardar (seção <c>ApiRequestLog</c>).</summary>
public sealed class ApiRequestLogOptions
{
    public const string Section = "ApiRequestLog";

    public int RetentionDays { get; set; } = 30;
    /// <summary>Limite por organização: uma integração que consulta a API sem parar não enche o banco.</summary>
    public int MaxPerOrganization { get; set; } = 10_000;
    /// <summary>De quanto em quanto tempo o worker apaga o que passou do prazo ou do limite.</summary>
    public int PurgeIntervalMinutes { get; set; } = 60;
}

internal sealed class ApiRequestLogConfiguration : IEntityTypeConfiguration<ApiRequestLog>
{
    public void Configure(EntityTypeBuilder<ApiRequestLog> b)
    {
        b.ToTable("api_request_logs");
        b.HasKey(l => l.Id);
        b.Property(l => l.Method).HasMaxLength(10).IsRequired();
        b.Property(l => l.Path).HasMaxLength(ApiRequestLog.PathMaxLength).IsRequired();
        b.Property(l => l.RequestId).HasMaxLength(100).IsRequired();
        b.Property(l => l.ErrorCode).HasMaxLength(60);
        b.Property(l => l.ErrorBody).HasMaxLength(ApiRequestLog.ErrorBodyMaxLength);
        b.Property(l => l.IdempotencyKey).HasMaxLength(100);
        b.Property(l => l.UserAgent).HasMaxLength(ApiRequestLog.UserAgentMaxLength);
        // A tela lista as mais novas primeiro (por organização, com ou sem a chave); a limpeza vai pela data.
        b.HasIndex(l => new { l.OrganizationId, l.Id });
        b.HasIndex(l => new { l.ApiKeyId, l.Id });
        b.HasIndex(l => l.CreatedAt);
        b.HasOne<Organization>().WithMany().HasForeignKey(l => l.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        // As chaves só são revogadas, nunca apagadas (só junto com a organização).
        b.HasOne<ApiKey>().WithMany().HasForeignKey(l => l.ApiKeyId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>
/// Grava as chamadas num escopo próprio (o DbContext da requisição pode ter mudanças que ela decidiu não salvar)
/// e apaga as antigas. Uma falha ao gravar nunca derruba a resposta: vai para o log.
/// </summary>
public sealed partial class ApiRequestLogWriter(
    IServiceScopeFactory scopes, TimeProvider clock, IOptions<ApiRequestLogOptions> options, ILogger<ApiRequestLogWriter> logger)
{
    private DateTimeOffset _nextPurge = DateTimeOffset.MinValue;

    public async Task RecordAsync(ApiRequestLog entry)
    {
        entry.Method = Truncate(entry.Method, 10)!;
        entry.Path = Truncate(entry.Path, ApiRequestLog.PathMaxLength)!;
        entry.RequestId = Truncate(entry.RequestId, 100)!;
        entry.ErrorBody = Truncate(entry.ErrorBody, ApiRequestLog.ErrorBodyMaxLength);
        entry.ErrorCode = Truncate(entry.ErrorCode, 60);
        entry.IdempotencyKey = Truncate(entry.IdempotencyKey, 100);
        entry.UserAgent = Truncate(entry.UserAgent, ApiRequestLog.UserAgentMaxLength);
        entry.CreatedAt = clock.GetUtcNow();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ApiRequestLogs.Add(entry);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Falha ao registrar a chamada da API da organização {OrganizationId}", entry.OrganizationId);
        }
    }

    /// <summary>O <c>code</c> de um Problem Details, mesmo com o corpo cortado no meio.</summary>
    public static string? ErrorCodeOf(string? body) =>
        body is not null && CodeRegex().Match(body) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>Roda no worker; só faz alguma coisa a cada <see cref="ApiRequestLogOptions.PurgeIntervalMinutes"/>.</summary>
    public async Task PurgeIfDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (now < _nextPurge)
            return;
        _nextPurge = now.AddMinutes(Math.Max(0, options.Value.PurgeIntervalMinutes)); // 0: toda rodada (testes)
        await PurgeAsync(ct);
    }

    /// <summary>Apaga o que passou do prazo e, em cada organização, o que passou do limite (as mais antigas).</summary>
    public async Task<int> PurgeAsync(CancellationToken ct)
    {
        var o = options.Value;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cutoff = clock.GetUtcNow().AddDays(-Math.Max(1, o.RetentionDays));
        var deleted = await db.ApiRequestLogs.Where(l => l.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
        deleted += await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM api_request_logs l USING (
                SELECT id FROM (
                    SELECT id, row_number() OVER (PARTITION BY organization_id ORDER BY id DESC) AS n FROM api_request_logs
                ) ranked WHERE n > {Math.Max(1, o.MaxPerOrganization)}
            ) old WHERE l.id = old.id
            """, ct);
        return deleted;
    }

    private static string? Truncate(string? value, int max) => value is { Length: > 0 } v && v.Length > max ? v[..max] : value;

    [GeneratedRegex("\"code\"\\s*:\\s*\"([^\"]{1,60})\"")]
    private static partial Regex CodeRegex();
}

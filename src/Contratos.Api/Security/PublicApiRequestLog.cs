using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using Contratos.Api.Endpoints;
using Contratos.Infrastructure.Identity;
using Contratos.Infrastructure.Integrations;

namespace Contratos.Api.Security;

/// <summary>
/// Registra cada chamada à API pública para a tela de Integrações (<see cref="ApiRequestLog"/>) e devolve o
/// <c>X-Request-Id</c>, o mesmo valor do <c>traceId</c> dos erros, para o cliente citar ao pedir ajuda.
/// Fica antes do limite por minuto e da autorização: assim os 429 e os 401 de uma chave revogada também aparecem.
/// Chamadas sem chave, ou com uma chave que não existe, não são de ninguém e não entram.
/// </summary>
internal sealed class PublicApiRequestLogMiddleware(RequestDelegate next, ApiRequestLogWriter writer, TimeProvider clock)
{
    public const string RequestIdHeader = "X-Request-Id";
    private const int CaptureLimit = ApiRequestLog.ErrorBodyMaxLength;
    /// <summary>Um sistema em laço recebendo 429 não enche o registro: no máximo um a cada 10 s por chave.</summary>
    private static readonly TimeSpan RateLimitedEvery = TimeSpan.FromSeconds(10);
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> LastRateLimited = new();

    public async Task InvokeAsync(HttpContext ctx)
    {
        var started = Stopwatch.GetTimestamp();
        // O mesmo cálculo do traceId do Problem Details: quem recebe um erro acha a chamada pelo valor do corpo.
        var requestId = Activity.Current?.Id ?? ctx.TraceIdentifier;
        ctx.Response.Headers[RequestIdHeader] = requestId;

        var originalBody = ctx.Response.Body;
        var capture = new ErrorBodyCapture(originalBody, ctx.Response, CaptureLimit);
        ctx.Response.Body = capture;
        var failed = false;
        try
        {
            await next(ctx);
        }
        catch
        {
            failed = true; // o UseExceptionHandler, mais acima, responde 500
            throw;
        }
        finally
        {
            ctx.Response.Body = originalBody;
            await RecordAsync(ctx, requestId, failed ? 500 : ctx.Response.StatusCode, capture.Text(), started);
        }
    }

    private async Task RecordAsync(HttpContext ctx, string requestId, int status, string? errorBody, long started)
    {
        var owner = await OwnerAsync(ctx, status);
        if (owner is not { } o)
            return;
        var body = status >= 400 ? errorBody ?? (status >= 500 ? "Erro interno no servidor." : null) : null;
        await writer.RecordAsync(new ApiRequestLog
        {
            OrganizationId = o.OrganizationId,
            ApiKeyId = o.KeyId,
            IsTest = o.IsTest,
            Method = ctx.Request.Method,
            Path = ctx.Request.Path.Value ?? "/",
            StatusCode = status,
            DurationMs = (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds),
            RequestId = requestId,
            ErrorCode = status >= 400 ? ApiRequestLogWriter.ErrorCodeOf(body) ?? (status >= 500 ? "internal_error" : null) : null,
            ErrorBody = body,
            IdempotencyKey = ctx.Request.Headers["Idempotency-Key"].ToString() is { Length: > 0 } key ? key.Trim() : null,
            UserAgent = ctx.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null,
        });
    }

    /// <summary>
    /// Dona da chamada: a chave que autenticou ou, quando a chamada parou antes (401 de chave revogada, 429),
    /// a chave do cabeçalho procurada pelo hash.
    /// </summary>
    private async Task<(Guid KeyId, Guid OrganizationId, bool IsTest)?> OwnerAsync(HttpContext ctx, int status)
    {
        var user = ctx.User;
        if (user.Identity?.AuthenticationType == ApiKeyAuthenticationHandler.SchemeName
            && Guid.TryParse(user.FindFirstValue(ApiKeyAuthenticationHandler.KeyIdClaim), out var keyId)
            && Guid.TryParse(user.FindFirstValue(AppClaims.OrganizationId), out var orgId))
            return (keyId, orgId, user.FindFirstValue(ApiKeyAuthenticationHandler.TestModeClaim) == "true");

        if (status is not (StatusCodes.Status401Unauthorized or StatusCodes.Status429TooManyRequests))
            return null;
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var keys = ctx.RequestServices.GetRequiredService<ApiKeyStore>();
            if (await keys.IdentifyAsync(header[7..].Trim(), CancellationToken.None) is not { } found)
                return null;
            if (status == StatusCodes.Status429TooManyRequests)
            {
                var now = clock.GetUtcNow();
                if (LastRateLimited.TryGetValue(found.KeyId, out var last) && now - last < RateLimitedEvery)
                    return null;
                LastRateLimited[found.KeyId] = now;
            }
            return found;
        }
        catch (Exception)
        {
            return null; // registrar é ajuda, não pode virar erro
        }
    }

    /// <summary>
    /// Repassa tudo para a resposta e guarda o começo do corpo só quando o status já é de erro: num download de PDF
    /// ou numa lista grande nada é copiado.
    /// </summary>
    private sealed class ErrorBodyCapture(Stream inner, HttpResponse response, int limit) : Stream
    {
        private readonly MemoryStream _buffer = new();

        public string? Text()
        {
            if (_buffer.Length == 0)
                return null;
            var text = Encoding.UTF8.GetString(_buffer.GetBuffer(), 0, (int)_buffer.Length);
            return text.Length > limit ? text[..limit] : text;
        }

        private void Keep(ReadOnlySpan<byte> data)
        {
            if (response.StatusCode < 400 || _buffer.Length >= limit)
                return;
            _buffer.Write(data[..(int)Math.Min(data.Length, limit - _buffer.Length)]);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Keep(buffer.AsSpan(offset, count));
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Keep(buffer);
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Keep(buffer.AsSpan(offset, count));
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Keep(buffer.Span);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

internal static class PublicApiRequestLogExtensions
{
    public static IApplicationBuilder UsePublicApiRequestLog(this IApplicationBuilder app) =>
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments(PublicApiEndpoints.Prefix),
            branch => branch.UseMiddleware<PublicApiRequestLogMiddleware>());
}

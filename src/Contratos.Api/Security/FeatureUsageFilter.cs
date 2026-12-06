using System.Security.Claims;
using Contratos.Application.Platform;
using Contratos.Infrastructure.Feedback;
using Contratos.Infrastructure.Identity;
using Contratos.Infrastructure.Platform;

namespace Contratos.Api.Security;

/// <summary>
/// Conta o uso de uma funcionalidade (ver <see cref="FeatureCatalog"/>) quando a rota dá certo (status abaixo de 400).
/// Não conta o "Entrar como": o uso da equipe de suporte não é uso do cliente. A chave pode depender da requisição
/// (ex.: só conta "Envelope" quando o contrato tem mais de um documento); null = não conta desta vez.
/// </summary>
internal sealed class FeatureUsageFilter(Func<EndpointFilterInvocationContext, string?> feature) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        var http = context.HttpContext;
        if (Succeeded(result, http) && OrganizationOf(http.User) is { } orgId && feature(context) is { } key)
            await http.RequestServices.GetRequiredService<FeatureUsageRecorder>().RecordAsync(orgId, key);
        return result;
    }

    /// <summary>Organização de quem chamou (cookie, chave de API ou embed); null durante o "Entrar como".</summary>
    public static Guid? OrganizationOf(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true
        && !ImpersonationService.IsImpersonating(user)
        && Guid.TryParse(user.FindFirstValue(AppClaims.OrganizationId), out var id)
            ? id : null;

    private static bool Succeeded(object? result, HttpContext http)
    {
        // Results<A, B> embrulha o resultado de verdade.
        while (result is INestedHttpResult nested)
            result = nested.Result;
        var status = result switch
        {
            IStatusCodeHttpResult { StatusCode: { } code } => code,
            null => http.Response.StatusCode,
            // Arquivos e streams não dizem o status: só chegam aqui quando deu certo.
            _ => StatusCodes.Status200OK,
        };
        return status < 400;
    }
}

internal static class FeatureUsageExtensions
{
    /// <summary>Conta <paramref name="feature"/> a cada chamada que der certo.</summary>
    public static TBuilder TrackFeature<TBuilder>(this TBuilder builder, string feature) where TBuilder : IEndpointConventionBuilder =>
        builder.TrackFeature(_ => feature);

    /// <summary>Conta <paramref name="feature"/> só quando <paramref name="when"/> diz que a chamada usou a funcionalidade.</summary>
    public static TBuilder TrackFeature<TBuilder>(this TBuilder builder, string feature, Func<EndpointFilterInvocationContext, bool> when)
        where TBuilder : IEndpointConventionBuilder =>
        builder.TrackFeature(ctx => when(ctx) ? feature : null);

    /// <summary>A chave sai da requisição; null não conta.</summary>
    public static TBuilder TrackFeature<TBuilder>(this TBuilder builder, Func<EndpointFilterInvocationContext, string?> feature)
        where TBuilder : IEndpointConventionBuilder
        => builder.AddEndpointFilter(new FeatureUsageFilter(feature));

    /// <summary>Primeiro argumento do tipo pedido (o corpo da requisição), para decidir pelo conteúdo.</summary>
    public static T? Arg<T>(this EndpointFilterInvocationContext ctx) where T : class =>
        ctx.Arguments.OfType<T>().FirstOrDefault();
}

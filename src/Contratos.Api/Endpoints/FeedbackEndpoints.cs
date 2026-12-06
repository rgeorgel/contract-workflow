using System.Security.Claims;
using Contratos.Api.Security;
using Contratos.Application.Feedback;
using Contratos.Application.Platform;
using Contratos.Infrastructure.Feedback;
using Contratos.Infrastructure.Platform;

namespace Contratos.Api.Endpoints;

/// <summary>Pesquisa de satisfação, sugestões de melhoria e o uso que só a tela percebe.</summary>
internal static class FeedbackEndpoints
{
    public static RouteGroupBuilder MapFeedbackEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/feedback").WithTags("Opinião").RequireAuthorization();

        g.MapGet("/nps", async (ClaimsPrincipal user, IFeedbackService feedback, CancellationToken ct) =>
                TypedResults.Ok(await feedback.NpsPromptAsync(ImpersonationService.IsImpersonating(user), ct)))
            .WithSummary("Se a pesquisa de satisfação deve aparecer agora");

        g.MapPost("/nps", async (NpsAnswerRequest req, ClaimsPrincipal user, IFeedbackService feedback, CancellationToken ct) =>
                (await feedback.AnswerNpsAsync(req, ImpersonationService.IsImpersonating(user), ct)).ToHttp())
            .WithSummary("Responde a pesquisa (nota de 0 a 10 e comentário opcional)");

        g.MapPost("/nps/dismiss", async (ClaimsPrincipal user, IFeedbackService feedback, CancellationToken ct) =>
                (await feedback.DismissNpsAsync(ImpersonationService.IsImpersonating(user), ct)).ToHttp())
            .WithSummary("\"Agora não\": a pesquisa volta depois de um tempo");

        g.MapPost("/suggestions", async (SuggestionRequest req, ClaimsPrincipal user, IFeedbackService feedback, CancellationToken ct) =>
                (await feedback.SuggestAsync(req, ImpersonationService.IsImpersonating(user), ct))
                    .ToHttp(s => TypedResults.Created((string?)null, s)))
            .WithSummary("Manda uma sugestão de melhoria para a equipe do produto");

        // Uso que só a tela percebe (busca rápida, tema escuro, tela "Para assinar"). Só as chaves marcadas no catálogo.
        api.MapPost("/usage", async (UsageEventRequest req, ClaimsPrincipal user, FeatureUsageRecorder recorder) =>
            {
                if (FeatureCatalog.Find(req.Feature) is not { ClientReported: true } feature)
                    return ResultHttp.Problem(StatusCodes.Status400BadRequest, "Funcionalidade desconhecida.", "unknown_feature");
                if (FeatureUsageFilter.OrganizationOf(user) is { } orgId)
                    await recorder.RecordAsync(orgId, feature.Key);
                return TypedResults.NoContent();
            })
            .RequireAuthorization()
            .WithTags("Opinião")
            .WithSummary("Conta o uso de uma funcionalidade da tela (sem dados pessoais)");

        return api;
    }
}

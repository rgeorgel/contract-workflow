using Contratos.Api.Security;
using Contratos.Application.Platform;
using Contratos.Application.Approvals;

namespace Contratos.Api.Endpoints;

internal static class ApprovalEndpoints
{
    public static RouteGroupBuilder MapApprovalEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/approval-workflow").WithTags("Aprovação").RequireAuthorization();

        g.MapGet("/", async (IApprovalWorkflowService workflows, HttpContext http, CancellationToken ct) =>
            {
                var w = await workflows.GetAsync(ct);
                ETags.Set(http, w.RowVersion);
                return TypedResults.Ok(w);
            })
            .WithSummary("Fluxo de aprovação da organização (o padrão, se nunca foi salvo)");

        g.MapPut("/", async (SaveApprovalWorkflowRequest req, IApprovalWorkflowService workflows, HttpContext http, CancellationToken ct) =>
                (await workflows.SaveAsync(req, ETags.IfMatch(http), ct)).ToHttp(w =>
                {
                    ETags.Set(http, w.RowVersion);
                    return TypedResults.Ok(w);
                }))
            .RequireAuthorization(Policies.IsAdmin)
            .WithSummary("Salva o desenho do fluxo e liga ou desliga a aprovação (If-Match opcional)")
            .TrackFeature(FeatureCatalog.ApprovalWorkflow);

        return api;
    }
}

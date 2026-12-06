using Contratos.Api.Security;
using Contratos.Application.Contracts;
using Contratos.Application.Platform;

namespace Contratos.Api.Endpoints;

/// <summary>Campos personalizados e etiquetas da organização. Todos leem; só o Admin muda.</summary>
internal static class ContractLabelsEndpoints
{
    public static RouteGroupBuilder MapContractLabelsEndpoints(this RouteGroupBuilder api)
    {
        var fields = api.MapGroup("/contract-fields").WithTags("Etiquetas e campos").RequireAuthorization();

        fields.MapGet("/", async (IContractFieldService svc, CancellationToken ct) => TypedResults.Ok(await svc.ListAsync(ct)))
            .WithSummary("Campos personalizados, na ordem da tela, com quantos contratos têm valor em cada um");

        fields.MapPost("/", async (SaveContractFieldRequest req, IContractFieldService svc, CancellationToken ct) =>
                (await svc.CreateAsync(req, ct)).ToHttp(f => TypedResults.Created($"/api/v1/contract-fields/{f.Id}", f)))
            .RequireAuthorization(Policies.IsAdmin)
            .WithSummary("Cria um campo (texto, número, data ou lista de opções)")
            .TrackFeature(FeatureCatalog.CustomFields);

        // "order" nunca casa com {id:guid}.
        fields.MapPut("/order", async (ReorderContractFieldsRequest req, IContractFieldService svc, CancellationToken ct) =>
                (await svc.ReorderAsync(req, ct)).ToHttp())
            .RequireAuthorization(Policies.IsAdmin)
            .WithSummary("Muda a ordem dos campos (todos os ids, na ordem nova)");

        fields.MapPut("/{id:guid}", async (Guid id, SaveContractFieldRequest req, IContractFieldService svc, CancellationToken ct) =>
                (await svc.UpdateAsync(id, req, ct)).ToHttp())
            .RequireAuthorization(Policies.IsAdmin)
            .WithSummary("Renomeia ou troca as opções (o tipo não muda)")
            .TrackFeature(FeatureCatalog.CustomFields);

        fields.MapDelete("/{id:guid}", async (Guid id, IContractFieldService svc, CancellationToken ct) =>
                (await svc.DeleteAsync(id, ct)).ToHttp())
            .RequireAuthorization(Policies.IsAdmin)
            .WithSummary("Exclui o campo e apaga o valor dele em todos os contratos");

        var tags = api.MapGroup("/contract-tags").WithTags("Etiquetas e campos").RequireAuthorization();

        tags.MapGet("/", async (IContractFieldService svc, CancellationToken ct) => TypedResults.Ok(await svc.ListTagsAsync(ct)))
            .WithSummary("Etiquetas em uso, com quantos contratos têm cada uma");

        // O nome vai no corpo, e não na rota: etiquetas podem ter "/", "?" e espaços.
        tags.MapPost("/rename", async (RenameTagRequest req, IContractFieldService svc, CancellationToken ct) =>
                (await svc.RenameTagAsync(req, ct)).ToHttp())
            .RequireAuthorization(Policies.IsAdmin)
            .WithSummary("Renomeia em todos os contratos; com o nome de outra etiqueta, as duas viram uma só")
            .TrackFeature(FeatureCatalog.Tags);

        tags.MapPost("/delete", async (DeleteTagRequest req, IContractFieldService svc, CancellationToken ct) =>
                (await svc.DeleteTagAsync(req, ct)).ToHttp())
            .RequireAuthorization(Policies.IsAdmin)
            .WithSummary("Tira a etiqueta de todos os contratos")
            .TrackFeature(FeatureCatalog.Tags);

        return api;
    }
}

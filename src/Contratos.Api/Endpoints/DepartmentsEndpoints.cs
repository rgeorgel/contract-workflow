using Contratos.Api.Security;
using Contratos.Application.Platform;
using Contratos.Application.Users;

namespace Contratos.Api.Endpoints;

internal static class DepartmentsEndpoints
{
    public static RouteGroupBuilder MapDepartmentsEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/departments").WithTags("Departamentos").RequireAuthorization(Policies.IsAdmin);

        g.MapGet("/", async (IDepartmentService departments, CancellationToken ct) => TypedResults.Ok(await departments.ListAsync(ct)))
            .WithSummary("Departamentos (Jurídico, Contabilidade...), com as pessoas e as ações do fluxo que usam cada um");

        g.MapPost("/", async (SaveDepartmentRequest req, IDepartmentService departments, CancellationToken ct) =>
                (await departments.CreateAsync(req, ct)).ToHttp(d => TypedResults.Created($"/api/v1/departments/{d.Id}", d)))
            .WithSummary("Cria um departamento")
            .TrackFeature(FeatureCatalog.Departments);

        g.MapPut("/{id:guid}", async (Guid id, SaveDepartmentRequest req, IDepartmentService departments, CancellationToken ct) =>
                (await departments.UpdateAsync(id, req, ct)).ToHttp())
            .WithSummary("Renomeia ou muda a descrição")
            .TrackFeature(FeatureCatalog.Departments);

        g.MapDelete("/{id:guid}", async (Guid id, IDepartmentService departments, CancellationToken ct) =>
                (await departments.DeleteAsync(id, ct)).ToHttp())
            .WithSummary("Exclui (recusa enquanto o fluxo de aprovação depender dele)");

        api.MapPut("/users/{id:guid}/departments", async (Guid id, SetUserDepartmentsRequest req, IDepartmentService departments, CancellationToken ct) =>
                (await departments.SetUserDepartmentsAsync(id, req, ct)).ToHttp())
            .WithTags("Usuários").RequireAuthorization(Policies.IsAdmin)
            .WithSummary("Troca os departamentos de uma pessoa")
            .TrackFeature(FeatureCatalog.Departments);

        return api;
    }
}

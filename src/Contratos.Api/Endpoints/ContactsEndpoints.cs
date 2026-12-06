using Contratos.Api.Security;
using Contratos.Application.Contacts;
using Contratos.Application.Platform;

namespace Contratos.Api.Endpoints;

internal static class ContactsEndpoints
{
    public static RouteGroupBuilder MapContactsEndpoints(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/contacts").WithTags("Contatos").RequireAuthorization();

        g.MapGet("/", async (string? q, int? page, int? pageSize, string? sort, IContactService contacts, CancellationToken ct) =>
                TypedResults.Ok(await contacts.ListAsync(new ContactListQuery(q, page ?? 1, pageSize ?? 20, sort), ct)))
            .WithSummary("Agenda: busca por nome, e-mail, celular ou CPF (sort=recent para o autocompletar)");

        g.MapGet("/{id:guid}", async (Guid id, IContactService contacts, CancellationToken ct) =>
                (await contacts.GetAsync(id, ct)).ToHttp())
            .WithSummary("Detalhe do contato, com quantos contratos ele assina");

        g.MapPost("/", async (ContactRequest req, IContactService contacts, CancellationToken ct) =>
                (await contacts.CreateAsync(req, ct)).ToHttp(c => TypedResults.Created($"/api/v1/contacts/{c.Id}", c)))
            .WithSummary("Adiciona alguém à agenda")
            .TrackFeature(FeatureCatalog.Contacts);

        g.MapPut("/{id:guid}", async (Guid id, ContactRequest req, IContactService contacts, CancellationToken ct) =>
                (await contacts.UpdateAsync(id, req, ct)).ToHttp())
            .WithSummary("Edita o contato (não muda contratos já criados)")
            .TrackFeature(FeatureCatalog.Contacts);

        g.MapDelete("/{id:guid}", async (Guid id, IContactService contacts, CancellationToken ct) =>
                (await contacts.DeleteAsync(id, ct)).ToHttp())
            .WithSummary("Tira da agenda; os contratos continuam iguais");

        g.MapPost("/import", async (IContactService contacts, CancellationToken ct) =>
                (await contacts.ImportFromContractsAsync(ct)).ToHttp())
            .WithSummary("Monta a agenda com os signatários dos contratos que ainda não estão nela")
            .TrackFeature(FeatureCatalog.Contacts);

        return api;
    }
}

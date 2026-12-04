using Contratos.Application.Common;
using Contratos.Application.Contacts;
using Contratos.Application.Contracts;
using Contratos.Domain.Contacts;
using Contratos.Domain.Contracts;
using Contratos.Domain.Templates;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Contacts;

internal sealed class ContactService(AppDbContext db, ICurrentTenant tenant) : IContactService
{
    private static readonly Error NotFound = Error.NotFound("Contato não encontrado.");
    private static readonly Error CannotEdit = Error.Forbidden("Seu perfil não permite alterar os contatos.");

    public async Task<Paged<ContactDto>> ListAsync(ContactListQuery q, CancellationToken ct)
    {
        var page = Math.Max(1, q.Page);
        var pageSize = Math.Clamp(q.PageSize, 1, 100);
        var query = db.Contacts.AsNoTracking();

        var term = q.Q?.Trim() ?? "";
        if (term.Length > 0)
        {
            var like = SearchText.Contains(term);
            var digits = Documents.Digits(term);
            // Celular e CPF por trecho de dígitos ("98765", "529.982"), a partir de 3 para não casar com tudo.
            query = digits.Length >= 3
                ? query.Where(c => EF.Functions.ILike(AppDbContext.ImmutableUnaccent(c.Name), like) || EF.Functions.ILike(c.Email!, like)
                    || c.Phone!.Contains(digits) || c.Cpf!.Contains(digits))
                : query.Where(c => EF.Functions.ILike(AppDbContext.ImmutableUnaccent(c.Name), like) || EF.Functions.ILike(c.Email!, like));
        }

        if (q.Sort == "recent")
        {
            // Autocompletar: quem começa com o que foi digitado vem antes, depois os usados há menos tempo.
            var prefix = SearchText.StartsWith(term);
            query = query
                .OrderByDescending(c => term.Length > 0 && EF.Functions.ILike(AppDbContext.ImmutableUnaccent(c.Name), prefix))
                .ThenByDescending(c => c.LastUsedAt.HasValue).ThenByDescending(c => c.LastUsedAt)
                .ThenBy(c => c.Name).ThenBy(c => c.Id);
        }
        else
        {
            query = query.OrderBy(c => c.Name).ThenBy(c => c.Id);
        }

        var total = await query.CountAsync(ct);
        var items = await Project(query.Skip((page - 1) * pageSize).Take(pageSize)).ToListAsync(ct);
        return new Paged<ContactDto>(items, page, pageSize, total);
    }

    public async Task<Result<ContactDto>> GetAsync(Guid id, CancellationToken ct) =>
        await Project(db.Contacts.AsNoTracking().Where(c => c.Id == id)).SingleOrDefaultAsync(ct) is { } dto ? dto : NotFound;

    public async Task<Result<ContactDto>> CreateAsync(ContactRequest req, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        if (await ValidateAsync(req, null, ct) is { } invalid)
            return invalid;

        var contact = new Contact(tenant.RequireOrganizationId(), ToData(req));
        db.Contacts.Add(contact);
        if (await SaveAsync(ct) is { } conflict)
            return conflict;
        return await GetAsync(contact.Id, ct);
    }

    public async Task<Result<ContactDto>> UpdateAsync(Guid id, ContactRequest req, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (contact is null)
            return NotFound;
        if (await ValidateAsync(req, id, ct) is { } invalid)
            return invalid;

        contact.Update(ToData(req));
        if (await SaveAsync(ct) is { } conflict)
            return conflict;
        return await GetAsync(id, ct);
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (contact is null)
            return NotFound;
        // O banco tira o vínculo dos signatários (ON DELETE SET NULL); os contratos não mudam.
        db.Contacts.Remove(contact);
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }

    public async Task<Result<ContactImportResult>> ImportFromContractsAsync(CancellationToken ct)
    {
        if (!tenant.CanEditContracts())
            return CannotEdit;
        var orgId = tenant.RequireOrganizationId();

        // Do contrato mais antigo para o mais novo: os dados mais recentes de cada pessoa ficam por último.
        var signers = await (
                from s in db.ContractSigners
                join c in db.Contracts on s.ContractId equals c.Id
                where s.ContactId == null
                orderby c.CreatedAt, s.SignOrder
                select new { Signer = s, c.CreatedAt })
            .ToListAsync(ct);
        if (signers.Count == 0)
            return new ContactImportResult(0, 0);

        var contacts = await db.Contacts.ToListAsync(ct);
        var byEmail = contacts.Where(c => c.Email is not null).ToDictionary(c => c.Email!);
        var byCpf = contacts.Where(c => c.Cpf is not null).GroupBy(c => c.Cpf!).ToDictionary(g => g.Key, g => g.First());
        var byPhone = contacts.Where(c => c.Email is null && c.Phone is not null)
            .GroupBy(c => PhoneKey(c.Phone!, c.Name)).ToDictionary(g => g.Key, g => g.First());

        var created = 0;
        foreach (var (signer, at) in signers.Select(r => (r.Signer, r.CreatedAt)))
        {
            var email = Contact.NormalizeEmail(signer.Email);
            var contact = email is not null ? byEmail.GetValueOrDefault(email) : null;
            contact ??= signer.Cpf is not null ? byCpf.GetValueOrDefault(signer.Cpf) : null;
            contact ??= email is null && signer.Phone is not null ? byPhone.GetValueOrDefault(PhoneKey(signer.Phone, signer.Name)) : null;

            var data = new ContactData(signer.Name, signer.Email, signer.Phone, signer.Cpf, signer.DeliveryMethod);
            if (contact is null)
            {
                contact = new Contact(orgId, data);
                db.Contacts.Add(contact);
                created++;
            }
            else
            {
                var previousEmail = contact.Email;
                contact.Merge(data, keepEmail: email is not null && email != contact.Email && byEmail.ContainsKey(email));
                if (previousEmail is not null && previousEmail != contact.Email)
                    byEmail.Remove(previousEmail);
            }

            if (contact.Email is not null)
                byEmail[contact.Email] = contact;
            if (contact.Cpf is not null)
                byCpf.TryAdd(contact.Cpf, contact);
            if (contact.Email is null && contact.Phone is not null)
                byPhone.TryAdd(PhoneKey(contact.Phone, contact.Name), contact);

            signer.LinkContact(contact.Id);
            contact.MarkUsed(at);
        }

        await db.SaveChangesAsync(ct);
        return new ContactImportResult(created, signers.Count);
    }

    // ---------- Apoio ----------

    private IQueryable<ContactDto> Project(IQueryable<Contact> query) => query.Select(c => new ContactDto(
        c.Id, c.Name, c.Email, c.Phone, c.Cpf, c.DeliveryMethod,
        // Pelos contratos (com os filtros globais): o mesmo número que a lista "contratos com esta pessoa" mostra,
        // sem os da lixeira nem os de teste.
        db.Contracts.Count(k => k.Signers.Any(s => s.ContactId == c.Id)),
        c.LastUsedAt, c.CreatedAt));

    private async Task<Error?> ValidateAsync(ContactRequest req, Guid? currentId, CancellationToken ct)
    {
        var errors = ContactValidator.Validate(req);
        if (errors.IsEmpty && Contact.NormalizeEmail(req.Email) is { } email
            && await db.Contacts.Where(c => c.Email == email && c.Id != currentId).Select(c => c.Name).FirstOrDefaultAsync(ct) is { } owner)
            errors.Add("email", $"Este e-mail já está na agenda, no contato {owner}.");
        return errors.IsEmpty ? null : Error.Validation(errors);
    }

    /// <summary>Duas gravações ao mesmo tempo com o mesmo e-mail: a segunda esbarra no índice único.</summary>
    private async Task<Error?> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            return Error.Validation("email", "Este e-mail já está na agenda.");
        }
    }

    private static ContactData ToData(ContactRequest req) => new(
        req.Name!.Trim(), req.Email,
        ContractValidator.NormalizePhone(req.Phone) is { Length: > 0 } p ? p : null,
        req.Cpf, req.DeliveryMethod ?? DeliveryMethod.Email);

    private static string PhoneKey(string phone, string name) => $"{phone}|{name.Trim().ToLowerInvariant()}";
}

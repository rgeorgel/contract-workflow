using Contratos.Domain.Contacts;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Contacts;

/// <summary>
/// Liga os signatários à agenda da organização. Quem é a mesma pessoa: o contato escolhido na tela; senão o
/// mesmo e-mail; senão o mesmo CPF. Só grava na agenda quando pedem (<c>saveContact</c>); sem isso, apenas
/// reconhece quem já está nela. Nada é gravado aqui: quem chama salva junto com o contrato.
/// </summary>
internal sealed class ContactBook(AppDbContext db, TimeProvider clock)
{
    public Task<bool> ExistsAsync(Guid contactId, CancellationToken ct) => db.Contacts.AnyAsync(c => c.Id == contactId, ct);

    /// <summary>Signatário recém-adicionado ou editado no rascunho (os dados já estão normalizados nele).</summary>
    public async Task SyncAsync(Guid organizationId, ContractSigner signer, Guid? contactId, bool save, CancellationToken ct)
    {
        var contact = contactId is { } id ? await db.Contacts.SingleOrDefaultAsync(c => c.Id == id, ct) : null;
        contact ??= await MatchAsync(signer, matchPhone: save, ct);

        if (save)
        {
            var data = new ContactData(signer.Name, signer.Email, signer.Phone, signer.Cpf, signer.DeliveryMethod);
            if (contact is null)
            {
                contact = new Contact(organizationId, data);
                db.Contacts.Add(contact);
            }
            else
            {
                // E-mail novo que já é de outra pessoa da agenda: atualiza o resto e mantém o e-mail do contato.
                var email = Contact.NormalizeEmail(signer.Email);
                var taken = email is not null && email != contact.Email
                    && await db.Contacts.AnyAsync(c => c.Email == email && c.Id != contact.Id, ct);
                contact.Merge(data, keepEmail: taken);
            }
        }

        signer.LinkContact(contact?.Id);
        contact?.MarkUsed(clock.GetUtcNow());
    }

    /// <summary>Lote e API pública: reconhece quem já está na agenda pelo e-mail ou CPF, sem criar contatos.</summary>
    public async Task LinkExistingAsync(IEnumerable<ContractSigner> signers, CancellationToken ct)
    {
        var list = signers.Where(s => s.ContactId is null).ToList();
        var emails = list.Select(s => Contact.NormalizeEmail(s.Email)).OfType<string>().Distinct().ToList();
        var cpfs = list.Select(s => s.Cpf).OfType<string>().Distinct().ToList();
        if (emails.Count == 0 && cpfs.Count == 0)
            return;

        var contacts = await db.Contacts
            .Where(c => (c.Email != null && emails.Contains(c.Email)) || (c.Cpf != null && cpfs.Contains(c.Cpf)))
            .ToListAsync(ct);
        var now = clock.GetUtcNow();
        foreach (var signer in list)
        {
            var email = Contact.NormalizeEmail(signer.Email);
            var contact = contacts.FirstOrDefault(c => email is not null && c.Email == email)
                ?? contacts.Where(c => signer.Cpf is not null && c.Cpf == signer.Cpf).MaxBy(c => c.LastUsedAt);
            signer.LinkContact(contact?.Id);
            contact?.MarkUsed(now);
        }
    }

    /// <summary>
    /// Mesmo e-mail, senão mesmo CPF. Pelo celular só quando vai gravar e o signatário não tem e-mail,
    /// e com o mesmo nome (um celular às vezes é de mais de uma pessoa da família).
    /// </summary>
    private async Task<Contact?> MatchAsync(ContractSigner signer, bool matchPhone, CancellationToken ct)
    {
        var email = Contact.NormalizeEmail(signer.Email);
        if (email is not null && await db.Contacts.SingleOrDefaultAsync(c => c.Email == email, ct) is { } byEmail)
            return byEmail;
        if (signer.Cpf is { } cpf
            && await db.Contacts.Where(c => c.Cpf == cpf).OrderByDescending(c => c.LastUsedAt).FirstOrDefaultAsync(ct) is { } byCpf)
            return byCpf;
        if (matchPhone && email is null && signer.Phone is { } phone)
        {
            var name = signer.Name.ToLower();
            return await db.Contacts.FirstOrDefaultAsync(c => c.Phone == phone && c.Name.ToLower() == name, ct);
        }
        return null;
    }
}

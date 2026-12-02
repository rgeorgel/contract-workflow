using Contratos.Domain.Contracts;
using Contratos.Domain.Templates;

namespace Contratos.Domain.Contacts;

/// <summary>
/// Pessoa da agenda da organização: quem costuma assinar os contratos. Preenche o signatário com um clique
/// e reúne os contratos em que a pessoa aparece (<see cref="ContractSigner.ContactId"/>).
/// </summary>
public sealed class Contact
{
    public const int NameMaxLength = 100;
    public const int EmailMaxLength = 256;

    private Contact() { } // EF Core

    public Contact(Guid organizationId, ContactData data)
    {
        Id = Guid.CreateVersion7();
        OrganizationId = organizationId;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
        Update(data);
    }

    public Guid Id { get; private set; }
    public Guid OrganizationId { get; private set; }
    public string Name { get; private set; } = null!;
    /// <summary>Sempre em minúsculas: é por ele que a agenda reconhece a pessoa (único na organização).</summary>
    public string? Email { get; private set; }
    /// <summary>Formato internacional, ex.: +5511987654321.</summary>
    public string? Phone { get; private set; }
    /// <summary>Só os 11 dígitos.</summary>
    public string? Cpf { get; private set; }
    /// <summary>Canal preferido para o link de assinatura.</summary>
    public DeliveryMethod DeliveryMethod { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    /// <summary>Última vez que virou signatário de um contrato (ordena a busca da agenda).</summary>
    public DateTimeOffset? LastUsedAt { get; private set; }

    public void Update(ContactData d)
    {
        Name = d.Name.Trim();
        Email = NormalizeEmail(d.Email);
        Phone = string.IsNullOrWhiteSpace(d.Phone) ? null : d.Phone.Trim();
        Cpf = string.IsNullOrWhiteSpace(d.Cpf) ? null : Documents.Digits(d.Cpf);
        DeliveryMethod = d.DeliveryMethod;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Completa a agenda com o que veio de um signatário: o que foi informado substitui, o que ficou em branco
    /// mantém o que a agenda já sabia (um contrato só por e-mail não apaga o celular guardado).
    /// </summary>
    public void Merge(ContactData d, bool keepEmail = false) => Update(new ContactData(
        d.Name,
        keepEmail || string.IsNullOrWhiteSpace(d.Email) ? Email : d.Email,
        string.IsNullOrWhiteSpace(d.Phone) ? Phone : d.Phone,
        string.IsNullOrWhiteSpace(d.Cpf) ? Cpf : d.Cpf,
        d.DeliveryMethod));

    public void MarkUsed(DateTimeOffset at)
    {
        if (LastUsedAt is null || LastUsedAt < at)
            LastUsedAt = at;
    }

    public static string? NormalizeEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
}

public sealed record ContactData(string Name, string? Email, string? Phone, string? Cpf, DeliveryMethod DeliveryMethod);

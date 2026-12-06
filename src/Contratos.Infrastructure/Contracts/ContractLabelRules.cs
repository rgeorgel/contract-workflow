using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Contracts;

/// <summary>
/// Regras de etiquetas e campos personalizados, usadas pela tela do contrato, pela API, pelas ações em massa e pelos
/// filtros da lista: limpar e validar, reaproveitar a grafia de uma etiqueta que já existe e montar o filtro.
/// </summary>
internal sealed class ContractLabelRules(AppDbContext db, ICurrentTenant tenant)
{
    /// <summary>O que gravar no contrato, o que mudou (para a linha do tempo) e os erros, por campo.</summary>
    public sealed record Prepared(List<string> Tags, Dictionary<string, string> CustomFields, Dictionary<string, string?>? Event, ValidationErrors Errors);

    private List<string>? _knownTags;
    private List<ContractField>? _fields;

    /// <summary>Todas as etiquetas usadas na organização (inclusive na lixeira), sem repetir.</summary>
    public async Task<IReadOnlyList<string>> KnownTagsAsync(CancellationToken ct)
    {
        var orgId = tenant.RequireOrganizationId();
        return _knownTags ??= await db.Database
            .SqlQuery<string>($"SELECT DISTINCT unnest(tags) AS \"Value\" FROM contracts WHERE organization_id = {orgId}")
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ContractField>> FieldsAsync(CancellationToken ct) =>
        _fields ??= await db.ContractFields.AsNoTracking().OrderBy(f => f.Position).ThenBy(f => f.CreatedAt).ToListAsync(ct);

    /// <summary>
    /// A etiqueta limpa, com a grafia que já existe na organização ("URGENTE" vira "urgente" se ela já está em uso)
    /// ou em <paramref name="alsoKnown"/>. Sem etiqueta, vem o motivo.
    /// </summary>
    public async Task<(string? Tag, string? Error)> CanonicalTagAsync(string? raw, List<string>? alsoKnown, CancellationToken ct)
    {
        var clean = ContractTags.Clean(raw);
        if (clean is null)
            return (null, "Escreva a etiqueta.");
        if (clean.Length > ContractTags.MaxLength)
            return (null, $"Use no máximo {ContractTags.MaxLength} caracteres por etiqueta.");
        var key = ContractTags.Comparable(clean);
        var existing = (alsoKnown ?? []).Concat(await KnownTagsAsync(ct)).FirstOrDefault(t => ContractTags.Comparable(t) == key);
        return (existing ?? clean, null);
    }

    /// <summary>Uma etiqueta pedida por quem filtra: a grafia gravada, ou ela mesma se não existir (o filtro não acha nada).</summary>
    public async Task<string?> TagForFilterAsync(string raw, CancellationToken ct) =>
        ContractTags.Clean(raw) is { } clean
            ? (await KnownTagsAsync(ct)).FirstOrDefault(t => ContractTags.Comparable(t) == ContractTags.Comparable(clean)) ?? clean
            : null;

    /// <summary>
    /// Junta o pedido ao que o contrato já tem. <paramref name="tags"/> null mantém as etiquetas; com valor, troca a
    /// lista. Em <paramref name="customFields"/> vão só as chaves que mudam (vazio ou null apaga). Um valor igual ao
    /// gravado passa sem validar de novo: a opção pode ter saído da lista depois, e isso não pode travar quem só mexeu
    /// em outro campo.
    /// </summary>
    public async Task<Prepared> PrepareAsync(
        IReadOnlyList<string> currentTags, IReadOnlyDictionary<string, string> currentFields,
        IReadOnlyList<string>? tags, IReadOnlyDictionary<string, string?>? customFields, CancellationToken ct)
    {
        var errors = new ValidationErrors();

        var newTags = currentTags.ToList();
        if (tags is not null)
        {
            newTags = [];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in tags)
            {
                var (tag, error) = await CanonicalTagAsync(raw, newTags, ct);
                if (error is not null)
                {
                    // Etiqueta vazia (vírgula sobrando) é só ignorada.
                    if (ContractTags.Clean(raw) is not null)
                        errors.Add("tags", error);
                    continue;
                }
                if (seen.Add(ContractTags.Comparable(tag!)))
                    newTags.Add(tag!);
            }
            if (newTags.Count > ContractTags.MaxPerContract)
                errors.Add("tags", $"Use no máximo {ContractTags.MaxPerContract} etiquetas por contrato.");
        }

        var newFields = currentFields.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var changedFields = new List<string>();
        if (customFields is { Count: > 0 })
        {
            var fields = (await FieldsAsync(ct)).ToDictionary(f => f.Key, StringComparer.Ordinal);
            foreach (var (key, raw) in customFields)
            {
                if (!fields.TryGetValue(key, out var field))
                {
                    errors.Add($"customFields.{key}", "Este campo personalizado não existe. Veja os campos em Etiquetas e campos.");
                    continue;
                }
                var value = raw?.Trim() ?? "";
                currentFields.TryGetValue(key, out var current);
                if (value == current)
                    continue;
                if (field.Validate(value, out var canonical) is { } error)
                {
                    errors.Add($"customFields.{key}", error);
                    continue;
                }
                if (canonical.Length == 0)
                    newFields.Remove(key);
                else
                    newFields[key] = canonical;
                if (canonical != (current ?? ""))
                    changedFields.Add(field.Label);
            }
        }

        var added = newTags.Where(t => !currentTags.Contains(t, StringComparer.Ordinal)).ToList();
        var removed = currentTags.Where(t => !newTags.Contains(t, StringComparer.Ordinal)).ToList();
        Dictionary<string, string?>? payload = null;
        if (added.Count > 0 || removed.Count > 0 || changedFields.Count > 0)
        {
            payload = [];
            if (added.Count > 0)
                payload["added"] = string.Join(", ", added);
            if (removed.Count > 0)
                payload["removed"] = string.Join(", ", removed);
            if (changedFields.Count > 0)
                payload["fields"] = string.Join(", ", changedFields);
        }
        return new Prepared(newTags, newFields, payload, errors);
    }

    /// <summary>Filtros da lista: todas as etiquetas e todos os campos pedidos.</summary>
    public async Task<IQueryable<Contract>> FilterAsync(IQueryable<Contract> query, ContractListQuery q, CancellationToken ct)
    {
        foreach (var raw in q.Tags ?? [])
        {
            if (await TagForFilterAsync(raw, ct) is not { } tag)
                continue;
            query = query.Where(c => c.Tags.Contains(tag));
        }

        if (q.Fields is not { Count: > 0 })
            return query;
        var orgId = tenant.RequireOrganizationId();
        var fields = (await FieldsAsync(ct)).ToDictionary(f => f.Key, StringComparer.Ordinal);
        foreach (var filter in q.Fields)
        {
            // Campo que não existe (ou valor que não serve para o tipo): nenhum contrato tem.
            if (!fields.TryGetValue(filter.Key, out var field))
                return query.Where(c => false);
            IQueryable<Guid> ids;
            if (field.Type == ContractFieldType.Text)
            {
                var like = SearchText.Contains(filter.Value);
                ids = db.Database.SqlQuery<Guid>(
                    $"SELECT id AS \"Value\" FROM contracts WHERE organization_id = {orgId} AND immutable_unaccent(custom_fields ->> {field.Key}) ILIKE {like}");
            }
            else
            {
                if (field.Validate(filter.Value, out var canonical) is not null || canonical.Length == 0)
                    return query.Where(c => false);
                ids = db.Database.SqlQuery<Guid>(
                    $"SELECT id AS \"Value\" FROM contracts WHERE organization_id = {orgId} AND custom_fields ->> {field.Key} = {canonical}");
            }
            query = query.Where(c => ids.Contains(c.Id));
        }
        return query;
    }

    /// <summary>A busca é recalculada no banco a partir do que foi salvo (etiquetas e campos entram nela).</summary>
    public Task RefreshSearchAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
            return Task.CompletedTask;
        var array = ids.ToArray();
        return db.Database.ExecuteSqlAsync($"SELECT contracts_search_refresh(x) FROM unnest({array}) AS x", ct);
    }
}

using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Contratos.Infrastructure.Contracts;

/// <summary>
/// Cadastro dos campos personalizados e gestão das etiquetas da organização. Ler é para todos (a lista e o contrato
/// usam); mudar é do Admin. Renomear ou excluir uma etiqueta, ou excluir um campo, mexe em todos os contratos de uma
/// vez, inclusive os da lixeira, sem um evento por contrato na linha do tempo (seriam centenas).
/// </summary>
internal sealed class ContractFieldService(AppDbContext db, ICurrentTenant tenant, ContractLabelRules rules) : IContractFieldService
{
    private static readonly Error NotFound = Error.NotFound("Campo personalizado não encontrado.");
    private static readonly Error AdminOnly = Error.Forbidden("Só um Admin cuida dos campos personalizados e das etiquetas.");

    // ---------- Campos ----------

    public async Task<IReadOnlyList<ContractFieldDto>> ListAsync(CancellationToken ct)
    {
        var orgId = tenant.RequireOrganizationId();
        var fields = await db.ContractFields.AsNoTracking().OrderBy(f => f.Position).ThenBy(f => f.CreatedAt).ToListAsync(ct);
        var counts = (await db.Database.SqlQuery<KeyCount>($"""
                SELECT k AS "Key", count(*)::int AS "Count"
                FROM contracts c, jsonb_object_keys(c.custom_fields) AS k
                WHERE c.organization_id = {orgId} AND c.is_test = false
                GROUP BY k
                """).ToListAsync(ct))
            .ToDictionary(x => x.Key, x => x.Count, StringComparer.Ordinal);
        return fields.Select(f => Dto(f, counts.GetValueOrDefault(f.Key))).ToList();
    }

    public async Task<Result<ContractFieldDto>> CreateAsync(SaveContractFieldRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return AdminOnly;
        var errors = await ValidateAsync(req, null, ct);
        if (req.Type is null)
            errors.Add("type", "Escolha o tipo do campo.");
        if (await db.ContractFields.CountAsync(ct) >= ContractField.MaxPerOrganization)
            errors.Add("label", $"Use no máximo {ContractField.MaxPerOrganization} campos personalizados.");
        if (!errors.IsEmpty)
            return Error.Validation(errors);

        var keys = await db.ContractFields.Select(f => f.Key).ToListAsync(ct);
        var baseKey = ContractField.KeyFrom(req.Label!);
        var key = baseKey;
        for (var i = 2; keys.Contains(key, StringComparer.Ordinal); i++)
            key = $"{baseKey}_{i}";
        var position = await db.ContractFields.Select(f => (int?)f.Position).MaxAsync(ct) ?? 0;

        var field = new ContractField(tenant.RequireOrganizationId(), key, req.Label!, req.Type!.Value, Options(req), position + 1);
        db.ContractFields.Add(field);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            // Outro Admin criou um campo com o mesmo nome no mesmo instante.
            return Error.Validation("label", "Já existe um campo com este nome.");
        }
        return Dto(field, 0);
    }

    public async Task<Result<ContractFieldDto>> UpdateAsync(Guid id, SaveContractFieldRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return AdminOnly;
        var field = await db.ContractFields.SingleOrDefaultAsync(f => f.Id == id, ct);
        if (field is null)
            return NotFound;
        var errors = await ValidateAsync(req with { Type = field.Type }, id, ct);
        if (req.Type is { } type && type != field.Type)
            errors.Add("type", "O tipo não muda depois de criado. Crie outro campo e exclua este.");
        if (!errors.IsEmpty)
            return Error.Validation(errors);

        field.Update(req.Label!, Options(req with { Type = field.Type }));
        await db.SaveChangesAsync(ct);
        return (await ListAsync(ct)).Single(f => f.Id == id);
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return AdminOnly;
        var field = await db.ContractFields.SingleOrDefaultAsync(f => f.Id == id, ct);
        if (field is null)
            return NotFound;

        var orgId = tenant.RequireOrganizationId();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.ContractFields.Remove(field);
        await db.SaveChangesAsync(ct);
        // Sem o campo, o valor não aparece em lugar nenhum: sai dos contratos (e da busca), para não voltar se
        // alguém criar outro campo com o mesmo nome.
        var changed = await db.Database.SqlQuery<Guid>($"""
                UPDATE contracts SET custom_fields = custom_fields - {field.Key}, updated_at = now()
                WHERE organization_id = {orgId} AND jsonb_exists(custom_fields, {field.Key})
                RETURNING id AS "Value"
                """).ToListAsync(ct);
        await rules.RefreshSearchAsync(changed, ct);
        await tx.CommitAsync(ct);
        return Result.Ok();
    }

    public async Task<Result<IReadOnlyList<ContractFieldDto>>> ReorderAsync(ReorderContractFieldsRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return AdminOnly;
        var ids = req.Ids ?? [];
        var fields = await db.ContractFields.ToListAsync(ct);
        if (ids.Count != fields.Count || ids.Distinct().Count() != ids.Count || fields.Any(f => !ids.Contains(f.Id)))
            return Error.Validation("ids", "Mande todos os campos, cada um uma vez, na ordem nova. Recarregue a página e tente de novo.");
        foreach (var f in fields)
            f.MoveTo(ids.IndexOf(f.Id) + 1);
        await db.SaveChangesAsync(ct);
        return Result<IReadOnlyList<ContractFieldDto>>.Ok(await ListAsync(ct));
    }

    private async Task<ValidationErrors> ValidateAsync(SaveContractFieldRequest req, Guid? id, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        var label = req.Label?.Trim() ?? "";
        if (label.Length < 2)
            errors.Add("label", "Dê um nome ao campo, ex.: Centro de custo.");
        else if (label.Length > ContractField.LabelMaxLength)
            errors.Add("label", $"Use no máximo {ContractField.LabelMaxLength} caracteres.");
        else
        {
            var key = ContractTags.Comparable(label);
            var labels = await db.ContractFields.Where(f => f.Id != id).Select(f => f.Label).ToListAsync(ct);
            if (labels.Any(l => ContractTags.Comparable(l) == key))
                errors.Add("label", "Já existe um campo com este nome.");
        }

        if (req.Type == ContractFieldType.Choice)
        {
            var options = Options(req);
            if (options.Count == 0)
                errors.Add("options", "Escreva as opções, uma por linha.");
            else if (options.Count > ContractField.MaxOptions)
                errors.Add("options", $"Use no máximo {ContractField.MaxOptions} opções.");
            else if (options.Any(o => o.Length > ContractField.OptionMaxLength))
                errors.Add("options", $"Use no máximo {ContractField.OptionMaxLength} caracteres por opção.");
            else if (options.Select(ContractTags.Comparable).Distinct().Count() != options.Count)
                errors.Add("options", "Há opções repetidas.");
        }
        return errors;
    }

    /// <summary>As opções limpas, sem linhas vazias (só no tipo lista de opções).</summary>
    private static List<string> Options(SaveContractFieldRequest req) =>
        req.Type == ContractFieldType.Choice
            ? (req.Options ?? []).Select(ContractTags.Clean).OfType<string>().ToList()
            : [];

    private static ContractFieldDto Dto(ContractField f, int count) => new(f.Id, f.Key, f.Label, f.Type, f.Options, count);

    private sealed class KeyCount
    {
        public string Key { get; init; } = "";
        public int Count { get; init; }
    }

    // ---------- Etiquetas ----------

    public async Task<IReadOnlyList<TagUsage>> ListTagsAsync(CancellationToken ct)
    {
        var orgId = tenant.RequireOrganizationId();
        var test = tenant.IsTestMode;
        var rows = await db.Database.SqlQuery<KeyCount>($"""
                SELECT t AS "Key", count(*)::int AS "Count"
                FROM contracts c, unnest(c.tags) AS t
                WHERE c.organization_id = {orgId} AND c.is_test = {test} AND c.deleted_at IS NULL
                GROUP BY t
                """).ToListAsync(ct);
        return rows
            .OrderBy(r => ContractTags.Comparable(r.Key), StringComparer.Ordinal)
            .Select(r => new TagUsage(r.Key, r.Count))
            .ToList();
    }

    public async Task<Result<TagChangeResult>> RenameTagAsync(RenameTagRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return AdminOnly;
        var variants = await VariantsAsync(req.Name, ct);
        if (variants.Count == 0)
            return Error.NotFound("Nenhum contrato tem esta etiqueta.");
        var clean = ContractTags.Clean(req.NewName);
        if (clean is null)
            return Error.Validation("newName", "Escreva o nome novo.");
        if (clean.Length > ContractTags.MaxLength)
            return Error.Validation("newName", $"Use no máximo {ContractTags.MaxLength} caracteres.");

        // Nome novo igual a outra etiqueta (sem contar maiúsculas e acentos): as duas viram uma, com a grafia dela.
        // Igual à própria (só mudou a grafia): fica a grafia nova.
        var key = ContractTags.Comparable(clean);
        var target = (await rules.KnownTagsAsync(ct))
            .FirstOrDefault(t => ContractTags.Comparable(t) == key && !variants.Contains(t, StringComparer.Ordinal)) ?? clean;

        var orgId = tenant.RequireOrganizationId();
        var changed = new HashSet<Guid>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var old in variants.Where(v => v != target))
        {
            var ids = await db.Database.SqlQuery<Guid>($"""
                    UPDATE contracts
                    SET tags = CASE WHEN {target} = ANY(tags) THEN array_remove(tags, {old}) ELSE array_replace(tags, {old}, {target}) END,
                        updated_at = now()
                    WHERE organization_id = {orgId} AND {old} = ANY(tags)
                    RETURNING id AS "Value"
                    """).ToListAsync(ct);
            changed.UnionWith(ids);
        }
        await rules.RefreshSearchAsync(changed, ct);
        await tx.CommitAsync(ct);
        return new TagChangeResult(target, changed.Count);
    }

    public async Task<Result<TagChangeResult>> DeleteTagAsync(DeleteTagRequest req, CancellationToken ct)
    {
        if (!tenant.IsAdmin())
            return AdminOnly;
        var variants = await VariantsAsync(req.Name, ct);
        if (variants.Count == 0)
            return Error.NotFound("Nenhum contrato tem esta etiqueta.");

        var orgId = tenant.RequireOrganizationId();
        var changed = new HashSet<Guid>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var old in variants)
        {
            var ids = await db.Database.SqlQuery<Guid>($"""
                    UPDATE contracts SET tags = array_remove(tags, {old}), updated_at = now()
                    WHERE organization_id = {orgId} AND {old} = ANY(tags)
                    RETURNING id AS "Value"
                    """).ToListAsync(ct);
            changed.UnionWith(ids);
        }
        await rules.RefreshSearchAsync(changed, ct);
        await tx.CommitAsync(ct);
        return new TagChangeResult(variants[0], changed.Count);
    }

    /// <summary>As grafias gravadas da etiqueta (normalmente uma só).</summary>
    private async Task<List<string>> VariantsAsync(string? name, CancellationToken ct)
    {
        if (ContractTags.Clean(name) is not { } clean)
            return [];
        var key = ContractTags.Comparable(clean);
        return (await rules.KnownTagsAsync(ct)).Where(t => ContractTags.Comparable(t) == key).ToList();
    }
}

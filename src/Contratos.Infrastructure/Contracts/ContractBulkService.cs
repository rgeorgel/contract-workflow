using System.Globalization;
using System.IO.Compression;
using System.Text;
using Contratos.Application.Common;
using Contratos.Application.Contracts;
using Contratos.Application.Storage;
using Contratos.Domain.Contracts;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Contratos.Infrastructure.Contracts;

/// <summary>
/// Ações em massa da lista de contratos. Cancelar e mandar para a lixeira passam pelo <see cref="IContractService"/>
/// contrato a contrato, com as mesmas regras (e eventos, webhooks e devolução de cota) da tela do contrato.
/// </summary>
internal sealed class ContractBulkService(
    AppDbContext db,
    ICurrentTenant tenant,
    IContractService contracts,
    IFileStorage storage,
    ContractLabelRules labels,
    ILogger<ContractBulkService> logger) : IContractBulkService
{
    private static readonly TimeSpan Brt = TimeSpan.FromHours(-3);

    public async Task<Result<BulkActionResult>> RunAsync(BulkActionRequest req, CancellationToken ct)
    {
        var action = req.Action?.Trim().ToLowerInvariant();
        if (action is null || !BulkContractActions.All.Contains(action))
            return Error.Validation("action", "Escolha a ação: resend, cancel, trash, tag, untag ou department.");
        if (Ids(req.Ids) is not { } ids)
            return TooMany();
        if (action is not BulkContractActions.Trash && !tenant.CanEditContracts())
            return Error.Forbidden("Seu perfil não permite alterar contratos.");

        string? tag = null;
        if (action is BulkContractActions.Tag or BulkContractActions.Untag)
        {
            var (canonical, error) = await labels.CanonicalTagAsync(req.Tag, null, ct);
            if (canonical is null)
                return Error.Validation("tag", error!);
            tag = canonical;
        }

        // Número e título para a resposta; quem não aparece aqui não existe (ou é de outra organização).
        var found = await db.Contracts.AsNoTracking().Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.Number, c.Title }).ToDictionaryAsync(c => c.Id, ct);

        var items = action switch
        {
            BulkContractActions.Resend => await ResendAsync(ids, ct),
            BulkContractActions.Tag or BulkContractActions.Untag => await TagAsync(ids, tag!, action == BulkContractActions.Tag, ct),
            _ => await OneByOneAsync(ids, action, req, ct),
        };

        var result = items.Select(i => found.TryGetValue(i.Id, out var c) ? i with { Number = c.Number, Title = c.Title } : i).ToList();
        logger.LogInformation("Ação em massa {Action}: {Succeeded} de {Total} contratos", action, result.Count(i => i.Ok), result.Count);
        return new BulkActionResult(action, result.Count, result.Count(i => i.Ok), result);
    }

    /// <summary>
    /// Reenvio pela outbox, e não na hora como no botão do contrato: com dezenas de contratos, esperar a Autentique
    /// em cada um travaria a tela. A Autentique ignora o pedido para um link enviado há pouco.
    /// </summary>
    private async Task<List<BulkActionItem>> ResendAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var loaded = await db.Contracts.Include(c => c.Signers).Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var items = new List<BulkActionItem>(ids.Count);
        foreach (var id in ids)
        {
            if (!loaded.TryGetValue(id, out var contract))
            {
                items.Add(Failed(id, "not_found", "Contrato não encontrado."));
                continue;
            }
            if (!contract.IsOpen)
            {
                items.Add(Failed(id, "not_open", "Não está esperando assinatura."));
                continue;
            }
            var pending = contract.PendingSigners().ToList();
            if (pending.Count == 0)
            {
                items.Add(Failed(id, "nothing_to_resend", "Ninguém para reenviar: o link ainda não foi criado no provedor."));
                continue;
            }
            foreach (var signer in pending)
            {
                db.Enqueue(OutboxTypes.ResendSignature, new ResendMessage(contract.Id, signer.Id));
                db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.LinkResent, signer.Id, tenant.UserId,
                    new() { ["channel"] = signer.DeliveryMethod.ToString(), ["bulk"] = "true" }));
            }
            items.Add(new BulkActionItem(id, null, null, true, null, null, pending.Count));
        }
        await db.SaveChangesAsync(ct);
        return items;
    }

    /// <summary>
    /// Põe ou tira uma etiqueta, em qualquer status, numa gravação só. Quem já estava como pedido conta como feito.
    /// </summary>
    private async Task<List<BulkActionItem>> TagAsync(IReadOnlyList<Guid> ids, string tag, bool add, CancellationToken ct)
    {
        var loaded = await db.Contracts.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var items = new List<BulkActionItem>(ids.Count);
        var changed = new List<Guid>();
        foreach (var id in ids)
        {
            if (!loaded.TryGetValue(id, out var contract))
            {
                items.Add(Failed(id, "not_found", "Contrato não encontrado."));
                continue;
            }
            var has = contract.Tags.Contains(tag, StringComparer.Ordinal);
            if (add && !has && contract.Tags.Count >= ContractTags.MaxPerContract)
            {
                items.Add(Failed(id, "too_many_tags", $"Já tem {ContractTags.MaxPerContract} etiquetas, o máximo."));
                continue;
            }
            if (has != add)
            {
                var tags = add ? [.. contract.Tags, tag] : contract.Tags.Where(t => t != tag).ToList();
                contract.SetLabels(tags, contract.CustomFields);
                db.ContractEvents.Add(new ContractEvent(contract.Id, ContractEventTypes.LabelsChanged, actorUserId: tenant.UserId,
                    payload: new() { [add ? "added" : "removed"] = tag, ["bulk"] = "true" }));
                changed.Add(id);
            }
            items.Add(new BulkActionItem(id, null, null, true, null, null));
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Um dos contratos mudou no meio (uma assinatura chegou): nada foi gravado, a pessoa tenta de novo.
            return ids.Select(id => Failed(id, "concurrent_update", "O contrato mudou agora mesmo. Tente de novo.")).ToList();
        }
        await labels.RefreshSearchAsync(changed, ct);
        return items;
    }

    private async Task<List<BulkActionItem>> OneByOneAsync(IReadOnlyList<Guid> ids, string action, BulkActionRequest req, CancellationToken ct)
    {
        var items = new List<BulkActionItem>(ids.Count);
        foreach (var id in ids)
        {
            var error = action switch
            {
                BulkContractActions.Cancel => (await contracts.CancelAsync(id, ct)).Error,
                BulkContractActions.Department => (await contracts.SetDepartmentAsync(id, new SetContractDepartmentRequest(req.DepartmentId), ct)).Error,
                _ => (await contracts.DeleteAsync(id, req.AlsoInProvider, ct)).Error,
            };
            items.Add(error is null ? new BulkActionItem(id, null, null, true, null, null) : Failed(id, error.Code, error.Title));
            // Um contrato que falhou (ex.: alterado por outra pessoa) não pode ir junto no SaveChanges do próximo.
            db.ChangeTracker.Clear();
        }
        return items;
    }

    // ---------- Planilha ----------

    public async Task<Result<FileResult>> ExportCsvAsync(BulkSelectionRequest req, CancellationToken ct)
    {
        if (Ids(req.Ids) is not { } ids)
            return TooMany();
        var rows = await db.Contracts.AsNoTracking().Include(c => c.Signers)
            .Where(c => ids.Contains(c.Id)).OrderByDescending(c => c.Number).ToListAsync(ct);
        if (rows.Count == 0)
            return Error.NotFound("Nenhum dos contratos escolhidos foi encontrado.");

        var versionIds = rows.SelectMany(c => c.DocumentVersionIds).Distinct().ToList();
        var templates = await db.TemplateVersions.Where(v => versionIds.Contains(v.Id))
            .Join(db.Templates, v => v.TemplateId, t => t.Id, (v, t) => new { v.Id, t.Name })
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var userIds = rows.Select(c => c.CreatedBy).Distinct().ToList();
        var users = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name, ct);
        var fields = await labels.FieldsAsync(ct);
        var departments = await db.Departments.AsNoTracking().ToDictionaryAsync(d => d.Id, d => d.Name, ct);

        string?[] header =
        [
            "Número", "Título", "Status", "Templates", "Criado por", "Criado em", "Enviado em", "Concluído em",
            "Prazo para assinar", "Assinaturas", "Signatários", "Referência externa", "Departamento", "Etiquetas",
            .. fields.Select(f => f.Label),
        ];
        var lines = new List<IReadOnlyList<string?>> { header };
        foreach (var c in rows)
        {
            var status = StatusLabel(c.Status);
            if (c.Status == ContractStatus.Draft && c.ApprovalStageName is { } stage)
                status += $" ({stage})";
            lines.Add(
            [
                c.Number.ToString("0000", CultureInfo.InvariantCulture),
                c.Title,
                status,
                c.UploadedPdf is { } file ? $"{ContractService.UploadedPdfLabel}: {file.FileName}" : string.Join(" + ", c.DocumentVersionIds.Select(v => templates.GetValueOrDefault(v) ?? "—")),
                users.GetValueOrDefault(c.CreatedBy),
                Date(c.CreatedAt),
                Date(c.SentAt),
                Date(c.CompletedAt),
                c.ExpiresAt is { } exp ? exp.ToOffset(Brt).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : null,
                c.Signers.Count == 0 ? null : $"{c.Signers.Count(s => s.Status == SignerStatus.Signed)}/{c.Signers.Count}",
                string.Join(" | ", c.SignersInSendOrder().Select(s => $"{s.Name} <{s.Email ?? s.Phone}> — {SignerLabel(s.Status)}")),
                c.ExternalReference,
                c.DepartmentId is { } d ? departments.GetValueOrDefault(d) : "Toda a empresa",
                string.Join(", ", c.Tags),
                .. fields.Select(f => c.CustomFields.TryGetValue(f.Key, out var v) ? FieldCell(f, v) : null),
            ]);
        }
        var stamp = DateTimeOffset.UtcNow.ToOffset(Brt).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new FileResult(new MemoryStream(Encoding.UTF8.GetBytes(Csv(lines))), $"contratos-{stamp}.csv");
    }

    /// <summary>CSV para abrir direto no Excel em português: BOM, ";" e CRLF, como o envio em lote lê.</summary>
    internal static string Csv(IEnumerable<IReadOnlyList<string?>> rows)
    {
        var sb = new StringBuilder("﻿");
        foreach (var row in rows)
            sb.Append(string.Join(';', row.Select(Cell))).Append("\r\n");
        return sb.ToString();

        static string Cell(string? value)
        {
            var s = value ?? "";
            // Fórmula vinda de dado do usuário (=, +, -, @) não pode rodar no Excel de quem abre.
            if (s.Length > 0 && "=+-@\t\r".Contains(s[0]))
                s = "'" + s;
            return s.IndexOfAny([';', '"', '\r', '\n']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
        }
    }

    // ---------- PDFs ----------

    public async Task<Result<FileResult>> DownloadZipAsync(BulkSelectionRequest req, CancellationToken ct)
    {
        if (Ids(req.Ids) is not { } ids)
            return TooMany();
        var rows = await db.Contracts.AsNoTracking().Where(c => ids.Contains(c.Id)).OrderByDescending(c => c.Number)
            .Select(c => new { c.Number, c.Title, c.DocumentKey, c.SignedDocumentKey })
            .ToListAsync(ct);
        if (rows.Count == 0)
            return Error.NotFound("Nenhum dos contratos escolhidos foi encontrado.");
        if (rows.All(r => r.DocumentKey is null && r.SignedDocumentKey is null))
            return Error.Conflict("Nenhum dos contratos escolhidos tem PDF ainda: ele é gerado no envio.", "no_documents");

        // Num arquivo temporário, e não na memória: são até 200 PDFs. Ele some quando a resposta fecha o stream.
        var file = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            var skipped = new List<string>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var r in rows)
                {
                    var signed = r.SignedDocumentKey is not null;
                    var key = r.SignedDocumentKey ?? r.DocumentKey;
                    await using var pdf = key is null ? null : await storage.OpenReadAsync(key, ct);
                    if (pdf is null)
                    {
                        skipped.Add($"Nº {r.Number:0000} – {r.Title}: {(key is null ? "rascunho, o PDF é gerado no envio" : "arquivo não encontrado")}");
                        continue;
                    }
                    var name = UniqueName(names, $"{r.Number:0000} - {SafeFileName(r.Title)}{(signed ? " (assinado)" : "")}.pdf");
                    await using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                    await pdf.CopyToAsync(entry, ct);
                }
                if (skipped.Count > 0)
                {
                    await using var readme = zip.CreateEntry("LEIA-ME.txt").Open();
                    var text = "Estes contratos ficaram de fora:\r\n\r\n" + string.Join("\r\n", skipped) + "\r\n";
                    await readme.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
                }
            }
            file.Position = 0;
            var stamp = DateTimeOffset.UtcNow.ToOffset(Brt).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            return new FileResult(file, $"contratos-{stamp}.zip");
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    internal static string SafeFileName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var clean = new string(title.Select(ch => invalid.Contains(ch) || char.IsControl(ch) ? ' ' : ch).ToArray());
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (clean.Length > 80)
            clean = clean[..80].TrimEnd('.', ' ');
        return clean.Length == 0 ? "contrato" : clean;
    }

    private static string UniqueName(HashSet<string> used, string name)
    {
        var candidate = name;
        for (var i = 2; !used.Add(candidate); i++)
            candidate = $"{Path.GetFileNameWithoutExtension(name)} ({i}).pdf";
        return candidate;
    }

    // ---------- Apoio ----------

    /// <summary>Ids sem repetição, na ordem recebida; nulo se vier vazio ou passar do limite.</summary>
    private static IReadOnlyList<Guid>? Ids(List<Guid>? ids)
    {
        var list = (ids ?? []).Distinct().ToList();
        return list.Count is 0 or > BulkContractActions.MaxContracts ? null : list;
    }

    private static Error TooMany() => Error.Validation("ids",
        $"Escolha de 1 a {BulkContractActions.MaxContracts} contratos por vez.");

    private static BulkActionItem Failed(Guid id, string? code, string message) => new(id, null, null, false, code, message);

    /// <summary>Valor do campo como a pessoa lê: data dd/MM/aaaa e número com vírgula.</summary>
    private static string FieldCell(ContractField field, string value) => field.Type switch
    {
        ContractFieldType.Date when DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
        ContractFieldType.Number when decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)
            => n.ToString("0.##", CultureInfo.GetCultureInfo("pt-BR")),
        _ => value,
    };

    private static string? Date(DateTimeOffset? at) =>
        at?.ToOffset(Brt).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    internal static string StatusLabel(ContractStatus status) => status switch
    {
        ContractStatus.Draft => "Rascunho",
        ContractStatus.Sent => "Enviado",
        ContractStatus.PartiallySigned => "Parcialmente assinado",
        ContractStatus.Completed => "Concluído",
        ContractStatus.Declined => "Recusado",
        ContractStatus.Expired => "Expirado",
        ContractStatus.Cancelled => "Cancelado",
        _ => status.ToString(),
    };

    private static string SignerLabel(SignerStatus status) => status switch
    {
        SignerStatus.Pending => "pendente",
        SignerStatus.Viewed => "visualizou",
        SignerStatus.Signed => "assinou",
        SignerStatus.Declined => "recusou",
        SignerStatus.DeliveryFailed => "falha na entrega",
        _ => status.ToString(),
    };
}

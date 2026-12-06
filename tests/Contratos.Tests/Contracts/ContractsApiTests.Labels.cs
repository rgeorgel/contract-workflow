using System.Net;
using System.Text;
using System.Text.Json;
using Contratos.Tests.Infrastructure;

namespace Contratos.Tests.Contracts;

/// <summary>
/// Etiquetas e campos personalizados: valem em qualquer status, organizam a lista (filtros e busca) e o Admin cuida
/// do cadastro dos campos e das etiquetas da organização.
/// </summary>
public sealed partial class ContractsApiTests
{
    private static async Task<JsonElement> CreateFieldAsync(TestAccount admin, string label, string type, params string[] options)
    {
        var res = await admin.Client.PostAsync("/api/v1/contract-fields", new { label, type, options });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return await res.JsonAsync();
    }

    private static Task<HttpResponseMessage> LabelsAsync(TestAccount account, Guid id, object body) =>
        account.Client.PutAsync($"/api/v1/contracts/{id}/labels", body);

    private static async Task<List<Guid>> ListIdsAsync(TestAccount account, string query) =>
        (await (await account.Client.GetAsync($"/api/v1/contracts?{query}")).JsonAsync())
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();

    private static List<string> Tags(JsonElement contract) =>
        contract.GetProperty("tags").EnumerateArray().Select(t => t.GetString()!).ToList();

    [Fact]
    public async Task Labels_are_cleaned_reuse_the_existing_spelling_and_work_after_sending()
    {
        var (admin, draft, open, done) = await MixedAsync();
        var area = (await CreateFieldAsync(admin, "Centro de custo", "Choice", "Vendas", "Jurídico")).GetProperty("key").GetString();
        Assert.Equal("centro_de_custo", area);
        var due = (await CreateFieldAsync(admin, "Vencimento interno", "Date")).GetProperty("key").GetString();

        // Etiquetas limpas, sem repetir; o valor da lista volta com a grafia cadastrada e a data no formato ISO.
        var res = await LabelsAsync(admin, draft, new
        {
            tags = new[] { "  Cliente   Aurora ", "urgente", "URGENTE", "" },
            customFields = new Dictionary<string, string?> { [area!] = "juridico", [due!] = "31/01/2027" },
        });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var labelled = await res.JsonAsync();
        Assert.Equal(["Cliente Aurora", "urgente"], Tags(labelled));
        Assert.Equal("Jurídico", labelled.GetProperty("customFields").GetProperty(area!).GetString());
        Assert.Equal("2027-01-31", labelled.GetProperty("customFields").GetProperty(due!).GetString());
        Assert.True(labelled.GetProperty("permissions").GetProperty("canEditLabels").GetBoolean());

        // Outro contrato: "Urgente" vira a grafia que já existe. Esperando assinatura e concluído também aceitam.
        Assert.Equal(HttpStatusCode.OK, (await LabelsAsync(admin, open, new { tags = new[] { "Urgente" } })).StatusCode);
        var doneRes = await LabelsAsync(admin, done, new { customFields = new Dictionary<string, string?> { [area!] = "Vendas" } });
        Assert.Equal(HttpStatusCode.OK, doneRes.StatusCode);
        Assert.Equal(["urgente"], Tags(await GetAsync(admin, open)));
        Assert.Empty(Tags(await doneRes.JsonAsync())); // sem "tags" no corpo, as etiquetas ficam como estão

        // Só a chave enviada muda; vazio apaga.
        var cleared = await (await LabelsAsync(admin, draft, new { customFields = new Dictionary<string, string?> { [due!] = "" } })).JsonAsync();
        Assert.False(cleared.GetProperty("customFields").TryGetProperty(due!, out _));
        Assert.Equal("Jurídico", cleared.GetProperty("customFields").GetProperty(area!).GetString());

        // A linha do tempo registra o que mudou.
        var events = (await (await admin.Client.GetAsync($"/api/v1/contracts/{draft}/events")).JsonAsync()).EnumerateArray()
            .Where(e => e.GetProperty("type").GetString() == "LabelsChanged").ToList();
        Assert.Equal(2, events.Count);
        var first = events.Last().GetProperty("payload");
        Assert.Equal("Cliente Aurora, urgente", first.GetProperty("added").GetString());
        Assert.Equal("Centro de custo, Vencimento interno", first.GetProperty("fields").GetString());

        // Erros por campo: opção fora da lista, campo que não existe, etiqueta longa demais.
        var invalid = await LabelsAsync(admin, draft, new
        {
            tags = new[] { new string('x', 41) },
            customFields = new Dictionary<string, string?> { [area!] = "Marketing", ["nao_existe"] = "x" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await invalid.JsonAsync()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("tags", out _));
        Assert.Contains("Vendas", errors.GetProperty($"customFields.{area}")[0].GetString());
        Assert.True(errors.TryGetProperty("customFields.nao_existe", out _));
    }

    [Fact]
    public async Task List_filters_by_tag_and_custom_field_and_search_finds_them()
    {
        var (admin, draft, open, done) = await MixedAsync();
        var area = (await CreateFieldAsync(admin, "Filial", "Choice", "Centro", "Zona Sul")).GetProperty("key").GetString();
        var owner = (await CreateFieldAsync(admin, "Responsável comercial", "Text")).GetProperty("key").GetString();
        await LabelsAsync(admin, draft, new { tags = new[] { "renovação", "VIP" }, customFields = new Dictionary<string, string?> { [area!] = "Centro", [owner!] = "Ana Lúcia" } });
        await LabelsAsync(admin, open, new { tags = new[] { "VIP" }, customFields = new Dictionary<string, string?> { [area!] = "Zona Sul" } });
        await LabelsAsync(admin, done, new { tags = new[] { "renovacao" } }); // mesma etiqueta, sem acento

        Assert.Equal(new[] { draft, open }.Order(), (await ListIdsAsync(admin, "tag=vip")).Order());
        Assert.Equal(2, (await ListIdsAsync(admin, "tag=Renovação")).Count);
        Assert.Equal([draft], await ListIdsAsync(admin, "tag=VIP&tag=renovação"));
        Assert.Equal([open], await ListIdsAsync(admin, $"field={area}:zona%20sul"));
        Assert.Equal([draft], await ListIdsAsync(admin, $"field={owner}:lucia")); // texto: trecho, sem acento
        Assert.Empty(await ListIdsAsync(admin, "field=nao_existe:x"));
        Assert.Empty(await ListIdsAsync(admin, "tag=inexistente"));

        // A busca do topo também acha pela etiqueta e pelo valor do campo.
        Assert.Contains(draft, await ListIdsAsync(admin, "q=Lucia"));
        Assert.Contains(open, await ListIdsAsync(admin, "q=vip"));

        // A lista traz as etiquetas de cada contrato; o "selecionar todos" respeita o filtro.
        var item = (await (await admin.Client.GetAsync("/api/v1/contracts?tag=VIP&tag=renovação")).JsonAsync()).GetProperty("items")[0];
        Assert.Equal(["renovação", "VIP"], Tags(item));
        var ids = await (await admin.Client.GetAsync("/api/v1/contracts/ids?tag=VIP")).JsonAsync();
        Assert.Equal(2, ids.GetProperty("total").GetInt32());

        // Etiquetas em uso, com a contagem.
        var tags = (await (await admin.Client.GetAsync("/api/v1/contract-tags")).JsonAsync()).EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("contractCount").GetInt32());
        Assert.Equal(2, tags["VIP"]);
        Assert.Equal(2, tags["renovação"]);
    }

    [Fact]
    public async Task Bulk_tag_and_untag_and_the_spreadsheet_has_the_labels()
    {
        var (admin, draft, open, done) = await MixedAsync();
        var area = (await CreateFieldAsync(admin, "Data de renovação", "Date")).GetProperty("key").GetString();
        await LabelsAsync(admin, done, new { customFields = new Dictionary<string, string?> { [area!] = "2027-03-01" } });

        var tagged = await admin.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action = "tag", ids = new[] { draft, open, done }, tag = " Auditoria 2026 " });
        Assert.Equal(HttpStatusCode.OK, tagged.StatusCode);
        Assert.Equal(3, (await tagged.JsonAsync()).GetProperty("succeeded").GetInt32());
        Assert.Equal(3, (await ListIdsAsync(admin, "tag=auditoria%202026")).Count);

        // Sem a etiqueta: erro, nada muda.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action = "tag", ids = new[] { open } })).StatusCode);
        var untag = await admin.Client.PostAsync("/api/v1/contracts/bulk-actions", new { action = "untag", ids = new[] { open }, tag = "AUDITORIA 2026" });
        Assert.Equal(1, (await untag.JsonAsync()).GetProperty("succeeded").GetInt32());
        Assert.Equal(2, (await ListIdsAsync(admin, "tag=Auditoria%202026")).Count);

        var csv = await admin.Client.PostAsync("/api/v1/contracts/export", new { ids = new[] { done } });
        var text = Encoding.UTF8.GetString(await csv.Content.ReadAsByteArrayAsync());
        Assert.Contains("Etiquetas;Data de renovação", text);
        Assert.Contains("Auditoria 2026;01/03/2027", text);
    }

    [Fact]
    public async Task Admin_manages_fields_and_tags_for_the_whole_organization()
    {
        var (admin, draft, open, _) = await MixedAsync();
        var editor = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");

        // Só o Admin cadastra; todos leem. Leitor não preenche.
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.PostAsync("/api/v1/contract-fields", new { label = "Filial", type = "Text" })).StatusCode);
        var field = await CreateFieldAsync(admin, "Filial", "Choice", "Centro", "Norte");
        var fieldId = field.GetProperty("id").GetGuid();
        var key = field.GetProperty("key").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await reader.Client.GetAsync("/api/v1/contract-fields")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await LabelsAsync(reader, draft, new { tags = new[] { "x" } })).StatusCode);
        Assert.False((await GetAsync(reader, draft)).GetProperty("permissions").GetProperty("canEditLabels").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await LabelsAsync(editor, draft, new { tags = new[] { "Norte" }, customFields = new Dictionary<string, string?> { [key] = "Norte" } })).StatusCode);

        // Nome repetido (sem acento e maiúsculas), tipo que não muda, opções repetidas.
        var dup = await admin.Client.PostAsync("/api/v1/contract-fields", new { label = "FILIAL", type = "Text" });
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);
        var change = await admin.Client.PutAsync($"/api/v1/contract-fields/{fieldId}", new { label = "Unidade", type = "Text" });
        Assert.Equal(HttpStatusCode.BadRequest, change.StatusCode);
        var repeated = await admin.Client.PutAsync($"/api/v1/contract-fields/{fieldId}", new { label = "Unidade", options = new[] { "Norte", "norte" } });
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);

        // Renomear mantém a chave; a opção que saiu continua no contrato e não trava quem mexe em outra coisa.
        var renamed = await admin.Client.PutAsync($"/api/v1/contract-fields/{fieldId}", new { label = "Unidade", options = new[] { "Centro", "Sul" } });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var renamedJson = await renamed.JsonAsync();
        Assert.Equal(key, renamedJson.GetProperty("key").GetString());
        Assert.Equal(1, renamedJson.GetProperty("contractCount").GetInt32());
        var kept = await LabelsAsync(admin, draft, new { tags = new[] { "Norte", "Prioridade" }, customFields = new Dictionary<string, string?> { [key] = "Norte" } });
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);

        // Ordem dos campos.
        var second = await CreateFieldAsync(admin, "Projeto", "Text");
        var order = await admin.Client.PutAsync("/api/v1/contract-fields/order", new { ids = new[] { second.GetProperty("id").GetGuid(), fieldId } });
        Assert.Equal(HttpStatusCode.OK, order.StatusCode);
        Assert.Equal("Projeto", (await order.JsonAsync())[0].GetProperty("label").GetString());

        // Etiquetas: renomear para uma que já existe junta as duas; excluir tira de todos.
        await LabelsAsync(admin, open, new { tags = new[] { "prioridade alta" } });
        var merge = await admin.Client.PostAsync("/api/v1/contract-tags/rename", new { name = "prioridade alta", newName = "PRIORIDADE" });
        Assert.Equal(HttpStatusCode.OK, merge.StatusCode);
        Assert.Equal("Prioridade", (await merge.JsonAsync()).GetProperty("name").GetString());
        Assert.Equal(2, (await ListIdsAsync(admin, "tag=Prioridade")).Count);
        Assert.Equal(["Norte", "Prioridade"], Tags(await GetAsync(admin, draft)));
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.Client.PostAsync("/api/v1/contract-tags/delete", new { name = "Norte" })).StatusCode);
        var deleted = await admin.Client.PostAsync("/api/v1/contract-tags/delete", new { name = "norte" });
        Assert.Equal(1, (await deleted.JsonAsync()).GetProperty("contracts").GetInt32());
        Assert.Equal(["Prioridade"], Tags(await GetAsync(admin, draft)));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.PostAsync("/api/v1/contract-tags/delete", new { name = "norte" })).StatusCode);

        // Excluir o campo apaga o valor dos contratos e da busca.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contract-fields/{fieldId}")).StatusCode);
        Assert.False((await GetAsync(admin, draft)).GetProperty("customFields").TryGetProperty(key, out _));
        Assert.DoesNotContain(draft, await ListIdsAsync(admin, "q=Norte"));

        // Outra organização não vê nada disso.
        var other = await TestAccounts.CreateAdminAsync(factory);
        Assert.Equal(0, (await (await other.Client.GetAsync("/api/v1/contract-fields")).JsonAsync()).GetArrayLength());
        Assert.Equal(0, (await (await other.Client.GetAsync("/api/v1/contract-tags")).JsonAsync()).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await LabelsAsync(other, draft, new { tags = new[] { "x" } })).StatusCode);
    }
}

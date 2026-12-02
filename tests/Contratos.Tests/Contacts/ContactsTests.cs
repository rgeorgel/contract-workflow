using System.Net;
using System.Text.Json;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;

namespace Contratos.Tests.Contacts;

[Collection(ApiCollection.Name)]
public sealed class ContactsTests(ApiFactory factory)
{
    private static readonly Dictionary<string, string> ValidValues = new()
    {
        ["contratante.nome"] = "Café Aurora Ltda",
        ["contratante.cpf"] = "529.982.247-25",
        ["valor"] = "1500,50",
    };

    private static async Task<Guid> DraftAsync(TestAccount admin, string title = "Consultoria")
    {
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        var created = await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.JsonAsync()).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> ListAsync(TestAccount account, string query = "") =>
        await (await account.Client.GetAsync($"/api/v1/contacts{query}")).JsonAsync();

    private static async Task<JsonElement> CreateAsync(TestAccount account, object body)
    {
        var res = await account.Client.PostAsync("/api/v1/contacts", body);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return await res.JsonAsync();
    }

    private static string[] Names(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task Create_edit_and_delete_a_contact()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var created = await CreateAsync(admin, new
        {
            name = "Marina Costa", email = "Marina@Cliente.com.br", phone = "(11) 98765-4321", cpf = "529.982.247-25", deliveryMethod = "WhatsApp",
        });
        var id = created.GetProperty("id").GetGuid();
        // Normalizados como no signatário: e-mail em minúsculas, celular internacional, CPF só dígitos.
        Assert.Equal("marina@cliente.com.br", created.GetProperty("email").GetString());
        Assert.Equal("+5511987654321", created.GetProperty("phone").GetString());
        Assert.Equal("52998224725", created.GetProperty("cpf").GetString());
        Assert.Equal(0, created.GetProperty("contractCount").GetInt32());

        var updated = await admin.Client.PutAsync($"/api/v1/contacts/{id}", new { name = "Marina Costa Lima", email = "marina@cliente.com.br", deliveryMethod = "Email" });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("Marina Costa Lima", (await updated.JsonAsync()).GetProperty("name").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contacts/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync($"/api/v1/contacts/{id}")).StatusCode);
    }

    [Fact]
    public async Task Same_rules_as_a_signer_and_one_contact_per_email()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var invalid = await admin.Client.PostAsync("/api/v1/contacts", new { name = "A", deliveryMethod = "WhatsApp", cpf = "111.111.111-11" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await invalid.JsonAsync()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("name", out _));
        Assert.True(errors.TryGetProperty("phone", out _));
        Assert.True(errors.TryGetProperty("cpf", out _));

        await CreateAsync(admin, new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" });
        var duplicate = await admin.Client.PostAsync("/api/v1/contacts", new { name = "Outra Marina", email = "MARINA@cliente.com.br", deliveryMethod = "Email" });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Contains("Marina Costa", (await duplicate.JsonAsync()).GetProperty("errors").GetProperty("email")[0].GetString());
    }

    [Fact]
    public async Task Search_ignores_accents_and_finds_by_phone_or_cpf_digits()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        await CreateAsync(admin, new { name = "João Pereira", email = "joao@cliente.com.br", deliveryMethod = "Email", cpf = "529.982.247-25" });
        await CreateAsync(admin, new { name = "Ana Lima", phone = "+55 21 99876-5432", deliveryMethod = "WhatsApp" });
        await CreateAsync(admin, new { name = "Bruno Joanes", email = "bruno@cliente.com.br", deliveryMethod = "Email" });

        Assert.Equal(["Bruno Joanes", "João Pereira"], Names(await ListAsync(admin, "?q=joa")));
        Assert.Equal(["João Pereira"], Names(await ListAsync(admin, "?q=529.982")));
        Assert.Equal(["Ana Lima"], Names(await ListAsync(admin, "?q=99876")));
        // Autocompletar: quem começa com o termo vem antes.
        Assert.Equal(["João Pereira", "Bruno Joanes"], Names(await ListAsync(admin, "?q=jo&sort=recent")));
    }

    [Fact]
    public async Task Each_organization_sees_only_its_own_contacts()
    {
        var a = await TestAccounts.CreateAdminAsync(factory);
        var b = await TestAccounts.CreateAdminAsync(factory);
        var contact = await CreateAsync(a, new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" });
        var id = contact.GetProperty("id").GetGuid();

        Assert.Equal(0, (await ListAsync(b)).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.GetAsync($"/api/v1/contacts/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.PutAsync($"/api/v1/contacts/{id}", new { name = "Invasora", email = "x@y.com.br" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.Client.DeleteAsync($"/api/v1/contacts/{id}")).StatusCode);
        // O mesmo e-mail pode estar na agenda de outra organização.
        await CreateAsync(b, new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" });

        // Nem como signatário: o contato de outra organização é recusado.
        var contractId = await DraftAsync(b);
        var signer = await b.Client.PostAsync($"/api/v1/contracts/{contractId}/signers",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email", contactId = id });
        Assert.Equal(HttpStatusCode.BadRequest, signer.StatusCode);
        Assert.True((await signer.JsonAsync()).GetProperty("errors").TryGetProperty("contactId", out _));
    }

    [Fact]
    public async Task Reader_can_look_but_not_change_the_contact_book()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        var contact = await CreateAsync(admin, new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" });

        Assert.Equal(1, (await ListAsync(reader)).GetProperty("total").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.PostAsync("/api/v1/contacts", new { name = "Caio Dias", email = "caio@x.com.br" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.DeleteAsync($"/api/v1/contacts/{contact.GetProperty("id").GetGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.PostAsync("/api/v1/contacts/import")).StatusCode);
    }

    [Fact]
    public async Task Saving_a_signer_fills_the_contact_book_and_a_later_contract_reuses_it()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var first = await DraftAsync(admin, "Primeiro");
        var res = await admin.Client.PostAsync($"/api/v1/contracts/{first}/signers",
            new { name = "João Pereira", phone = "11 98765-4321", deliveryMethod = "WhatsApp", cpf = "529.982.247-25", saveContact = true });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var contactId = (await res.JsonAsync()).GetProperty("signers")[0].GetProperty("contactId").GetGuid();

        var contact = await (await admin.Client.GetAsync($"/api/v1/contacts/{contactId}")).JsonAsync();
        Assert.Equal("+5511987654321", contact.GetProperty("phone").GetString());
        Assert.Equal("WhatsApp", contact.GetProperty("deliveryMethod").GetString());
        Assert.Equal(1, contact.GetProperty("contractCount").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, contact.GetProperty("lastUsedAt").ValueKind);

        // Segundo contrato: escolhido na agenda, agora com e-mail. A agenda completa o que faltava e não perde o celular.
        var second = await DraftAsync(admin, "Segundo");
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{second}/signers",
            new { name = "João Pereira", email = "joao@cliente.com.br", deliveryMethod = "Email", contactId, saveContact = true })).StatusCode);
        contact = await (await admin.Client.GetAsync($"/api/v1/contacts/{contactId}")).JsonAsync();
        Assert.Equal("joao@cliente.com.br", contact.GetProperty("email").GetString());
        Assert.Equal("+5511987654321", contact.GetProperty("phone").GetString());
        Assert.Equal("Email", contact.GetProperty("deliveryMethod").GetString());
        Assert.Equal(2, contact.GetProperty("contractCount").GetInt32());
        Assert.Equal(1, (await ListAsync(admin)).GetProperty("total").GetInt32());

        // "Contratos com o João": o filtro da lista traz os dois.
        var contracts = await (await admin.Client.GetAsync($"/api/v1/contracts?contactId={contactId}")).JsonAsync();
        Assert.Equal(["Segundo", "Primeiro"], contracts.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("title").GetString()!).ToArray());
    }

    [Fact]
    public async Task Without_saving_a_known_email_is_still_recognized_and_nothing_new_is_stored()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var contact = await CreateAsync(admin, new { name = "Marina Costa", email = "marina@cliente.com.br", phone = "11 98765-4321", deliveryMethod = "Email" });
        var contractId = await DraftAsync(admin);

        var res = await (await admin.Client.PostAsync($"/api/v1/contracts/{contractId}/signers",
            new { name = "Marina C.", email = "MARINA@cliente.com.br", deliveryMethod = "Email" })).JsonAsync();
        Assert.Equal(contact.GetProperty("id").GetGuid(), res.GetProperty("signers")[0].GetProperty("contactId").GetGuid());
        // Só reconheceu: o nome da agenda não mudou.
        var after = await (await admin.Client.GetAsync($"/api/v1/contacts/{contact.GetProperty("id").GetGuid()}")).JsonAsync();
        Assert.Equal("Marina Costa", after.GetProperty("name").GetString());

        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync($"/api/v1/contracts/{contractId}/signers",
            new { name = "Caio Dias", email = "caio@cliente.com.br", deliveryMethod = "Email" })).StatusCode);
        Assert.Equal(1, (await ListAsync(admin)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Picked_contact_keeps_its_email_when_the_new_one_belongs_to_someone_else()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var marina = await CreateAsync(admin, new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email" });
        await CreateAsync(admin, new { name = "Caio Dias", email = "caio@cliente.com.br", deliveryMethod = "Email" });
        var contractId = await DraftAsync(admin);

        var res = await admin.Client.PostAsync($"/api/v1/contracts/{contractId}/signers", new
        {
            name = "Marina Costa", email = "caio@cliente.com.br", phone = "11 98765-4321", deliveryMethod = "Email",
            contactId = marina.GetProperty("id").GetGuid(), saveContact = true,
        });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var after = await (await admin.Client.GetAsync($"/api/v1/contacts/{marina.GetProperty("id").GetGuid()}")).JsonAsync();
        Assert.Equal("marina@cliente.com.br", after.GetProperty("email").GetString());
        Assert.Equal("+5511987654321", after.GetProperty("phone").GetString());
    }

    [Fact]
    public async Task Deleting_a_contact_leaves_the_contracts_untouched()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var contractId = await DraftAsync(admin);
        var signer = await (await admin.Client.PostAsync($"/api/v1/contracts/{contractId}/signers",
            new { name = "Marina Costa", email = "marina@cliente.com.br", deliveryMethod = "Email", saveContact = true })).JsonAsync();
        var contactId = signer.GetProperty("signers")[0].GetProperty("contactId").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync($"/api/v1/contacts/{contactId}")).StatusCode);
        var contract = await (await admin.Client.GetAsync($"/api/v1/contracts/{contractId}")).JsonAsync();
        var kept = contract.GetProperty("signers")[0];
        Assert.Equal("Marina Costa", kept.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, kept.GetProperty("contactId").ValueKind);
    }

    [Fact]
    public async Task Import_builds_the_contact_book_from_past_signers_once_per_person()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        object Row(string title, params object[] signers) => new { title, variableValues = ValidValues, signers };
        object[] rows =
        [
            Row("Antigo", new { name = "Ana Lima", email = "ana@cliente.com.br", deliveryMethod = "Email" },
                new { name = "Duda Melo", phone = "11 98765-4321", deliveryMethod = "WhatsApp" }),
            Row("Novo", new { name = "Ana Lima Souza", email = "ANA@cliente.com.br", phone = "21 99876-5432", deliveryMethod = "Email" },
                new { name = "Duda Melo", phone = "11 98765-4321", deliveryMethod = "WhatsApp" },
                new { name = "Caio Dias", email = "caio@cliente.com.br", deliveryMethod = "Email" }),
        ];
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PostAsync("/api/v1/contracts/bulk", new { templateId, rows, dryRun = false })).StatusCode);

        var import = await (await admin.Client.PostAsync("/api/v1/contacts/import")).JsonAsync();
        Assert.Equal(3, import.GetProperty("created").GetInt32());
        Assert.Equal(5, import.GetProperty("linked").GetInt32());

        var book = (await ListAsync(admin)).GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("name").GetString()!);
        Assert.Equal(["Ana Lima Souza", "Caio Dias", "Duda Melo"], book.Keys.Order().ToArray());
        // Dados do contrato mais recente.
        Assert.Equal("+5521998765432", book["Ana Lima Souza"].GetProperty("phone").GetString());
        Assert.Equal(2, book["Ana Lima Souza"].GetProperty("contractCount").GetInt32());
        Assert.Equal(2, book["Duda Melo"].GetProperty("contractCount").GetInt32());

        // De novo: nada a importar.
        var again = await (await admin.Client.PostAsync("/api/v1/contacts/import")).JsonAsync();
        Assert.Equal(0, again.GetProperty("created").GetInt32());
        Assert.Equal(0, again.GetProperty("linked").GetInt32());
    }

    [Fact]
    public async Task Bulk_recognizes_people_already_in_the_contact_book()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var contact = await CreateAsync(admin, new { name = "Ana Lima", email = "ana@cliente.com.br", deliveryMethod = "Email" });
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).GetProperty("id").GetGuid();
        object[] rows =
        [
            new { title = "Lote", variableValues = ValidValues, signers = new object[]
            {
                new { name = "Ana Lima", email = "Ana@Cliente.com.br", deliveryMethod = "Email" },
                new { name = "Caio Dias", email = "caio@cliente.com.br", deliveryMethod = "Email" },
            } },
        ];
        var res = await (await admin.Client.PostAsync("/api/v1/contracts/bulk", new { templateId, rows, dryRun = false })).JsonAsync();
        var contractId = res.GetProperty("rows")[0].GetProperty("contractId").GetGuid();

        var signers = (await (await admin.Client.GetAsync($"/api/v1/contracts/{contractId}")).JsonAsync()).GetProperty("signers");
        Assert.Equal(contact.GetProperty("id").GetGuid(), signers[0].GetProperty("contactId").GetGuid());
        Assert.Equal(JsonValueKind.Null, signers[1].GetProperty("contactId").ValueKind);
        Assert.Equal(1, (await ListAsync(admin)).GetProperty("total").GetInt32());
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Contratos.Sdk;
using Contratos.Tests.Infrastructure;
using Contratos.Tests.Templates;
using Microsoft.AspNetCore.Mvc.Testing;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Contratos.Tests.Contracts;

/// <summary>Arquivos e chamadas dos testes de PDF pronto.</summary>
internal static class PdfUploads
{
    /// <summary>PDF de verdade, com o texto em cada página (textos diferentes dão arquivos diferentes).</summary>
    public static byte[] Pdf(string text = "Contrato de fornecimento", int pages = 1)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var i = 0; i < pages; i++)
            builder.AddPage(PageSize.A4).AddText($"{text} {i + 1}", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
        return builder.Build();
    }

    /// <summary>PDF com senha: o dicionário /Encrypt existe e a senha vazia não abre.</summary>
    public static byte[] Encrypted()
    {
        var body = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        void Add(string obj) { offsets.Add(body.Length); body.Append($"{offsets.Count} 0 obj\n{obj}\nendobj\n"); }
        Add("<< /Type /Catalog /Pages 2 0 R >>");
        Add("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] >>");
        Add($"<< /Filter /Standard /V 1 /R 2 /P -4 /O <{new string('A', 64)}> /U <{new string('B', 64)}> >>");
        var xref = body.Length;
        body.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            body.Append($"{offset:D10} 00000 n \n");
        body.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R /Encrypt 4 0 R /ID [<00112233445566778899AABBCCDDEEFF> <00112233445566778899AABBCCDDEEFF>] >>\nstartxref\n{xref}\n%%EOF");
        return Encoding.ASCII.GetBytes(body.ToString());
    }

    public static MultipartFormDataContent Form(byte[] file, string name = "contrato.pdf", params (string Key, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        foreach (var (key, value) in fields)
            form.Add(new StringContent(value), key);
        form.Add(new ByteArrayContent(file) { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } }, "file", name);
        return form;
    }

    public static async Task<HttpResponseMessage> SendFormAsync(this ApiClient client, HttpMethod method, string path, HttpContent content)
    {
        var csrf = await (await client.GetAsync(ApiClient.AppCsrfPath)).JsonAsync();
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("X-CSRF-TOKEN", csrf.GetProperty("token").GetString());
        return await client.Http.SendAsync(request);
    }

    public static async Task<JsonElement> UploadAsync(this TestAccount who, byte[]? file = null, string name = "contrato.pdf", params (string, string)[] fields)
    {
        var res = await who.Client.SendFormAsync(HttpMethod.Post, "/api/v1/contracts/pdf", Form(file ?? Pdf(), name, fields));
        Assert.True(res.StatusCode == HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await res.JsonAsync();
    }

    public static Guid Id(this JsonElement contract) => contract.GetProperty("id").GetGuid();

    public static async Task<Guid> AddSignerAsync(this TestAccount who, Guid contractId, string name = "Marina Costa", string? action = null)
    {
        var email = $"s{Guid.NewGuid():N}@cliente.com.br";
        var res = await who.Client.PostAsync($"/api/v1/contracts/{contractId}/signers", new { name, email, deliveryMethod = "Email", action = action ?? "Sign" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.JsonAsync()).GetProperty("signers").EnumerateArray().Single(s => s.GetProperty("email").GetString() == email).Id();
    }

    public static Task<HttpResponseMessage> SendContractAsync(this TestAccount who, Guid id) =>
        who.Client.SendAsync(HttpMethod.Post, $"/api/v1/contracts/{id}/send", null);

    public static async Task<string?> CodeAsync(this HttpResponseMessage res) => (await res.JsonAsync()).GetProperty("code").GetString();
}

/// <summary>Contrato com um PDF pronto no lugar do template: envio do arquivo, troca, lugares de assinatura e API pública.</summary>
[Collection(ApiCollection.Name)]
public sealed class UploadedPdfTests(ApiFactory factory)
{
    private List<string> FilesOf(Guid contractId) => factory.Files.Keys.Where(k => k.Contains(contractId.ToString(), StringComparison.Ordinal)).ToList();

    private static async Task<JsonElement> DetailAsync(TestAccount who, Guid id) =>
        await (await who.Client.GetAsync($"/api/v1/contracts/{id}")).JsonAsync();

    // ---------- Tela ----------

    [Fact]
    public async Task A_ready_pdf_goes_out_exactly_as_it_came()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var file = PdfUploads.Pdf(pages: 3);
        var draft = await admin.UploadAsync(file, "Contrato_do_fornecedor.pdf");
        var id = draft.Id();

        Assert.Equal("Contrato do fornecedor", draft.GetProperty("title").GetString());
        Assert.Equal("Upload", draft.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, draft.GetProperty("template").ValueKind);
        var info = draft.GetProperty("pdf");
        Assert.Equal(("Contrato_do_fornecedor.pdf", 3, false), (info.GetProperty("fileName").GetString(), info.GetProperty("pages").GetInt32(), info.GetProperty("hasDigitalSignature").GetBoolean()));

        var download = await admin.Client.GetAsync($"/api/v1/contracts/{id}/pdf");
        Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(file, await download.Content.ReadAsByteArrayAsync());
        // Não há documento para montar, nem template para trocar.
        Assert.Equal("uploaded_pdf", await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/preview")).CodeAsync());

        await admin.AddSignerAsync(id);
        var sent = await admin.SendContractAsync(id);
        Assert.True(sent.StatusCode == HttpStatusCode.Accepted, await sent.Content.ReadAsStringAsync());
        await factory.ProcessBackgroundAsync();
        Assert.Equal(file, await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/document")).Content.ReadAsByteArrayAsync());

        // Enviado: o arquivo não troca mais.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.SendFormAsync(HttpMethod.Put, $"/api/v1/contracts/{id}/pdf", PdfUploads.Form(PdfUploads.Pdf("Outro")))).StatusCode);

        var item = (await (await admin.Client.GetAsync("/api/v1/contracts")).JsonAsync()).GetProperty("items").EnumerateArray().Single();
        Assert.Equal(("Upload", "PDF enviado"), (item.GetProperty("source").GetString(), item.GetProperty("templateName").GetString()));
        Assert.Contains("PDF enviado: Contrato_do_fornecedor.pdf", await (await admin.Client.PostAsync("/api/v1/contracts/export", new { ids = new[] { id } })).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.GetAsync("/api/v1/dashboard/summary")).StatusCode);
    }

    [Fact]
    public async Task Files_that_cannot_be_signed_are_refused_and_leave_nothing_behind()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        async Task RefusedAsync(byte[] file, string message)
        {
            var res = await admin.Client.SendFormAsync(HttpMethod.Post, "/api/v1/contracts/pdf", PdfUploads.Form(file));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains(message, (await res.JsonAsync()).GetProperty("errors").GetProperty("file")[0].GetString());
        }
        await RefusedAsync("PK, isto é um Word"u8.ToArray(), "não é um PDF");
        await RefusedAsync("%PDF-1.7 e mais nada"u8.ToArray(), "Não foi possível ler");
        await RefusedAsync(PdfUploads.Encrypted(), "tem senha");

        var big = await admin.Client.SendFormAsync(HttpMethod.Post, "/api/v1/contracts/pdf", PdfUploads.Form(new byte[20 * 1024 * 1024 + 1]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await admin.Client.PostAsync("/api/v1/contracts/pdf", new { title = "Sem arquivo" })).StatusCode);
        var noCsrf = await admin.Client.Http.PostAsync("/api/v1/contracts/pdf", PdfUploads.Form(PdfUploads.Pdf()));
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);

        var orgId = (await (await admin.Client.GetAsync("/api/v1/auth/me")).JsonAsync()).GetProperty("organization").GetProperty("id").GetGuid();
        Assert.DoesNotContain(factory.Files.Keys, k => k.Contains(orgId.ToString(), StringComparison.Ordinal));
        Assert.Equal(0, (await (await admin.Client.GetAsync("/api/v1/contracts")).JsonAsync()).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task A_pdf_that_is_already_signed_is_accepted_with_a_warning()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var signed = PdfUploads.Pdf().Concat("\n% /ByteRange [0 10 20 30]\n"u8.ToArray()).ToArray();
        Assert.True((await admin.UploadAsync(signed)).GetProperty("pdf").GetProperty("hasDigitalSignature").GetBoolean());
    }

    [Fact]
    public async Task Replacing_the_file_keeps_only_the_new_one_and_clears_the_places()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var id = (await admin.UploadAsync()).Id();
        var signer = await admin.AddSignerAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await PlaceAsync(admin, id, new { signerId = signer, page = 1, x = 10, y = 80 })).StatusCode);

        var other = PdfUploads.Pdf("Versão revisada", 2);
        var res = await admin.Client.SendFormAsync(HttpMethod.Put, $"/api/v1/contracts/{id}/pdf", PdfUploads.Form(other, "revisado.pdf"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var pdf = (await res.JsonAsync()).GetProperty("pdf");
        Assert.Equal("revisado.pdf", pdf.GetProperty("fileName").GetString());
        Assert.Empty(pdf.GetProperty("signaturePlaces").EnumerateArray());
        Assert.Single(FilesOf(id));
        Assert.Equal(other, await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/pdf")).Content.ReadAsByteArrayAsync());

        // Um arquivo ruim não tira o bom.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.SendFormAsync(HttpMethod.Put, $"/api/v1/contracts/{id}/pdf", PdfUploads.Form("nada"u8.ToArray()))).StatusCode);
        Assert.Equal(other, await (await admin.Client.GetAsync($"/api/v1/contracts/{id}/pdf")).Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Running_out_of_quota_does_not_lose_the_file()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var slug = (await (await admin.Client.GetAsync("/api/v1/organization/settings")).JsonAsync()).GetProperty("slug").GetString();
        using var platform = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        platform.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PlatformKey);
        async Task PlanAsync(string plan) =>
            Assert.Equal(HttpStatusCode.OK, (await platform.PutAsJsonAsync($"/api/platform/organizations/{slug}/plan", new { plan })).StatusCode);
        await PlanAsync("avulso");

        // Gasta o que a conta nova tiver de crédito, até acabar.
        Guid blocked;
        HttpResponseMessage res;
        var attempts = 0;
        do
        {
            blocked = (await admin.UploadAsync()).Id();
            await admin.AddSignerAsync(blocked);
            res = await admin.SendContractAsync(blocked);
        } while (res.IsSuccessStatusCode && ++attempts < 20);
        Assert.Equal("quota_exceeded", await res.CodeAsync());
        Assert.Single(FilesOf(blocked));

        await PlanAsync("empresa");
        Assert.Equal(HttpStatusCode.Accepted, (await admin.SendContractAsync(blocked)).StatusCode);
    }

    [Fact]
    public async Task Other_organizations_other_departments_and_readers_do_not_reach_the_file()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var sales = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Editor");
        var reader = await TestAccounts.InviteAndAcceptAsync(factory, admin, "Leitor");
        var department = (await (await admin.Client.PostAsync("/api/v1/departments", new { name = "RH" })).JsonAsync()).Id();
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync("/api/v1/departments/visibility", new { enabled = true })).StatusCode);
        var draft = await admin.UploadAsync(fields: ("departmentId", department.ToString()));
        Assert.Equal(department, draft.GetProperty("department").Id());
        var stranger = await TestAccounts.CreateAdminAsync(factory);

        foreach (var who in new[] { sales, reader, stranger })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await who.Client.GetAsync($"/api/v1/contracts/{draft.Id()}/pdf")).StatusCode);
            // Leitor nem chega a procurar: não edita nada.
            Assert.Equal(who == reader ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound, (await PlaceAsync(who, draft.Id())).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.Client.SendFormAsync(HttpMethod.Post, "/api/v1/contracts/pdf", PdfUploads.Form(PdfUploads.Pdf()))).StatusCode);
    }

    [Fact]
    public async Task Deleting_for_good_removes_the_file()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var draft = await admin.UploadAsync();
        Assert.Single(FilesOf(draft.Id()));
        Assert.True((await admin.Client.DeleteAsync($"/api/v1/contracts/{draft.Id()}")).IsSuccessStatusCode);
        Assert.Single(FilesOf(draft.Id())); // na lixeira, dá para restaurar
        var purge = await admin.Client.DeleteAsync($"/api/v1/contracts/trash/{draft.Id()}?confirmNumber={draft.GetProperty("number").GetInt32()}");
        Assert.True(purge.IsSuccessStatusCode, await purge.Content.ReadAsStringAsync());
        Assert.Empty(FilesOf(draft.Id()));
    }

    // ---------- Lugar da assinatura ----------

    private static Task<HttpResponseMessage> PlaceAsync(TestAccount who, Guid id, params object[] places) =>
        who.Client.PutAsync($"/api/v1/contracts/{id}/signature-places", new { places, initialsOnEveryPage = true });

    [Fact]
    public async Task Places_must_belong_to_a_signer_and_fit_the_document()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var id = (await admin.UploadAsync(PdfUploads.Pdf(pages: 2))).Id();
        var marina = await admin.AddSignerAsync(id);
        var joao = await admin.AddSignerAsync(id, "João Lima");

        foreach (var bad in new object[]
        {
            new { signerId = Guid.NewGuid(), page = 1, x = 10, y = 10 },
            new { signerId = marina, page = 3, x = 10, y = 10 },
            new { signerId = marina, page = 0, x = 10, y = 10 },
            new { signerId = marina, page = 1, x = 100.5, y = 10 },
            new { signerId = marina, page = 1, x = 10, y = -1 },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await PlaceAsync(admin, id, bad)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await PlaceAsync(admin, id, new { signerId = marina, page = 2, x = 10.123, y = 80 }, new { signerId = joao, page = 2, x = 55, y = 80 })).StatusCode);
        var pdf = (await DetailAsync(admin, id)).GetProperty("pdf");
        Assert.True(pdf.GetProperty("initialsOnEveryPage").GetBoolean());
        Assert.Equal(10.12, pdf.GetProperty("signaturePlaces")[0].GetProperty("x").GetDouble());

        // Quem sai do contrato leva o lugar junto.
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.DeleteAsync($"/api/v1/contracts/{id}/signers/{marina}")).StatusCode);
        var left = Assert.Single((await DetailAsync(admin, id)).GetProperty("pdf").GetProperty("signaturePlaces").EnumerateArray());
        Assert.Equal(joao, left.GetProperty("signerId").GetGuid());

        // Contrato de template não tem lugar para marcar: ele vem do próprio template.
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).Id();
        var fromTemplate = (await (await admin.Client.PostAsync("/api/v1/contracts", new { templateId, title = "Do template" })).JsonAsync()).Id();
        Assert.Equal("not_uploaded_pdf", await (await PlaceAsync(admin, fromTemplate)).CodeAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Client.GetAsync($"/api/v1/contracts/{fromTemplate}/pdf")).StatusCode);
    }

    // ---------- API pública ----------

    private async Task<(TestAccount Admin, HttpClient Api, string Token)> ApiAsync()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var token = (await (await admin.Client.PostAsync("/api/v1/integrations/keys", new { name = "CRM", test = true })).JsonAsync()).GetProperty("token").GetString()!;
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (admin, http, token);
    }

    private const string Contracts = "/api/public/v1/contracts";
    private const string Signers = """[{"name":"Marina Costa","email":"marina@cliente.com.br"}]""";

    private static async Task<HttpResponseMessage> PostAsync(HttpClient api, byte[] file, string data, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Contracts) { Content = PdfUploads.Form(file, "pedido.pdf", ("data", data)) };
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        return await api.SendAsync(request);
    }

    [Fact]
    public async Task Public_api_creates_and_sends_a_ready_pdf()
    {
        var (admin, api, _) = await ApiAsync();
        var url = $"https://crm.test/hooks/{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Created, (await api.PostAsJsonAsync("/api/public/v1/webhooks", new { url, events = new[] { "contract.sent" } })).StatusCode);

        var file = PdfUploads.Pdf();
        var res = await PostAsync(api, file, $$"""{"signers":{{Signers}},"externalReference":"p-1","send":true}""");
        Assert.True(res.StatusCode == HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var contract = await res.JsonAsync();
        Assert.Equal(("pedido", "sent", "upload"), (contract.GetProperty("title").GetString(), contract.GetProperty("status").GetString(), contract.GetProperty("source").GetString()));
        Assert.Equal(JsonValueKind.Null, contract.GetProperty("template").ValueKind);
        Assert.Empty(contract.GetProperty("documents").EnumerateArray());
        await factory.ProcessBackgroundAsync();
        await factory.ProcessBackgroundAsync();

        Assert.Equal(file, await (await api.GetAsync($"{Contracts}/{contract.Id()}/document")).Content.ReadAsByteArrayAsync());
        var item = (await (await api.GetAsync(Contracts)).JsonAsync()).GetProperty("items")[0];
        Assert.Equal("upload", item.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("templateName").ValueKind);
        var delivery = Assert.Single(factory.Webhooks.To(url));
        var data = JsonDocument.Parse(delivery.Body).RootElement.GetProperty("data").GetProperty("contract");
        Assert.Equal("upload", data.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("template").ValueKind);
    }

    [Fact]
    public async Task Public_api_explains_what_is_wrong_with_an_upload()
    {
        var (admin, api, _) = await ApiAsync();
        var templateId = (await TemplatesApiTests.CreatePublishedAsync(admin)).Id();
        var file = PdfUploads.Pdf();
        async Task ErrorAsync(Task<HttpResponseMessage> call, HttpStatusCode status, string code, string? field = null)
        {
            var res = await call;
            var problem = await res.JsonAsync();
            Assert.Equal((status, code), (res.StatusCode, problem.GetProperty("code").GetString()));
            if (field is not null)
                Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.GetRawText());
        }
        var ok = $$"""{"signers":{{Signers}}}""";
        await ErrorAsync(PostAsync(api, file, ""), HttpStatusCode.BadRequest, "validation", "data");
        await ErrorAsync(PostAsync(api, file, "{ nada"), HttpStatusCode.BadRequest, "invalid_json");
        await ErrorAsync(PostAsync(api, "nada"u8.ToArray(), ok), HttpStatusCode.BadRequest, "validation", "file");
        await ErrorAsync(PostAsync(api, file, $$"""{"templateId":"{{templateId}}","signers":{{Signers}}}"""), HttpStatusCode.BadRequest, "validation", "templateId");
        await ErrorAsync(PostAsync(api, file, $$$"""{"variables":{"valor":"1"},"signers":{{{Signers}}}}"""), HttpStatusCode.BadRequest, "validation", "variables");
        await ErrorAsync(PostAsync(api, new byte[20 * 1024 * 1024 + 1], ok), HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        await ErrorAsync(api.PostAsync(Contracts, new MultipartFormDataContent { { new StringContent(ok), "data" } }), HttpStatusCode.BadRequest, "validation", "file");
        await ErrorAsync(api.PostAsync(Contracts, new StringContent("oi", Encoding.UTF8, "text/plain")), HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
        // Sem arquivo, o limite do JSON continua o de sempre.
        await ErrorAsync(api.PostAsJsonAsync(Contracts, new { title = new string('a', 300 * 1024) }), HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        Assert.Equal(0, (await (await api.GetAsync(Contracts)).JsonAsync()).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Repeating_the_key_replays_only_the_same_file()
    {
        var (_, api, _) = await ApiAsync();
        var (file, key, data) = (PdfUploads.Pdf(), $"k-{Guid.NewGuid():N}", $$"""{"signers":{{Signers}}}""");
        var first = await PostAsync(api, file, data, key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var id = (await first.JsonAsync()).Id();

        var again = await PostAsync(api, file, data, key);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("true", again.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(id, (await again.JsonAsync()).Id());
        Assert.Single(FilesOf(id));

        var other = await PostAsync(api, PdfUploads.Pdf("Outro contrato"), data, key);
        Assert.Equal((HttpStatusCode.Conflict, "idempotency_key_reused"), (other.StatusCode, await other.CodeAsync()));
    }

    [Fact]
    public async Task DotNet_sdk_sends_a_ready_pdf()
    {
        var (_, _, token) = await ApiAsync();
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var sdk = new ContratosClient(token, "https://localhost", http);
        var file = PdfUploads.Pdf();
        var contract = await sdk.CreateContractFromPdfAsync(new { signers = new[] { new { name = "Marina Costa", email = "marina@cliente.com.br" } }, send = true },
            file, "Locação do salão.pdf", idempotencyKey: $"k-{Guid.NewGuid():N}");
        Assert.Equal("Locação do salão", contract.GetProperty("title").GetString());
        Assert.Equal(file, await sdk.GetContractDocumentAsync(contract.Id()));
    }
}

/// <summary>Os lugares marcados na tela chegam à Autentique como posições da assinatura.</summary>
[Collection(AutentiqueCollection.Name)]
public sealed class UploadedPdfPlacementTests(AutentiqueApiFactory factory)
{
    [Fact]
    public async Task Places_and_initials_become_autentique_positions()
    {
        var admin = await TestAccounts.CreateAdminAsync(factory);
        var file = PdfUploads.Pdf(pages: 2);
        var title = $"Fornecimento {Guid.NewGuid():N}";
        var id = (await admin.UploadAsync(file, fields: ("title", title))).Id();
        var marina = await admin.AddSignerAsync(id);
        await admin.AddSignerAsync(id, "Teo Testemunha", "SignAsWitness");
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.PutAsync($"/api/v1/contracts/{id}/signature-places", new
        {
            places = new[] { new { signerId = marina, page = 1, x = 10.0, y = 50.0 }, new { signerId = marina, page = 2, x = 60.5, y = 80.25 } },
            initialsOnEveryPage = true,
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await admin.SendContractAsync(id)).StatusCode);
        await factory.ProcessBackgroundAsync();

        var create = factory.Autentique.Mutations("createDocument").Last(r => r.Variables!["document"]!["name"]!.GetValue<string>().StartsWith(title, StringComparison.Ordinal));
        Assert.Equal(file, create.File);
        var signers = create.Variables!["signers"]!.AsArray();
        Assert.Equal("""[{"x":"10","y":"50","angle":0,"scale":1,"element":"SIGNATURE","z":1},{"x":"60.5","y":"80.25","angle":0,"scale":1,"element":"SIGNATURE","z":2},{"x":"80","y":"92.5","angle":0,"scale":1,"element":"SQUARE_INITIALS","mode":"ALL"}]""",
            signers[0]!["positions"]!.ToJsonString());
        // Testemunha sem lugar marcado e sem rubrica: a Autentique decide.
        Assert.Null(signers[1]!["positions"]);
    }
}

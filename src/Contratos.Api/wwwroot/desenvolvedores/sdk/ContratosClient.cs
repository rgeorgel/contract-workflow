// SDK oficial da API pública do Contratos para .NET 8+.
// Um arquivo, sem pacotes: copie ContratosClient.cs para o seu projeto.
// Documentação: /desenvolvedores/#sdks. Referência das rotas: /desenvolvedores/openapi.json.
//
//   var contratos = new ContratosClient(Environment.GetEnvironmentVariable("CONTRATOS_API_KEY")!, "https://app.exemplo.com.br");
//   var conta = await contratos.GetAccountAsync();
//   Console.WriteLine(conta.GetProperty("organization").GetProperty("name").GetString());
//
// As respostas vêm como JsonElement; para usar as suas classes: resposta.Deserialize<MeuTipo>(ContratosClient.JsonOptions).
// A chave dá acesso a todos os contratos da conta: use o SDK só no servidor.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Contratos.Sdk;

/// <summary>Configuração do cliente.</summary>
public sealed class ContratosClientOptions
{
    /// <summary>Chave criada em Integrações (<c>ctr_…</c> ou, para testes, <c>ctr_test_…</c>).</summary>
    public string ApiKey { get; set; } = "";
    /// <summary>Endereço do Contratos (com ou sem <c>/api/public/v1</c>).</summary>
    public string BaseUrl { get; set; } = "";
    /// <summary>Tempo máximo de cada tentativa.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Novas tentativas em 429, 5xx e falhas de rede (veja <see cref="ContratosClient.SendAsync"/>).</summary>
    public int MaxRetries { get; set; } = 2;
    /// <summary>Acrescentado ao User-Agent (ex.: <c>meu-crm/2.1</c>).</summary>
    public string? UserAgent { get; set; }
}

/// <summary>Filtros de <c>GET /contracts</c>. Tudo opcional.</summary>
public sealed record ContractQuery
{
    /// <summary><c>draft</c>, <c>sent</c>, <c>partially_signed</c>, <c>completed</c>, <c>declined</c>, <c>expired</c>, <c>cancelled</c>.</summary>
    public string? Status { get; init; }
    public Guid? TemplateId { get; init; }
    public string? ExternalReference { get; init; }
    /// <summary>Busca por número, título, valores, signatários, etiquetas e campos.</summary>
    public string? Q { get; init; }
    /// <summary>Só contratos com todas estas etiquetas.</summary>
    public IReadOnlyList<string>? Tags { get; init; }
    /// <summary>Campos personalizados no formato <c>chave:valor</c>.</summary>
    public IReadOnlyList<string>? Fields { get; init; }
    public string? Approval { get; init; }
    public string? Department { get; init; }
    public DateOnly? CreatedFrom { get; init; }
    public DateOnly? CreatedTo { get; init; }
    /// <summary>Com <c>Sort = "updated_asc"</c>, serve para conferir o que mudou desde a última consulta.</summary>
    public DateTimeOffset? UpdatedFrom { get; init; }
    /// <summary><c>created_asc</c> ou <c>updated_asc</c>; padrão: os mais novos primeiro.</summary>
    public string? Sort { get; init; }
    /// <summary>Traz os signatários em cada item da lista.</summary>
    public bool IncludeSigners { get; init; }
    public int? Page { get; init; }
    /// <summary>Até 100.</summary>
    public int? PageSize { get; init; }

    internal IEnumerable<KeyValuePair<string, string>> ToParameters()
    {
        static KeyValuePair<string, string> P(string k, string v) => new(k, v);
        if (Status is { Length: > 0 }) yield return P("status", Status);
        if (TemplateId is { } t) yield return P("templateId", t.ToString());
        if (ExternalReference is { Length: > 0 }) yield return P("externalReference", ExternalReference);
        if (Q is { Length: > 0 }) yield return P("q", Q);
        foreach (var tag in Tags ?? []) yield return P("tag", tag);
        foreach (var field in Fields ?? []) yield return P("field", field);
        if (Approval is { Length: > 0 }) yield return P("approval", Approval);
        if (Department is { Length: > 0 }) yield return P("department", Department);
        if (CreatedFrom is { } cf) yield return P("createdFrom", cf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (CreatedTo is { } ct) yield return P("createdTo", ct.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (UpdatedFrom is { } u) yield return P("updatedFrom", u.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        if (Sort is { Length: > 0 }) yield return P("sort", Sort);
        if (IncludeSigners) yield return P("include", "signers");
        if (Page is { } page) yield return P("page", page.ToString(CultureInfo.InvariantCulture));
        if (PageSize is { } size) yield return P("pageSize", size.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>
/// Erro da API (Problem Details) ou de rede. Use <see cref="Code"/> para decidir o que fazer: é estável.
/// <see cref="Exception.Message"/> é o <c>title</c>, legível em português.
/// </summary>
public sealed class ContratosException : Exception
{
    public ContratosException(int status, string code, string title, IReadOnlyDictionary<string, string[]>? errors = null,
        string? requestId = null, TimeSpan? retryAfter = null, Guid? contractId = null, JsonElement? body = null, Exception? inner = null)
        : base(title, inner)
    {
        Status = status;
        Code = code;
        Errors = errors ?? new Dictionary<string, string[]>();
        RequestId = requestId;
        RetryAfter = retryAfter;
        ContractId = contractId;
        Body = body;
    }

    /// <summary>Status HTTP; 0 quando a resposta nem chegou (rede, tempo esgotado).</summary>
    public int Status { get; }
    /// <summary>Ex.: <c>validation</c>, <c>quota_exceeded</c>, <c>rate_limited</c>, <c>network_error</c>.</summary>
    public string Code { get; }
    /// <summary>Erros por campo, nas validações: <c>signers[0].email</c> → <c>E-mail inválido.</c></summary>
    public IReadOnlyDictionary<string, string[]> Errors { get; }
    /// <summary>Cabeçalho <c>X-Request-Id</c>: ache a chamada em Integrações → Chamadas da API.</summary>
    public string? RequestId { get; }
    /// <summary>Quanto esperar para tentar de novo, no 429.</summary>
    public TimeSpan? RetryAfter { get; }
    /// <summary>Em <c>POST /contracts</c> com <c>send: true</c>, quando o rascunho foi criado mas não enviado.</summary>
    public Guid? ContractId { get; }
    /// <summary>O corpo inteiro do erro, como veio.</summary>
    public JsonElement? Body { get; }
}

/// <summary>A assinatura de um webhook não confere (segredo errado, corpo alterado ou evento antigo).</summary>
public sealed class ContratosSignatureException(string message) : Exception(message);

/// <summary>Cliente da API pública. Pode (e deve) ser reaproveitado: é seguro para várias threads.</summary>
public sealed class ContratosClient : IDisposable
{
    public const string Version = "1.1.0";
    private const string ApiPath = "/api/public/v1";

    /// <summary>Opções de JSON da API (camelCase), para converter as respostas nas suas classes.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ContratosClientOptions _options;
    private readonly string _baseUrl;
    private readonly string _userAgent;

    public ContratosClient(string apiKey, string baseUrl, HttpClient? httpClient = null)
        : this(new ContratosClientOptions { ApiKey = apiKey, BaseUrl = baseUrl }, httpClient) { }

    /// <param name="httpClient">Opcional (ex.: de <c>IHttpClientFactory</c>). O cliente não o descarta.</param>
    public ContratosClient(ContratosClientOptions options, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            throw new ArgumentException("Informe ApiKey: a chave criada em Integrações (ctr_…).", nameof(options));
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
            throw new ArgumentException("Informe BaseUrl: o endereço do Contratos, ex.: https://app.exemplo.com.br", nameof(options));
        _options = options;
        var trimmed = options.BaseUrl.TrimEnd('/');
        _baseUrl = trimmed.EndsWith(ApiPath, StringComparison.Ordinal) ? trimmed : trimmed + ApiPath;
        _http = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _ownsHttp = httpClient is null;
        _userAgent = $"contratos-dotnet/{Version} dotnet/{Environment.Version}" + (options.UserAgent is { Length: > 0 } ua ? " " + ua : "");
    }

    /// <summary>Chave de teste (<c>ctr_test_…</c>): contratos simulados, sem cota e sem mensagem para ninguém.</summary>
    public bool IsTestMode => _options.ApiKey.StartsWith("ctr_test_", StringComparison.Ordinal);

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    // ---------- Conta ----------

    /// <summary>Conta, plano e quanto resta da cota (<c>GET /account</c>).</summary>
    public Task<JsonElement> GetAccountAsync(CancellationToken ct = default) => JsonAsync(HttpMethod.Get, "/account", ct: ct);

    // ---------- Templates ----------

    /// <summary>Templates com versão publicada (<c>GET /templates</c>).</summary>
    public Task<JsonElement> ListTemplatesAsync(CancellationToken ct = default) => JsonAsync(HttpMethod.Get, "/templates", ct: ct);

    /// <summary>Variáveis, papéis e questionário do template.</summary>
    public Task<JsonElement> GetTemplateAsync(Guid templateId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Get, $"/templates/{templateId}", ct: ct);

    // ---------- Contratos ----------

    /// <summary>Uma página de contratos (<c>GET /contracts</c>): <c>items</c>, <c>page</c>, <c>total</c>, <c>hasMore</c>.</summary>
    public Task<JsonElement> ListContractsAsync(ContractQuery? query = null, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Get, "/contracts" + QueryString((query ?? new ContractQuery()).ToParameters()), ct: ct);

    /// <summary>Todos os contratos do filtro, página por página: <c>await foreach (var c in client.IterateContractsAsync(...))</c>.</summary>
    public async IAsyncEnumerable<JsonElement> IterateContractsAsync(ContractQuery? query = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        query ??= new ContractQuery();
        var page = query.Page ?? 1;
        while (true)
        {
            var result = await ListContractsAsync(query with { Page = page, PageSize = query.PageSize ?? 100 }, ct).ConfigureAwait(false);
            foreach (var item in result.GetProperty("items").EnumerateArray())
                yield return item;
            if (!result.TryGetProperty("hasMore", out var more) || more.ValueKind != JsonValueKind.True)
                yield break;
            page++;
        }
    }

    /// <summary>
    /// Cria o contrato e, com <c>send = true</c>, envia na mesma chamada (<c>POST /contracts</c>).
    /// Passe <paramref name="idempotencyKey"/> (o id do pedido, por exemplo): repetir a chamada devolve o mesmo contrato.
    /// </summary>
    /// <param name="contract">Objeto anônimo, dicionário ou classe sua, com os campos da API em camelCase.</param>
    public Task<JsonElement> CreateContractAsync(object contract, string? idempotencyKey = null, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, "/contracts", contract, idempotencyKey, ct);

    /// <summary>
    /// Cria o contrato com um PDF pronto no lugar do template (<c>POST /contracts</c> com arquivo).
    /// </summary>
    /// <param name="contract">Os mesmos campos de <see cref="CreateContractAsync"/>, menos <c>templateId</c>, <c>additionalTemplateIds</c> e <c>variables</c>.</param>
    /// <param name="fileName">Sem <c>title</c>, o nome do arquivo vira o título.</param>
    public async Task<JsonElement> CreateContractFromPdfAsync(object contract, byte[] pdf, string fileName = "documento.pdf",
        string? idempotencyKey = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(pdf);
        var json = JsonSerializer.Serialize(contract, contract.GetType(), JsonOptions);
        // Uma função, e não o conteúdo pronto: cada nova tentativa precisa de um corpo novo.
        HttpContent Form() => new MultipartFormDataContent
        {
            { new StringContent(json, Encoding.UTF8, "application/json"), "data" },
            { new ByteArrayContent(pdf) { Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") } }, "file", fileName },
        };
        var bytes = await SendContentAsync(HttpMethod.Post, "/contracts", Form, idempotencyKey, "application/json", ct).ConfigureAwait(false);
        return Parse(bytes);
    }

    public Task<JsonElement> GetContractAsync(Guid contractId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Get, $"/contracts/{contractId}", ct: ct);

    /// <summary>Envia um rascunho (<c>POST /contracts/{id}/send</c>).</summary>
    public Task<JsonElement> SendContractAsync(Guid contractId, string? idempotencyKey = null, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, $"/contracts/{contractId}/send", null, idempotencyKey, ct);

    public Task<JsonElement> CancelContractAsync(Guid contractId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, $"/contracts/{contractId}/cancel", ct: ct);

    /// <summary>Etiquetas (<c>tags</c>, troca a lista) e campos personalizados (<c>customFields</c>, só as chaves enviadas).</summary>
    public Task<JsonElement> UpdateContractLabelsAsync(Guid contractId, object labels, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Put, $"/contracts/{contractId}/labels", labels, ct: ct);

    /// <summary>Muda o departamento dono do contrato; <c>null</c> = toda a empresa.</summary>
    public Task<JsonElement> SetContractDepartmentAsync(Guid contractId, Guid? departmentId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Put, $"/contracts/{contractId}/department",
            new JsonObject { ["departmentId"] = departmentId is { } d ? JsonValue.Create(d) : null }, ct: ct);

    public Task<JsonElement> ResendSignerLinkAsync(Guid contractId, Guid signerId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, $"/contracts/{contractId}/signers/{signerId}/resend", ct: ct);

    /// <summary>Só com chave de teste: faz o papel do signatário (<c>view</c>, <c>sign</c>, <c>decline</c>, <c>delivery_failed</c>).</summary>
    public Task<JsonElement> SimulateSignerAsync(Guid contractId, Guid signerId, string action, string? reason = null, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, $"/contracts/{contractId}/signers/{signerId}/simulate",
            reason is null ? new JsonObject { ["action"] = action } : new JsonObject { ["action"] = action, ["reason"] = reason }, ct: ct);

    /// <summary>Linha do tempo do contrato.</summary>
    public Task<JsonElement> ListContractEventsAsync(Guid contractId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Get, $"/contracts/{contractId}/events", ct: ct);

    /// <summary>PDF enviado para assinatura.</summary>
    public Task<byte[]> GetContractDocumentAsync(Guid contractId, CancellationToken ct = default) =>
        BytesAsync($"/contracts/{contractId}/document", ct);

    /// <summary>PDF assinado (depois do evento <c>contract.signed_document_ready</c>).</summary>
    public Task<byte[]> GetSignedDocumentAsync(Guid contractId, CancellationToken ct = default) =>
        BytesAsync($"/contracts/{contractId}/signed-document", ct);

    public Task<JsonElement> ListContractFieldsAsync(CancellationToken ct = default) => JsonAsync(HttpMethod.Get, "/contract-fields", ct: ct);

    public Task<JsonElement> ListContractTagsAsync(CancellationToken ct = default) => JsonAsync(HttpMethod.Get, "/contract-tags", ct: ct);

    public Task<JsonElement> ListDepartmentsAsync(CancellationToken ct = default) => JsonAsync(HttpMethod.Get, "/departments", ct: ct);

    // ---------- Webhooks ----------

    public Task<JsonElement> ListWebhooksAsync(CancellationToken ct = default) => JsonAsync(HttpMethod.Get, "/webhooks", ct: ct);

    /// <summary>Cadastra um endereço (<c>url</c>, <c>description</c>, <c>events</c>). Devolve <c>webhook</c> e <c>secret</c>; o segredo só vem nesta resposta.</summary>
    public Task<JsonElement> CreateWebhookAsync(object webhook, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, "/webhooks", webhook, ct: ct);

    public Task DeleteWebhookAsync(Guid webhookId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Delete, $"/webhooks/{webhookId}", ct: ct);

    /// <summary>Manda um evento <c>webhook.test</c> só para este endereço.</summary>
    public Task TestWebhookAsync(Guid webhookId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, $"/webhooks/{webhookId}/test", ct: ct);

    // ---------- Embed de templates ----------

    public Task<JsonElement> ListEmbedOriginsAsync(CancellationToken ct = default) => JsonAsync(HttpMethod.Get, "/embed/origins", ct: ct);

    public Task<JsonElement> CreateEmbedOriginAsync(string origin, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, "/embed/origins", new JsonObject { ["origin"] = origin }, ct: ct);

    public Task DeleteEmbedOriginAsync(Guid originId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Delete, $"/embed/origins/{originId}", ct: ct);

    /// <summary>Sessão para mostrar a tela de templates num iframe; o link abre uma vez.</summary>
    public Task<JsonElement> CreateEmbedSessionAsync(object? session = null, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Post, "/embed/sessions", session ?? new JsonObject(), ct: ct);

    public Task RevokeEmbedSessionAsync(Guid sessionId, CancellationToken ct = default) =>
        JsonAsync(HttpMethod.Delete, $"/embed/sessions/{sessionId}", ct: ct);

    // ---------- Chamada genérica ----------

    /// <summary>
    /// Chamada genérica, para rotas novas que o SDK ainda não tem (<paramref name="path"/> depois de <c>/api/public/v1</c>).
    /// Tenta de novo sozinho em 429 (esperando o <c>Retry-After</c>) e, em GET ou com <paramref name="idempotencyKey"/>,
    /// também em 5xx e falhas de rede. Devolve o JSON (ou um <see cref="JsonElement"/> vazio, sem corpo).
    /// </summary>
    public Task<JsonElement> SendAsync(HttpMethod method, string path, object? body = null, string? idempotencyKey = null, CancellationToken ct = default) =>
        JsonAsync(method, path, body, idempotencyKey, ct);

    private async Task<JsonElement> JsonAsync(HttpMethod method, string path, object? body = null, string? idempotencyKey = null, CancellationToken ct = default)
    {
        var bytes = await SendRawAsync(method, path, body, idempotencyKey, "application/json", ct).ConfigureAwait(false);
        return Parse(bytes);
    }

    private static JsonElement Parse(byte[] bytes)
    {
        if (bytes.Length == 0)
            return default;
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }

    private Task<byte[]> BytesAsync(string path, CancellationToken ct) =>
        SendRawAsync(HttpMethod.Get, path, null, null, "application/pdf", ct);

    private Task<byte[]> SendRawAsync(HttpMethod method, string path, object? body, string? idempotencyKey, string accept, CancellationToken ct)
    {
        var json = body is null ? null : JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), JsonOptions);
        return SendContentAsync(method, path, json is null ? null : () => new ByteArrayContent(json)
        {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
        }, idempotencyKey, accept, ct);
    }

    private async Task<byte[]> SendContentAsync(HttpMethod method, string path, Func<HttpContent>? makeContent, string? idempotencyKey, string accept, CancellationToken ct)
    {
        var retrySafe = method == HttpMethod.Get || idempotencyKey is { Length: > 0 };
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, _baseUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
            if (idempotencyKey is { Length: > 0 })
                request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            if (makeContent is not null)
                request.Content = makeContent();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.Timeout);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
                if (retrySafe && attempt < _options.MaxRetries)
                {
                    await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
                    continue;
                }
                var timedOut = e is OperationCanceledException;
                throw new ContratosException(0, timedOut ? "timeout" : "network_error",
                    timedOut ? $"A API não respondeu em {_options.Timeout.TotalSeconds:0} s." : $"Falha de rede ao chamar a API: {e.Message}",
                    inner: e);
            }

            using (response)
            {
                var content = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return content;

                var status = (int)response.StatusCode;
                var retryAfter = response.Headers.RetryAfter?.Delta;
                // 429 é recusado antes de qualquer efeito: dá para repetir qualquer chamada.
                var retryable = status == 429 || (retrySafe && status >= 500);
                if (retryable && attempt < _options.MaxRetries)
                {
                    var wait = status == 429 ? TimeSpan.FromSeconds(Math.Min(retryAfter?.TotalSeconds ?? 1, 60)) : Backoff(attempt);
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }
                throw Problem(status, content, response, retryAfter);
            }
        }
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt));

    private static ContratosException Problem(int status, byte[] content, HttpResponseMessage response, TimeSpan? retryAfter)
    {
        JsonElement? body = null;
        string? code = null, title = null, traceId = null;
        Guid? contractId = null;
        var errors = new Dictionary<string, string[]>();
        try
        {
            if (content.Length > 0)
            {
                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement.Clone();
                body = root;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    code = Text(root, "code");
                    title = Text(root, "title");
                    traceId = Text(root, "traceId");
                    if (Guid.TryParse(Text(root, "contractId"), out var cid))
                        contractId = cid;
                    if (root.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Object)
                        foreach (var field in e.EnumerateObject())
                            errors[field.Name] = field.Value.ValueKind == JsonValueKind.Array
                                ? field.Value.EnumerateArray().Select(m => m.GetString() ?? "").ToArray()
                                : [field.Value.ToString()];
                }
            }
        }
        catch (JsonException)
        {
            title = Encoding.UTF8.GetString(content);
        }
        var requestId = response.Headers.TryGetValues("X-Request-Id", out var values) ? values.FirstOrDefault() : traceId;
        return new ContratosException(status, code ?? $"http_{status}", title ?? $"Erro {status} na API do Contratos",
            errors, requestId, retryAfter, contractId, body);
    }

    private static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string QueryString(IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var parts = parameters.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}").ToList();
        return parts.Count == 0 ? "" : "?" + string.Join("&", parts);
    }
}

/// <summary>Conferência dos webhooks assinados (cabeçalho <c>X-Contratos-Signature</c>).</summary>
public static class ContratosWebhook
{
    public const string SignatureHeader = "X-Contratos-Signature";

    /// <summary>Confere a assinatura e devolve o evento.</summary>
    /// <param name="rawBody">O corpo cru, exatamente como chegou, antes de converter o JSON.</param>
    /// <param name="signatureHeader">O cabeçalho <c>X-Contratos-Signature</c>.</param>
    /// <param name="secret">O segredo do webhook (<c>whsec_…</c>).</param>
    /// <param name="tolerance">Diferença máxima do relógio (padrão: 5 minutos), contra reenvio de eventos antigos.</param>
    /// <exception cref="ContratosSignatureException">Quando não confere ou o evento é antigo.</exception>
    public static JsonElement Verify(string rawBody, string? signatureHeader, string secret, TimeSpan? tolerance = null, DateTimeOffset? now = null) =>
        Verify(Encoding.UTF8.GetBytes(rawBody), signatureHeader, secret, tolerance, now);

    public static JsonElement Verify(byte[] rawBody, string? signatureHeader, string secret, TimeSpan? tolerance = null, DateTimeOffset? now = null)
    {
        if (string.IsNullOrEmpty(secret))
            throw new ArgumentException("Informe o segredo do webhook (whsec_…).", nameof(secret));
        var parts = (signatureHeader ?? "").Split(',')
            .Select(p => p.Split('=', 2))
            .Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim())
            .ToDictionary(g => g.Key, g => g.First()[1].Trim());
        if (!parts.TryGetValue("v1", out var given) || !parts.TryGetValue("t", out var t)
            || !long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var timestamp))
            throw new ContratosSignatureException("Cabeçalho X-Contratos-Signature ausente ou malformado.");

        var signed = new byte[t.Length + 1 + rawBody.Length];
        Encoding.ASCII.GetBytes(t + ".").CopyTo(signed, 0);
        rawBody.CopyTo(signed, t.Length + 1);
        var expected = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed)).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
            throw new ContratosSignatureException("A assinatura não confere: confira o segredo e use o corpo cru da requisição.");

        var current = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (Math.Abs(current - timestamp) > (tolerance ?? TimeSpan.FromMinutes(5)).TotalSeconds)
            throw new ContratosSignatureException("Evento fora da janela de tempo (possível reenvio de um evento antigo).");

        using var doc = JsonDocument.Parse(rawBody);
        return doc.RootElement.Clone();
    }
}

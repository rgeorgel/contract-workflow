using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Contratos.Api.Endpoints;
using Contratos.Api.Security;
using Contratos.Application.Common;
using Contratos.Infrastructure;
using Contratos.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSerilog((services, lc) =>
{
    lc.ReadFrom.Configuration(builder.Configuration).Enrich.FromLogContext();
    if (builder.Environment.IsDevelopment())
        lc.WriteTo.Console();
    else
        lc.WriteTo.Console(new RenderedCompactJsonFormatter());
});

builder.Services.AddInfrastructure(builder.Configuration);

// Chaves dos cookies e dos tokens de e-mail num volume: sobrevivem a restart e deploy.
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("Contratos");
if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();

var secureCookies = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, EmbedAuthenticationHandler>(EmbedAuthenticationHandler.SchemeName, null)
    .AddPlatformAdminCookie(secureCookies);
builder.Services.AddAuthentication().AddIdentityCookies();
builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "contratos.auth";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = secureCookies;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
    o.SlidingExpiration = true;
    // API pura: sem redirecionar para página de login, só o status.
    o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
});
builder.Services.AddAuthorization(Policies.Configure);
// Perfil trocado ou usuário desativado: a sessão antiga cai em até 1 minuto.
builder.Services.Configure<SecurityStampValidatorOptions>(o =>
{
    o.ValidationInterval = TimeSpan.FromMinutes(1);
    // A revalidação refaz os claims a partir do usuário: os do "Entrar como" vêm da sessão e precisam passar adiante.
    o.OnRefreshingPrincipal = ctx =>
    {
        if (ctx.NewPrincipal?.Identity is System.Security.Claims.ClaimsIdentity identity && ctx.CurrentPrincipal is { } current)
            foreach (var claim in current.Claims.Where(c => Contratos.Infrastructure.Identity.AppClaims.Impersonation.Contains(c.Type)))
                identity.AddClaim(new System.Security.Claims.Claim(claim.Type, claim.Value));
        return Task.CompletedTask;
    };
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentTenant, HttpCurrentTenant>();
builder.Services.AddScoped<Contratos.Application.Platform.ICurrentPlatformAdmin, HttpCurrentPlatformAdmin>();

builder.Services.AddAntiforgery(o =>
{
    o.HeaderName = "X-CSRF-TOKEN";
    o.Cookie.Name = "contratos.csrf";
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = secureCookies;
});

// Limites: rotas de autenticação por IP (força bruta) e a API inteira por usuário ou IP (abuso, scraping).
var authPermitsPerMinute = builder.Configuration.GetValue("RateLimiting:AuthPermitsPerMinute", 10);
var apiPermitsPerMinute = builder.Configuration.GetValue("RateLimiting:ApiPermitsPerMinute", 300);
var publicApiPermitsPerMinute = builder.Configuration.GetValue("RateLimiting:PublicApiPermitsPerMinute", 120);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (ctx, ct) =>
    {
        // A API pública documenta o Retry-After e o corpo em JSON.
        var seconds = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry) ? (int)Math.Ceiling(retry.TotalSeconds) : 60;
        ctx.HttpContext.Response.Headers.RetryAfter = Math.Max(1, seconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (ctx.HttpContext.Request.Path.StartsWithSegments(PublicApiEndpoints.Prefix))
            await ResultHttp.Problem(StatusCodes.Status429TooManyRequests,
                $"Limite de {publicApiPermitsPerMinute} requisições por minuto atingido. Tente de novo em {Math.Max(1, seconds)} s.", "rate_limited")
                .ExecuteAsync(ctx.HttpContext);
    };
    o.AddPolicy(AuthEndpoints.RateLimitPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
        ClientIp(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = authPermitsPerMinute, Window = TimeSpan.FromMinutes(1) }));
    // Dois limites valem juntos: o de sempre (por chave, usuário ou IP) e, na API pública, um por IP mais folgado,
    // para que trocar a chave a cada tentativa (chaves inventadas) não escape do limite.
    var publicApiPerIp = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        ctx.Request.Path.StartsWithSegments(PublicApiEndpoints.Prefix)
            ? RateLimitPartition.GetSlidingWindowLimiter($"public-ip:{ClientIp(ctx)}", _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = publicApiPermitsPerMinute * 5, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6,
            })
            : RateLimitPartition.GetNoLimiter("not-public"));
    var perCaller = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        if (!ctx.Request.Path.StartsWithSegments("/api") && !ctx.Request.Path.StartsWithSegments(SuperAdminEndpoints.ApiPrefix))
            return RateLimitPartition.GetNoLimiter("static");
        // API pública e do embed: por chave ou sessão (o cabeçalho, com hash), antes de saber se é válida.
        if (ctx.Request.Path.StartsWithSegments(EmbedEndpoints.ApiPrefix))
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            var partition = auth.Length > 0
                ? "embed:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(auth)), 0, 12)
                : $"ip:{ClientIp(ctx)}";
            return RateLimitPartition.GetSlidingWindowLimiter(partition, _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = apiPermitsPerMinute, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6,
            });
        }
        if (ctx.Request.Path.StartsWithSegments(PublicApiEndpoints.Prefix))
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            var partition = auth.Length > 0
                ? "key:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(auth)), 0, 12)
                : $"ip:{ClientIp(ctx)}";
            return RateLimitPartition.GetSlidingWindowLimiter(partition, _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = publicApiPermitsPerMinute, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6,
            });
        }
        var key = ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value is { } userId
            ? $"user:{userId}"
            : $"ip:{ClientIp(ctx)}";
        return RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = apiPermitsPerMinute, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6,
        });
    });
    o.GlobalLimiter = PartitionedRateLimiter.CreateChained(perCaller, publicApiPerIp);
});

// Atrás de proxy reverso (TLS no proxy): IP real do cliente e esquema https vêm dos cabeçalhos X-Forwarded-*.
if (builder.Configuration.GetValue<bool>("ForwardedHeaders:Enabled"))
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = 1;
        // A rede do proxy varia (Docker, nuvem); a app não deve ficar exposta sem ele na frente.
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    });
}
builder.Services.AddHsts(o => { o.MaxAge = TimeSpan.FromDays(365); o.IncludeSubDomains = true; });

var app = builder.Build();

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

// Contas do portal super admin: dotnet Contratos.Api.dll superadmin ... (roda e sai, sem subir o servidor).
if (args is ["superadmin", .. var cliArgs])
{
    Environment.ExitCode = await Contratos.Api.PlatformAdminCli.RunAsync(app.Services, cliArgs);
    return;
}

if (app.Configuration.GetValue<bool>("ForwardedHeaders:Enabled"))
    app.UseForwardedHeaders();
app.UseExceptionHandler();
if (!app.Environment.IsDevelopment())
    app.UseHsts();
app.UseStatusCodePages();
app.UseSecurityHeaders();
app.UseSerilogRequestLogging(o =>
{
    // Só identificadores: nada de e-mail, CPF ou telefone no log (LGPD). A query string não é registrada.
    o.EnrichDiagnosticContext = (diag, http) =>
    {
        if (http.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value is { } userId)
            diag.Set("UserId", userId);
        if (http.User.FindFirst(Contratos.Infrastructure.Identity.AppClaims.OrganizationId)?.Value is { } orgId)
            diag.Set("OrganizationId", orgId);
        if (http.User.FindFirst(Contratos.Infrastructure.Identity.AppClaims.ImpersonatorId)?.Value is { } impersonatorId)
            diag.Set("ImpersonatorId", impersonatorId);
    };
});

app.UseDefaultFiles();
// Arquivos dos SDKs no portal de desenvolvedores (desconhecidos para o servidor de arquivos sem isto).
var staticTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
staticTypes.Mappings[".mjs"] = "text/javascript; charset=utf-8";
staticTypes.Mappings[".py"] = "text/x-python; charset=utf-8";
staticTypes.Mappings[".cs"] = "text/plain; charset=utf-8";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticTypes,
    // Sem bundler nem hash no nome: o navegador revalida por ETag a cada carga.
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

app.UseAuthentication();
// Registro das chamadas da API pública (tela de Integrações): antes do limite por minuto, para os 429 aparecerem.
app.UsePublicApiRequestLog();
// Antes da autorização: senão um 401 sai antes do limite e chamadas anônimas não são contadas.
app.UseRateLimiter();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

// live: o processo responde (para o orquestrador reiniciar). ready: dependências ok (para receber tráfego).
app.MapHealthChecks("/health/live", HealthResponse.Options(_ => false));
app.MapHealthChecks("/health/ready", HealthResponse.Options(r => r.Tags.Contains("ready")));
app.MapHealthChecks("/health", HealthResponse.Options(r => r.Tags.Contains("ready")));

var api = app.MapGroup("/api/v1").AddEndpointFilter<AntiforgeryFilter>().AddEndpointFilter<ImpersonationAuditFilter>();
api.MapAuthEndpoints();
api.MapUsersEndpoints();
api.MapOrganizationEndpoints();
api.MapTemplatesEndpoints();
api.MapContractsEndpoints();
api.MapContactsEndpoints();
api.MapContractLabelsEndpoints();
api.MapApprovalEndpoints();
api.MapDepartmentsEndpoints();
api.MapDashboardEndpoints();
api.MapFeedbackEndpoints();
api.MapIntegrationsEndpoints();
if (string.Equals(app.Configuration["Signature:Provider"] ?? "Fake", "Fake", StringComparison.OrdinalIgnoreCase))
    api.MapFakeProviderEndpoints();
app.MapWebhookEndpoints();
app.MapPlatformEndpoints();
app.MapSuperAdminPortal();
app.MapPublicApiEndpoints();
app.MapEmbedEndpoints();

app.Run();

static string ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

public partial class Program;

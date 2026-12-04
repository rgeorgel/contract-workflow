using System.Net;
using System.Text.Json;
using Contratos.Domain.Billing;
using Contratos.Infrastructure.Billing;
using Contratos.Infrastructure.Messaging;
using Contratos.Infrastructure.Persistence;
using Contratos.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Contratos.Tests.Platform;

/// <summary>
/// Painel de operação e sucesso do cliente no portal super admin. O banco é compartilhado com os outros testes da
/// coleção: as asserções procuram as linhas criadas aqui, e o que vai para as filas é limpo no fim.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class OperationsAndSuccessTests(ApiFactory factory)
{
    private const string Api = "/superadmin/api/v1";

    private static async Task<Guid> OrgIdAsync(TestAccount account) =>
        (await (await account.Client.GetAsync("/api/v1/auth/me")).JsonAsync()).GetProperty("organization").GetProperty("id").GetGuid();

    private async Task WithDbAsync(Func<AppDbContext, Task> action)
    {
        using var scope = factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static JsonElement ById(JsonElement array, string prop, object id) =>
        array.EnumerateArray().Single(e => e.GetProperty(prop).ToString() == id.ToString());

    // ---------- Operação ----------

    [Fact]
    public async Task Operacao_mostra_filas_e_falhas_e_deixa_por_de_novo_na_fila()
    {
        var (sa, _) = await factory.CreatePlatformAdminAsync();
        var customer = await TestAccounts.CreateAdminAsync(factory);
        var orgId = await OrgIdAsync(customer);
        // Cliente do app não abre o painel.
        Assert.Equal(HttpStatusCode.Unauthorized, (await customer.Client.GetAsync($"{Api}/operations")).StatusCode);

        await factory.ProcessBackgroundAsync(); // uma rodada do worker, para o painel ter o que mostrar
        int maxInbox;
        using (var scope = factory.Services.CreateScope())
            maxInbox = scope.ServiceProvider.GetRequiredService<IOptions<WorkerOptions>>().Value.Delays.Length + 1;

        var now = DateTimeOffset.UtcNow;
        var usagePayload = $$"""{"organizationId":"{{orgId}}","planId":"empresa","used":200,"limit":250,"periodEnd":"{{now.AddDays(10):O}}"}""";
        var gaveUp = new OutboxMessage { Type = OutboxTypes.UsageAlert, Payload = usagePayload, Attempts = 5, LastError = "SMTP fora do ar", ProcessedAt = now };
        var sendGaveUp = new OutboxMessage { Type = OutboxTypes.SendContract, Payload = $$"""{"contractId":"{{Guid.NewGuid()}}"}""", Attempts = 5, LastError = "recusado", ProcessedAt = now };
        var stuck = new OutboxMessage { Type = "TipoDeTeste", Payload = usagePayload, NextAttemptAt = now.AddMinutes(-30), CreatedAt = now.AddMinutes(-30) };
        var inbox = new WebhookInboxItem
        {
            Provider = "autentique", ExternalEventId = $"ops-{Guid.NewGuid():N}", Payload = "{}",
            Attempts = maxInbox, LastError = "evento inválido", ProcessedAt = now, ReceivedAt = now.AddMinutes(-5),
        };
        await WithDbAsync(async db =>
        {
            db.OutboxMessages.AddRange(gaveUp, sendGaveUp, stuck);
            db.WebhookInbox.Add(inbox);
            await db.SaveChangesAsync();
        });

        try
        {
            var res = await sa.GetAsync($"{Api}/operations");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var ops = await res.JsonAsync();
            Assert.Equal("danger", ops.GetProperty("status").GetString());
            var codes = ops.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
            Assert.Contains("outbox_backlog", codes);
            Assert.Contains("outbox_failed", codes);
            Assert.Contains("inbox_failed", codes);
            Assert.Contains("health_gotenberg", codes); // ninguém escuta na porta do Gotenberg dos testes
            Assert.DoesNotContain("worker_stalled", codes); // worker desligado nos testes

            Assert.NotEqual(JsonValueKind.Null, ops.GetProperty("worker").GetProperty("lastRoundAt").ValueKind);
            Assert.True(ops.GetProperty("outbox").GetProperty("due").GetInt32() >= 1);
            Assert.Contains(ops.GetProperty("health").EnumerateArray(), e => e.GetProperty("name").GetString() == "database"
                && e.GetProperty("status").GetString() == "Healthy");

            var failures = ops.GetProperty("outboxFailures");
            var usage = ById(failures, "id", gaveUp.Id);
            Assert.Equal(orgId, usage.GetProperty("organizationId").GetGuid());
            Assert.Equal(customer.OrganizationName, usage.GetProperty("organizationName").GetString());
            Assert.True(usage.GetProperty("canRetry").GetBoolean());
            Assert.False(ById(failures, "id", sendGaveUp.Id).GetProperty("canRetry").GetBoolean());
            Assert.Equal(inbox.ExternalEventId, ById(ops.GetProperty("inboxFailures"), "id", inbox.Id).GetProperty("reference").GetString());

            // O envio de contrato se tenta de novo pelo app, não por aqui.
            Assert.Equal(HttpStatusCode.Conflict, (await sa.PostAsync($"{Api}/operations/outbox/{sendGaveUp.Id}/retry")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await sa.PostAsync($"{Api}/operations/outbox/{stuck.Id}/retry")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await sa.PostAsync($"{Api}/operations/outbox/999999999/retry")).StatusCode);

            var retry = await sa.PostAsync($"{Api}/operations/outbox/{gaveUp.Id}/retry");
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            Assert.DoesNotContain((await retry.JsonAsync()).GetProperty("outboxFailures").EnumerateArray(),
                f => f.GetProperty("id").GetInt64() == gaveUp.Id);
            var reprocess = await sa.PostAsync($"{Api}/operations/inbox/{inbox.Id}/reprocess");
            Assert.Equal(HttpStatusCode.OK, reprocess.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await sa.PostAsync($"{Api}/operations/inbox/{inbox.Id}/reprocess")).StatusCode);

            await WithDbAsync(async db =>
            {
                var message = await db.OutboxMessages.SingleAsync(m => m.Id == gaveUp.Id);
                Assert.Null(message.ProcessedAt);
                Assert.Equal(0, message.Attempts);
                Assert.Null((await db.WebhookInbox.SingleAsync(w => w.Id == inbox.Id)).ProcessedAt);
            });

            // A ação fica na auditoria do cliente.
            var detail = await (await sa.GetAsync($"{Api}/tenants/{orgId}")).JsonAsync();
            Assert.Contains(detail.GetProperty("audit").EnumerateArray(), a => a.GetProperty("action").GetString() == "OutboxRetried");
        }
        finally
        {
            // Nada disto pode sobrar na fila para os próximos testes.
            await WithDbAsync(async db =>
            {
                var ids = new[] { gaveUp.Id, sendGaveUp.Id, stuck.Id };
                await db.OutboxMessages.Where(m => ids.Contains(m.Id)).ExecuteDeleteAsync();
                await db.WebhookInbox.Where(w => w.Id == inbox.Id).ExecuteDeleteAsync();
            });
        }
    }

    // ---------- Sucesso do cliente ----------

    [Fact]
    public async Task Sucesso_do_cliente_separa_risco_oportunidade_e_quem_nao_ativou()
    {
        var (sa, _) = await factory.CreatePlatformAdminAsync();
        var late = await TestAccounts.CreateAdminAsync(factory);     // paga atrasado
        var growing = await TestAccounts.CreateAdminAsync(factory);  // quase sem cota
        var stalled = await TestAccounts.CreateAdminAsync(factory);  // cadastrou e parou
        var lateId = await OrgIdAsync(late);
        var growingId = await OrgIdAsync(growing);
        var stalledId = await OrgIdAsync(stalled);
        var now = DateTimeOffset.UtcNow;

        await WithDbAsync(async db =>
        {
            await db.Organizations.Where(o => o.Id == lateId).ExecuteUpdateAsync(u => u
                .SetProperty(o => o.PlanId, Plans.EssentialId)
                .SetProperty(o => o.SubscriptionStatus, "past_due")
                .SetProperty(o => o.SubscriptionInterval, "month"));
            await db.Organizations.Where(o => o.Id == growingId).ExecuteUpdateAsync(u => u.SetProperty(o => o.PlanId, Plans.EssentialId));
            await db.Organizations.Where(o => o.Id == stalledId).ExecuteUpdateAsync(u => u.SetProperty(o => o.CreatedAt, now.AddDays(-5)));
            // 17 dos 20 contratos do Essencial neste ciclo.
            db.UsageRecords.AddRange(Enumerable.Range(0, 17).Select(_ => new UsageRecord
            {
                OrganizationId = growingId, ContractId = Guid.NewGuid(), PlanId = Plans.EssentialId,
                Source = UsageSource.Plan, ConsumedAt = now.AddMinutes(-1),
            }));
            await db.SaveChangesAsync();
        });

        var res = await sa.GetAsync($"{Api}/customer-success");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var cs = await res.JsonAsync();

        var risk = cs.GetProperty("atRisk").EnumerateArray().Single(r => r.GetProperty("tenant").GetProperty("id").GetGuid() == lateId);
        Assert.Equal(39.90m, risk.GetProperty("mrr").GetDecimal());
        var health = risk.GetProperty("tenant").GetProperty("health");
        Assert.Equal("attention", health.GetProperty("level").GetString());
        Assert.Contains(health.GetProperty("reasons").EnumerateArray(), r => r.GetProperty("code").GetString() == "past_due");
        Assert.True(cs.GetProperty("mrrAtRisk").GetDecimal() >= 39.90m);

        var opportunity = cs.GetProperty("opportunities").EnumerateArray().Single(o => o.GetProperty("tenant").GetProperty("id").GetGuid() == growingId);
        Assert.Equal("quota", opportunity.GetProperty("signals")[0].GetProperty("code").GetString());
        Assert.Equal(Plans.ProfessionalId, opportunity.GetProperty("suggestedPlanId").GetString());
        Assert.DoesNotContain(cs.GetProperty("atRisk").EnumerateArray(), r => r.GetProperty("tenant").GetProperty("id").GetGuid() == growingId);

        var notActivated = cs.GetProperty("notActivated").EnumerateArray().Single(n => n.GetProperty("tenant").GetProperty("id").GetGuid() == stalledId);
        Assert.Equal("no_template", notActivated.GetProperty("step").GetString());
        Assert.Equal(5, notActivated.GetProperty("daysSinceSignup").GetInt32());
        // Cadastro de hoje ainda está na carência.
        Assert.DoesNotContain(cs.GetProperty("notActivated").EnumerateArray(), n => n.GetProperty("tenant").GetProperty("id").GetGuid() == lateId);

        // A nota também vem na lista e no detalhe do tenant.
        // (Depois da metade do mês entra também "plano subutilizado": a nota é 100 menos os motivos, seja qual for o dia.)
        var detailHealth = (await (await sa.GetAsync($"{Api}/tenants/{lateId}")).JsonAsync()).GetProperty("summary").GetProperty("health");
        Assert.Equal(100 - detailHealth.GetProperty("reasons").EnumerateArray().Sum(r => r.GetProperty("points").GetInt32()),
            detailHealth.GetProperty("score").GetInt32());
        Assert.True(detailHealth.GetProperty("score").GetInt32() <= 65);
        var list = await (await sa.GetAsync($"{Api}/tenants?q={Uri.EscapeDataString(growing.Email)}")).JsonAsync();
        Assert.Equal(17, list.GetProperty("items")[0].GetProperty("health").GetProperty("sends30").GetInt32());

        Assert.Equal(HttpStatusCode.Unauthorized, (await late.Client.GetAsync($"{Api}/customer-success")).StatusCode);
    }
}

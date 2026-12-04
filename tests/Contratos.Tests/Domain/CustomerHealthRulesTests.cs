using Contratos.Application.Platform;
using Contratos.Domain.Billing;

namespace Contratos.Tests.Domain;

public sealed class CustomerHealthRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset PeriodStart = new(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset PeriodEnd = new(2027, 1, 1, 3, 0, 0, TimeSpan.Zero);

    private static HealthInputs Inputs(
        int ageDays = 90, int? seenDaysAgo = 1, int sends30 = 10, int sendsPrev30 = 10, bool paid = true,
        string? subscription = "active", DateTimeOffset? cancelAt = null, int planUsed = 10, int quota = 20,
        int failingWebhooks = 0, int sendErrors = 0) =>
        new(Now, Now.AddDays(-ageDays), seenDaysAgo is { } d ? Now.AddDays(-d) : null, sends30, sendsPrev30,
            paid, subscription, cancelAt, planUsed, quota, PeriodStart, PeriodEnd, failingWebhooks, sendErrors);

    private static string[] Codes(TenantHealth h) => h.Reasons.Select(r => r.Code).ToArray();

    [Fact]
    public void Conta_em_uso_e_saudavel()
    {
        var h = CustomerHealthRules.Evaluate(Inputs());
        Assert.Equal(100, h.Score);
        Assert.Equal(HealthLevels.Healthy, h.Level);
        Assert.Empty(h.Reasons);
    }

    [Theory]
    [InlineData(5, 100)]
    [InlineData(10, 90)]
    [InlineData(20, 75)]
    [InlineData(45, 60)]
    public void Tempo_sem_acesso_tira_pontos_por_faixa(int days, int score) =>
        Assert.Equal(score, CustomerHealthRules.Evaluate(Inputs(seenDaysAgo: days)).Score);

    [Fact]
    public void Nunca_acessou_so_conta_depois_da_carencia()
    {
        Assert.Empty(CustomerHealthRules.Evaluate(Inputs(ageDays: 1, seenDaysAgo: null, sends30: 0, sendsPrev30: 0)).Reasons);
        var h = CustomerHealthRules.Evaluate(Inputs(ageDays: 10, seenDaysAgo: null, sends30: 0, sendsPrev30: 0));
        Assert.Equal(["never_seen"], Codes(h));
        Assert.Equal(60, h.Score);
    }

    [Fact]
    public void Queda_forte_nos_envios_aparece_com_a_porcentagem()
    {
        var h = CustomerHealthRules.Evaluate(Inputs(sends30: 3, sendsPrev30: 10));
        var reason = Assert.Single(h.Reasons);
        Assert.Equal("usage_drop", reason.Code);
        Assert.Contains("70%", reason.Text);
        // Base pequena não vira tendência; queda leve também não.
        Assert.Empty(CustomerHealthRules.Evaluate(Inputs(sends30: 0, sendsPrev30: 2, ageDays: 20)).Reasons);
        Assert.Empty(CustomerHealthRules.Evaluate(Inputs(sends30: 7, sendsPrev30: 10)).Reasons);
        // Parada há 30 dias numa conta antiga.
        Assert.Equal(["no_sends"], Codes(CustomerHealthRules.Evaluate(Inputs(sends30: 0, sendsPrev30: 0))));
    }

    [Fact]
    public void Pagamento_pendente_ou_cancelamento_agendado_tiram_de_saudavel()
    {
        var pastDue = CustomerHealthRules.Evaluate(Inputs(subscription: "past_due"));
        Assert.Equal(HealthLevels.Attention, pastDue.Level);

        var cancel = CustomerHealthRules.Evaluate(Inputs(cancelAt: new DateTimeOffset(2027, 1, 1, 2, 0, 0, TimeSpan.Zero)));
        Assert.Equal(HealthLevels.Attention, cancel.Level);
        Assert.Contains("31/12/2026", cancel.Reasons[0].Text); // horário de Brasília

        var both = CustomerHealthRules.Evaluate(Inputs(subscription: "past_due", seenDaysAgo: 40, sends30: 0, sendsPrev30: 0,
            cancelAt: Now.AddDays(5)));
        Assert.Equal(0, both.Score);
        Assert.Equal(HealthLevels.Risk, both.Level);
        Assert.Equal("inactive", both.Reasons[0].Code); // o motivo que mais pesa primeiro
    }

    [Fact]
    public void Plano_pago_subutilizado_so_depois_da_metade_do_ciclo()
    {
        Assert.Equal(["underused"], Codes(CustomerHealthRules.Evaluate(Inputs(planUsed: 2, quota: 80))));
        var early = Inputs(planUsed: 2, quota: 80) with { Now = PeriodStart.AddDays(5) };
        Assert.Empty(CustomerHealthRules.Evaluate(early).Reasons);
        Assert.Empty(CustomerHealthRules.Evaluate(Inputs(paid: false, subscription: null, planUsed: 0, quota: 0)).Reasons);
    }

    [Fact]
    public void Integracao_quebrada_e_erro_no_envio_pesam_pouco()
    {
        var h = CustomerHealthRules.Evaluate(Inputs(failingWebhooks: 2, sendErrors: 1));
        Assert.Equal(["webhook_failing", "send_errors"], Codes(h));
        Assert.Equal(85, h.Score);
        Assert.Equal(HealthLevels.Healthy, h.Level);
    }

    // ---------- Upgrade ----------

    private static UpsellResult Upsell(Plan plan, int planUsed = 0, int creditUsed = 0, int creditSends30 = 0, int sends30 = 0,
        int users = 1, int templates = 1) =>
        UpsellRules.Evaluate(new UpsellInputs(plan, planUsed, creditUsed, creditSends30, sends30, users, templates));

    [Fact]
    public void Perto_da_cota_sugere_o_plano_seguinte()
    {
        var r = Upsell(Plans.Essential, planUsed: 17);
        Assert.Equal("quota", Assert.Single(r.Signals).Code);
        Assert.Equal(Plans.ProfessionalId, r.SuggestedPlan!.Id);
        Assert.Empty(Upsell(Plans.Essential, planUsed: 10).Signals);
    }

    [Fact]
    public void Volume_alto_sugere_o_plano_que_comporta()
    {
        // Passou da cota do Essencial (20 + 70 com crédito): o Profissional (80) não basta, vai para o Empresa.
        var r = Upsell(Plans.Essential, planUsed: 20, creditUsed: 70);
        Assert.Equal(["quota", "overage"], r.Signals.Select(s => s.Code));
        Assert.Equal(Plans.BusinessId, r.SuggestedPlan!.Id);

        // No maior plano: sinal sem sugestão de plano.
        var top = Upsell(Plans.Business, planUsed: 250, creditUsed: 5);
        Assert.NotEmpty(top.Signals);
        Assert.Null(top.SuggestedPlan);
    }

    [Fact]
    public void Avulso_com_muitos_creditos_sugere_assinar()
    {
        var r = Upsell(Plans.PayAsYouGo, creditSends30: 12, sends30: 12);
        Assert.Equal("payg_volume", Assert.Single(r.Signals).Code);
        Assert.Equal(Plans.EssentialId, r.SuggestedPlan!.Id);
        Assert.Empty(Upsell(Plans.PayAsYouGo, creditSends30: 3, sends30: 3).Signals);
    }

    [Fact]
    public void Limite_de_usuarios_ou_templates()
    {
        var users = Upsell(Plans.Professional, planUsed: 10, users: 10);
        Assert.Equal("users_full", Assert.Single(users.Signals).Code);
        Assert.Equal(Plans.BusinessId, users.SuggestedPlan!.Id);

        var templates = Upsell(Plans.Essential, planUsed: 5, templates: 10);
        Assert.Equal("templates_full", Assert.Single(templates.Signals).Code);
        Assert.Equal(Plans.ProfessionalId, templates.SuggestedPlan!.Id);

        // Avulso com os 2 templates, mas sem enviar nada: ainda não é oportunidade.
        Assert.Empty(Upsell(Plans.PayAsYouGo, templates: 2).Signals);
        Assert.Equal("templates_full", Assert.Single(Upsell(Plans.PayAsYouGo, templates: 2, sends30: 1, creditSends30: 1).Signals).Code);
    }
}

using System.Globalization;
using Contratos.Domain.Billing;

namespace Contratos.Application.Platform;

public static class HealthLevels
{
    public const string Healthy = "healthy";
    public const string Attention = "attention";
    public const string Risk = "risk";
}

/// <param name="Points">Quanto este motivo tirou da nota.</param>
public sealed record HealthReason(string Code, string Text, int Points);

/// <summary>Nota de saúde da conta (0–100) com os motivos, e os envios que entraram na conta.</summary>
public sealed record TenantHealth(int Score, string Level, IReadOnlyList<HealthReason> Reasons, int Sends30, int SendsPrev30);

/// <param name="Sends30">Contratos enviados (uso, sem os estornados) nos últimos 30 dias.</param>
/// <param name="SendsPrev30">Nos 30 dias antes desses.</param>
/// <param name="PaidPlan">Plano com mensalidade (qualquer um menos o Avulso), pelo Stripe ou definido pela equipe.</param>
/// <param name="CancelAt">Cancelamento agendado de uma assinatura ainda viva.</param>
/// <param name="FailingWebhooks">Endpoints ativos (de produção) com entregas perdidas.</param>
/// <param name="SendErrors">Contratos em "Erro no envio".</param>
public sealed record HealthInputs(
    DateTimeOffset Now, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt,
    int Sends30, int SendsPrev30,
    bool PaidPlan, string? SubscriptionStatus, DateTimeOffset? CancelAt,
    int PlanUsed, int PlanQuota, DateTimeOffset PeriodStart, DateTimeOffset PeriodEnd,
    int FailingWebhooks, int SendErrors);

/// <summary>
/// Regras da nota de saúde. Começa em 100 e cada sinal de abandono tira pontos: acesso, queda nos envios,
/// pagamento, cancelamento agendado, plano subutilizado e integração quebrada. As faixas: 70+ saudável,
/// 40–69 atenção, abaixo de 40 risco. Pagamento pendente ou cancelamento agendado sozinhos já tiram de "saudável".
/// </summary>
public static class CustomerHealthRules
{
    public const int HealthyFrom = 70;
    public const int AttentionFrom = 40;
    /// <summary>Conta mais nova que isso não perde pontos por "nunca acessou" (ainda está no cadastro).</summary>
    public const int GraceDays = 3;
    /// <summary>Queda só conta com uma base mínima de envios no período anterior.</summary>
    public const int MinSendsForTrend = 3;

    private static readonly TimeSpan Brt = TimeSpan.FromHours(-3);

    public static TenantHealth Evaluate(HealthInputs i)
    {
        var reasons = new List<HealthReason>();
        var ageDays = (i.Now - i.CreatedAt).TotalDays;

        // Acesso: o sinal mais forte de abandono.
        if (i.LastSeenAt is not { } seen)
        {
            if (ageDays >= GraceDays)
                reasons.Add(new("never_seen", "Ninguém da conta acessou desde o cadastro", 40));
        }
        else
        {
            var days = (int)(i.Now - seen).TotalDays;
            if (days > 30)
                reasons.Add(new("inactive", $"Sem acesso há {days} dias", 40));
            else if (days > 14)
                reasons.Add(new("inactive", $"Sem acesso há {days} dias", 25));
            else if (days > 7)
                reasons.Add(new("inactive", $"Sem acesso há {days} dias", 10));
        }

        // Uso: queda forte, ou parado há um mês numa conta que já não é nova.
        if (i.SendsPrev30 >= MinSendsForTrend && i.Sends30 * 2 <= i.SendsPrev30)
        {
            var drop = (int)Math.Round(100.0 * (i.SendsPrev30 - i.Sends30) / i.SendsPrev30);
            reasons.Add(new("usage_drop",
                $"Envios caíram {drop}%: {i.Sends30} nos últimos 30 dias, {i.SendsPrev30} nos 30 anteriores", 20));
        }
        else if (i.Sends30 == 0 && ageDays > 30)
        {
            reasons.Add(new("no_sends", "Nenhum contrato enviado em 30 dias", 20));
        }

        if (i.SubscriptionStatus == "past_due")
            reasons.Add(new("past_due", "Pagamento pendente", 35));
        if (i.CancelAt is { } cancelAt)
            reasons.Add(new("cancel_scheduled",
                $"Cancelamento agendado para {cancelAt.ToOffset(Brt).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}", 35));

        // Paga e quase não usa: candidato a cancelar ou descer de plano. Só depois da metade do ciclo.
        var cycle = (i.PeriodEnd - i.PeriodStart).TotalSeconds;
        var elapsed = cycle <= 0 ? 0 : (i.Now - i.PeriodStart).TotalSeconds / cycle;
        if (i.PaidPlan && i.PlanQuota > 0 && elapsed >= 0.5 && i.PlanUsed < i.PlanQuota * 0.2)
            reasons.Add(new("underused", $"Usou só {i.PlanUsed} de {i.PlanQuota} contratos do plano neste ciclo", 10));

        if (i.FailingWebhooks > 0)
            reasons.Add(new("webhook_failing",
                i.FailingWebhooks == 1 ? "Webhook da integração falhando" : $"{i.FailingWebhooks} webhooks da integração falhando", 10));
        if (i.SendErrors > 0)
            reasons.Add(new("send_errors",
                i.SendErrors == 1 ? "1 contrato em \"Erro no envio\"" : $"{i.SendErrors} contratos em \"Erro no envio\"", 5));

        var score = Math.Clamp(100 - reasons.Sum(r => r.Points), 0, 100);
        return new TenantHealth(score, LevelOf(score),
            reasons.OrderByDescending(r => r.Points).ToList(), i.Sends30, i.SendsPrev30);
    }

    public static string LevelOf(int score) =>
        score >= HealthyFrom ? HealthLevels.Healthy : score >= AttentionFrom ? HealthLevels.Attention : HealthLevels.Risk;
}

public sealed record UpsellSignal(string Code, string Text);

/// <param name="CreditUsed">Contratos pagos com créditos avulsos neste ciclo.</param>
/// <param name="CreditSends30">Contratos pagos com créditos nos últimos 30 dias (o que pesa no Avulso).</param>
public sealed record UpsellInputs(
    Plan Plan, int PlanUsed, int CreditUsed, int CreditSends30, int Sends30, int UsersUsed, int TemplatesUsed);

/// <param name="SuggestedPlan">Plano que resolve os sinais; null quando já está no maior.</param>
public sealed record UpsellResult(IReadOnlyList<UpsellSignal> Signals, Plan? SuggestedPlan);

/// <summary>Sinais de que a conta cabe num plano maior: perto da cota, usando crédito avulso, no limite de usuários ou templates.</summary>
public static class UpsellRules
{
    /// <summary>A partir daqui da cota do ciclo, a conta está perto do limite.</summary>
    public const double QuotaWarn = 0.8;
    /// <summary>No Avulso, quantos contratos com créditos em 30 dias fazem um plano valer a pena.</summary>
    public const int AvulsoSends = 8;

    public static UpsellResult Evaluate(UpsellInputs i)
    {
        var plan = i.Plan;
        var paid = plan.Id != Plans.PayAsYouGoId;
        var signals = new List<UpsellSignal>();

        if (plan.ContractsPerPeriod > 0 && i.PlanUsed >= plan.ContractsPerPeriod * QuotaWarn)
            signals.Add(new("quota", $"Usou {i.PlanUsed} de {plan.ContractsPerPeriod} contratos do ciclo"));
        if (paid && i.CreditUsed > 0)
            signals.Add(new("overage", i.CreditUsed == 1
                ? "Passou da cota: 1 contrato com crédito avulso neste ciclo"
                : $"Passou da cota: {i.CreditUsed} contratos com créditos avulsos neste ciclo"));
        if (!paid && i.CreditSends30 >= AvulsoSends)
            signals.Add(new("payg_volume", $"Enviou {i.CreditSends30} contratos com créditos avulsos em 30 dias"));
        var usersFull = paid && plan.MaxUsers is { } maxUsers && i.UsersUsed >= maxUsers;
        if (usersFull)
            signals.Add(new("users_full", $"Todos os {plan.MaxUsers} usuários do plano em uso"));
        var templatesFull = plan.MaxTemplates is { } maxTemplates && i.TemplatesUsed >= maxTemplates && (paid || i.Sends30 > 0);
        if (templatesFull)
            signals.Add(new("templates_full", $"Limite de {plan.MaxTemplates} templates atingido"));

        if (signals.Count == 0)
            return new UpsellResult([], null);

        // O menor plano acima do atual que dá conta do volume e dos limites que estouraram.
        var volume = paid ? i.PlanUsed + i.CreditUsed : Math.Max(i.CreditSends30, i.Sends30);
        var above = Plans.All.Where(p => p.Id != Plans.PayAsYouGoId && p.MonthlyPrice > plan.MonthlyPrice).ToList();
        var fits = above.FirstOrDefault(p =>
            p.ContractsPerPeriod > volume
            && (!usersFull || p.MaxUsers is null || p.MaxUsers > i.UsersUsed)
            && (!templatesFull || p.MaxTemplates is null || p.MaxTemplates > i.TemplatesUsed));
        return new UpsellResult(signals, fits ?? above.LastOrDefault());
    }
}

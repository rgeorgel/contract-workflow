using Contratos.Application.Common;
using Contratos.Application.Feedback;
using Contratos.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Contratos.Infrastructure.Feedback;

/// <summary>Pesquisa de satisfação (NPS) e sugestões de melhoria, do lado do app.</summary>
internal sealed class FeedbackService(
    AppDbContext db, ICurrentTenant tenant, IOptions<FeedbackOptions> options, TimeProvider clock) : IFeedbackService
{
    private static readonly Error Impersonating =
        Error.Forbidden("Durante a sessão de suporte não dá para responder nem sugerir em nome do cliente.", "impersonating");

    public async Task<NpsPromptDto> NpsPromptAsync(bool impersonating, CancellationToken ct) =>
        new(!impersonating && await CanAskAsync(ct));

    public async Task<Result> AnswerNpsAsync(NpsAnswerRequest req, bool impersonating, CancellationToken ct)
    {
        if (impersonating)
            return Impersonating;
        var errors = new ValidationErrors();
        if (req.Score is not (>= 0 and <= 10))
            errors.Add("score", "Escolha uma nota de 0 a 10.");
        var comment = string.IsNullOrWhiteSpace(req.Comment) ? null : req.Comment.Trim();
        if (comment is { Length: > FeedbackLimits.NpsCommentMaxLength })
            errors.Add("comment", $"Use no máximo {FeedbackLimits.NpsCommentMaxLength} caracteres.");
        if (!errors.IsEmpty)
            return Error.Validation(errors);

        var now = clock.GetUtcNow();
        var since = now.AddDays(-options.Value.NpsIntervalDays);
        var userId = tenant.RequireUserId();
        if (await db.NpsResponses.AnyAsync(r => r.UserId == userId && r.Score != null && r.CreatedAt > since, ct))
            return Error.Conflict("Você já respondeu a pesquisa há pouco tempo. Obrigado!", "already_answered");

        db.NpsResponses.Add(new NpsResponse
        {
            OrganizationId = tenant.RequireOrganizationId(), UserId = userId, Score = req.Score, Comment = comment, CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }

    public async Task<Result> DismissNpsAsync(bool impersonating, CancellationToken ct)
    {
        if (impersonating)
            return Impersonating;
        // Fechar de novo (outra aba aberta) não precisa de outra linha: a última já adia a próxima pergunta.
        if (!await CanAskAsync(ct))
            return Result.Ok();
        db.NpsResponses.Add(new NpsResponse
        {
            OrganizationId = tenant.RequireOrganizationId(), UserId = tenant.RequireUserId(), CreatedAt = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }

    public async Task<Result<SuggestionCreatedDto>> SuggestAsync(SuggestionRequest req, bool impersonating, CancellationToken ct)
    {
        if (impersonating)
            return Impersonating;
        var text = req.Text?.Trim() ?? "";
        if (text.Length < FeedbackLimits.SuggestionMinLength)
            return Error.Validation("text", "Conte um pouco mais sobre a sua ideia.");
        if (text.Length > FeedbackLimits.SuggestionMaxLength)
            return Error.Validation("text", $"Use no máximo {FeedbackLimits.SuggestionMaxLength} caracteres.");

        var now = clock.GetUtcNow();
        var userId = tenant.RequireUserId();
        var dayAgo = now.AddDays(-1);
        if (await db.Suggestions.CountAsync(s => s.UserId == userId && s.CreatedAt > dayAgo, ct) >= FeedbackLimits.SuggestionsPerDay)
            return Error.Conflict("Você já mandou muitas sugestões hoje. Tente de novo amanhã.", "too_many_suggestions");

        var suggestion = new Suggestion
        {
            OrganizationId = tenant.RequireOrganizationId(), UserId = userId, Text = text, Page = CleanPage(req.Page),
            CreatedAt = now, UpdatedAt = now,
        };
        db.Suggestions.Add(suggestion);
        await db.SaveChangesAsync(ct);
        return new SuggestionCreatedDto(suggestion.Id);
    }

    /// <summary>Só o caminho de uma tela do app (sem query string, que pode ter busca ou ids).</summary>
    private static string? CleanPage(string? page)
    {
        if (string.IsNullOrWhiteSpace(page))
            return null;
        var path = page.Trim().Split('?', '#')[0];
        return path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal) && path.Length <= FeedbackLimits.PageMaxLength
            ? path : null;
    }

    /// <summary>
    /// Conta com tempo suficiente, sem resposta no intervalo e sem "Agora não" recente. Usuário desativado
    /// nem chega aqui (o login cai).
    /// </summary>
    private async Task<bool> CanAskAsync(CancellationToken ct)
    {
        if (tenant.UserId is not { } userId)
            return false;
        var o = options.Value;
        var now = clock.GetUtcNow();
        var createdAt = await db.Users.Where(u => u.Id == userId).Select(u => (DateTimeOffset?)u.CreatedAt).FirstOrDefaultAsync(ct);
        if (createdAt is null || createdAt > now.AddDays(-o.NpsFirstAskAfterDays))
            return false;

        var answeredSince = now.AddDays(-o.NpsIntervalDays);
        var dismissedSince = now.AddDays(-o.NpsSnoozeDays);
        return !await db.NpsResponses.AnyAsync(r => r.UserId == userId
            && (r.Score != null ? r.CreatedAt > answeredSince : r.CreatedAt > dismissedSince), ct);
    }
}

using Contratos.Application.Common;

namespace Contratos.Application.Feedback;

/// <summary>Se a pesquisa de satisfação (NPS) deve aparecer agora para quem está logado.</summary>
public sealed record NpsPromptDto(bool Ask);

/// <param name="Score">De 0 (não recomendaria) a 10 (recomendaria com certeza).</param>
public sealed record NpsAnswerRequest(int? Score, string? Comment);

/// <param name="Page">Caminho da tela em que a pessoa estava (ex.: <c>/contracts.html</c>), para dar contexto.</param>
public sealed record SuggestionRequest(string? Text, string? Page);

public sealed record SuggestionCreatedDto(Guid Id);

/// <summary>Uso de uma funcionalidade que só a tela percebe (ex.: a busca rápida).</summary>
public sealed record UsageEventRequest(string? Feature);

public static class FeedbackLimits
{
    public const int NpsCommentMaxLength = 1000;
    public const int SuggestionMinLength = 5;
    public const int SuggestionMaxLength = 2000;
    public const int PageMaxLength = 200;
    /// <summary>Sugestões por pessoa por dia: evita spam, sobra para quem tem muito a dizer.</summary>
    public const int SuggestionsPerDay = 10;
}

/// <summary>
/// Pesquisa de satisfação e sugestões, do lado do app. Nada disso vale durante o "Entrar como":
/// a equipe não responde nem sugere em nome do cliente.
/// </summary>
public interface IFeedbackService
{
    Task<NpsPromptDto> NpsPromptAsync(bool impersonating, CancellationToken ct);
    Task<Result> AnswerNpsAsync(NpsAnswerRequest req, bool impersonating, CancellationToken ct);
    /// <summary>"Agora não": pergunta de novo depois de um tempo.</summary>
    Task<Result> DismissNpsAsync(bool impersonating, CancellationToken ct);
    Task<Result<SuggestionCreatedDto>> SuggestAsync(SuggestionRequest req, bool impersonating, CancellationToken ct);
}

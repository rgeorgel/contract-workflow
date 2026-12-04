using Contratos.Domain.Contracts;

namespace Contratos.Tests.Domain;

public sealed class NoteMentionsTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid AnaPaula = Guid.NewGuid();
    private static readonly Guid Joao = Guid.NewGuid();
    private static readonly (Guid, string)[] Team = [(Ana, "Ana"), (AnaPaula, "Ana Paula"), (Joao, "João Silva")];

    [Theory]
    [InlineData("@Ana Paula, confere?", "AnaPaula")]
    [InlineData("@Ana, confere?", "Ana")]
    [InlineData("oi @ana", "Ana")]
    [InlineData("@JOÃO SILVA e @Ana Paula", "Joao,AnaPaula")]
    [InlineData("(@João Silva)", "Joao")]
    [InlineData("@Ana @Ana de novo", "Ana")]
    public void Finds_the_longest_name_after_the_at(string text, string expected)
    {
        var ids = new Dictionary<string, Guid> { ["Ana"] = Ana, ["AnaPaula"] = AnaPaula, ["Joao"] = Joao };
        Assert.Equal(expected.Split(',').Select(k => ids[k]), ContractNote.FindMentions(text, Team));
    }

    [Theory]
    [InlineData("escreva para ana@empresa.com")]
    [InlineData("@Anabela")]
    [InlineData("@João")]
    [InlineData("sem menção")]
    [InlineData("@")]
    public void Ignores_emails_partial_names_and_strangers(string text) =>
        Assert.Empty(ContractNote.FindMentions(text, Team));
}

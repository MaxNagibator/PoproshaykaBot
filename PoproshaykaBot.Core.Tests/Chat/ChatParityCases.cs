namespace PoproshaykaBot.Core.Tests.Chat;

internal static class ChatParityCases
{
    public static IEnumerable<string[]> Messages()
    {
        yield return ["контроль", "стоп-слово", "обычный текст"];
        yield return ["повтор", "повтор", "повтор"];
    }
}

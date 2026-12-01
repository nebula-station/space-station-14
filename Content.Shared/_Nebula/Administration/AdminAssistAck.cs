// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Content.Shared._Nebula.Administration;

public static class AdminAssistAck
{
    private const int MaxWords = 5;

    private static readonly HashSet<string> Words = new()
    {
        "спасибо", "спс", "спасиб", "пасиб", "пасиба", "пасибо", "благодарю", "благодарствую", "thanks", "thx", "ty",
        "понял", "поняла", "понятно", "пон", "ок", "окей", "окай", "ладно", "хорошо", "ясно", "угу", "ага", "принял",
        "принято", "круто", "отлично", "супер", "ясненько",
        "большое", "вам", "тебе", "вас", "за", "помощь", "ответ", "и", "все", "всё", "тогда", "теперь",
    };

    public static bool IsAck(string text)
    {
        var count = 0;
        var anyAck = false;
        foreach (var word in text.Split(
                     new[] { ' ', '\t', '\n', '.', ',', '!', '?', ')', '(', ':', ';', '-', '"', '~' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (++count > MaxWords || !Words.Contains(word.ToLowerInvariant()))
                return false;

            anyAck |= word.Length > 2 || word.Equals("ок", StringComparison.OrdinalIgnoreCase);
        }

        return anyAck;
    }
}

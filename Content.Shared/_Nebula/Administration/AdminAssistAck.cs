// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Content.Shared._Nebula.Administration;

public static class AdminAssistAck
{
    private const int MaxWords = 5;

    private static readonly HashSet<string> Acks = new()
    {
        "спасибо", "спс", "спасиб", "пасиб", "пасиба", "пасибо", "благодарю", "благодарствую", "thanks", "thx", "ty",
        "понял", "поняла", "понятно", "пон", "ок", "окей", "окай", "ладно", "хорошо", "ясно", "угу", "ага", "принял",
        "принято", "круто", "отлично", "супер", "ясненько",
    };

    private static readonly HashSet<string> Fillers = new()
    {
        "большое", "вам", "тебе", "вас", "за", "помощь", "ответ", "и", "все", "всё", "тогда", "теперь", "ну",
    };

    public static bool IsAck(string text)
    {
        if (text.Contains('?'))
            return false;

        var count = 0;
        var anyAck = false;
        foreach (var word in text.Split(
                     new[] { ' ', '\t', '\n', '.', ',', '!', '?', ')', '(', ':', ';', '-', '"', '~' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var lower = word.ToLowerInvariant();
            var ack = Acks.Contains(lower);
            if (++count > MaxWords || !ack && !Fillers.Contains(lower))
                return false;

            anyAck |= ack;
        }

        return anyAck;
    }
}

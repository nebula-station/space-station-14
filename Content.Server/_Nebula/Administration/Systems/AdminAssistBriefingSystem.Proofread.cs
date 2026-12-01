// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Content.Shared._Nebula.Administration;
using Content.Shared._Nebula.CCVar;
using Content.Shared.Administration;
using Robust.Shared.Enums;

namespace Content.Server._Nebula.Administration.Systems;

public sealed partial class AdminAssistBriefingSystem
{
    private const int MaxProofreadLength = 1000;

    private static readonly HttpClient ProofreadHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private async void OnProofread(AdminAssistProofreadRequestEvent msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!_enabled
            || _admin.GetAdminData(session) is not { } data
            || !data.HasFlag(AdminFlags.Adminhelp)
            || string.IsNullOrWhiteSpace(msg.Text)
            || msg.Text.Length > MaxProofreadLength)
            return;

        if (!TakeClick(session))
        {
            RaiseNetworkEvent(new AdminAssistProofreadResultEvent(msg.Channel, msg.Text, null, 0, 0, false, null), session);
            return;
        }

        var answer = await AskProofread(session.UserId.ToString(), Punctuate(msg.Text));
        if (answer?.Text is { } fixedText)
            answer.Text = Punctuate(fixedText);
        if (session.Status != SessionStatus.InGame && session.Status != SessionStatus.Connected)
            return;

        RaiseNetworkEvent(new AdminAssistProofreadResultEvent(
            msg.Channel,
            msg.Text,
            answer?.Text,
            answer?.Words ?? 0,
            answer?.Marks ?? 0,
            answer?.UsedModel ?? false,
            answer?.Layout), session);
    }

    private string Punctuate(string text)
    {
        text = text.Trim();
        if (!text.Any(c => c is >= 'а' and <= 'я' or >= 'А' and <= 'Я' or 'ё' or 'Ё'))
            return text;

        var words = text.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
        if (!IsLink(words[0]))
            text = _chatSystem.SanitizeMessageCapital(text);
        if (!IsLink(words[^1]))
            text = _chatSystem.SanitizeMessagePeriod(text);
        return text;
    }

    private static bool IsLink(string word)
    {
        return word.StartsWith('/') || word.Contains("://");
    }

    private async System.Threading.Tasks.Task<ProofreadAnswer?> AskProofread(string admin, string text)
    {
        var port = _config.GetCVar(NCCVars.AdminAssistHttpPort);
        var token = _config.GetCVar(NCCVars.AdminAssistHttpToken);
        if (port == 0 || token == string.Empty)
            return null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/proofread");
            request.Headers.Authorization = new AuthenticationHeaderValue("SS14Token", token);
            var body = JsonSerializer.Serialize(new { admin, text });
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var response = await ProofreadHttp.SendAsync(request);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<ProofreadAnswer>()
                : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            _sawmill.Warning($"The Admin Assist sidecar could not proofread a message: {e.Message}");
            return null;
        }
    }

    private sealed class ProofreadAnswer
    {
        [JsonPropertyName("text")] public string? Text { get; set; }
        [JsonPropertyName("words")] public int Words { get; set; }
        [JsonPropertyName("marks")] public int Marks { get; set; }
        [JsonPropertyName("used_model")] public bool UsedModel { get; set; }
        [JsonPropertyName("layout")] public string? Layout { get; set; }
    }
}

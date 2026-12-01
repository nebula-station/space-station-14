// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Content.Shared._Nebula.Administration;
using Content.Shared._Nebula.CCVar;
using Content.Shared.Administration;
using Robust.Shared.Player;
using Robust.Shared.Network;

namespace Content.Server._Nebula.Administration.Systems;

public sealed partial class AdminAssistBriefingSystem
{
    private const int TipMessages = 3;
    private const int TipCallsPerHour = 30;
    private const int TipChars = 600;

    private static readonly TimeSpan TipCooldown = TimeSpan.FromMinutes(2);
    private static readonly HttpClient TipHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly HashSet<string> Tips = new() { "mechanics", "complaint", "whoami", "bug" };
    private static readonly JsonSerializerOptions TipJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<NetUserId, List<string>> _tipTexts = new();
    private readonly Dictionary<NetUserId, TimeSpan> _nextTip = new();
    private readonly Dictionary<NetUserId, HashSet<string>> _tipsWanted = new();
    private readonly Queue<TimeSpan> _tipCalls = new();

    private void OnTipsWanted(AdminAssistTipsWantedEvent msg, EntitySessionEventArgs args)
    {
        if (_admin.GetAdminData(args.SenderSession) is not { } data || !data.HasFlag(AdminFlags.Adminhelp))
            return;

        _tipsWanted[args.SenderSession.UserId] = msg.Tips.Where(Tips.Contains).ToHashSet();
    }

    private List<ICommonSession> TipAdmins(string? tip = null)
    {
        return AHelpAdmins()
            .Where(a => _tipsWanted.TryGetValue(a.UserId, out var wanted) && (tip == null ? wanted.Count > 0 : wanted.Contains(tip)))
            .ToList();
    }

    private async void RequestTip(NetUserId channel, string text)
    {
        if (!_config.GetCVar(NCCVars.AdminAssistTips) || TipAdmins().Count == 0)
            return;

        if (!_tipTexts.TryGetValue(channel, out var texts))
            _tipTexts[channel] = texts = new List<string>();
        texts.Add(text.Length > TipChars ? text[..TipChars] : text);
        if (texts.Count > TipMessages)
            texts.RemoveAt(0);

        var now = _timing.RealTime;
        if (_nextTip.TryGetValue(channel, out var next) && now < next)
            return;

        var port = _config.GetCVar(NCCVars.AdminAssistHttpPort);
        var token = _config.GetCVar(NCCVars.AdminAssistHttpToken);
        if (port == 0 || token == string.Empty)
            return;

        while (_tipCalls.Count > 0 && now - _tipCalls.Peek() > TimeSpan.FromHours(1))
            _tipCalls.Dequeue();
        if (_tipCalls.Count >= TipCallsPerHour)
            return;

        _tipCalls.Enqueue(now);
        _nextTip[channel] = now + TipCooldown;
        string? tip;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/tip");
            request.Headers.Authorization = new AuthenticationHeaderValue("SS14Token", token);
            request.Content = new StringContent(JsonSerializer.Serialize(new { texts = texts.ToList() }, TipJson), System.Text.Encoding.UTF8, "application/json");
            using var response = await TipHttp.SendAsync(request);
            tip = response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<TipAnswer>())?.Tip : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            return;
        }

        if (tip == null || !Tips.Contains(tip))
            return;

        var shown = new AdminAssistTipEvent(channel, tip);
        foreach (var admin in TipAdmins(tip))
        {
            RaiseNetworkEvent(shown, admin);
        }
    }

    private sealed class TipAnswer
    {
        [JsonPropertyName("tip")] public string? Tip { get; set; }
    }
}

// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Client.UserInterface.Systems.Bwoink;
using Content.Shared._Nebula.Administration;
using Content.Shared._Nebula.CCVar;
using Robust.Shared.Network;

namespace Content.Client._Nebula.Administration;

public sealed partial class AdminAssistBriefingSystem
{
    private const int TipShows = 3;

    private static readonly TimeSpan ReminderEvery = TimeSpan.FromMinutes(20);

    private static readonly string[] AiTips = { "mechanics", "complaint", "whoami", "bug" };

    private static readonly string[] Reminders =
    {
        "draft", "proofread", "ask", "cite", "refresh", "vote", "quick",
    };

    private TimeSpan _nextReminder;

    private void InitializeTips()
    {
        SubscribeNetworkEvent<AdminAssistTipEvent>(OnTip);
        SubscribeNetworkEvent<AdminAssistTipsAskEvent>(_ => SendWantedTips());
        Subs.CVar(_cfg, NCCVars.AdminAssistTipsShown, _ => SendWantedTips());
    }

    private void SendWantedTips()
    {
        if (!_admin.IsActive())
            return;

        var seen = SeenTips();
        var wanted = _cfg.GetCVar(NCCVars.AdminAssistTipsShown)
            ? AiTips.Where(t => seen.GetValueOrDefault(t) < TipShows).ToList()
            : new List<string>();
        RaiseNetworkEvent(new AdminAssistTipsWantedEvent(wanted));
    }

    private void OnTip(AdminAssistTipEvent msg)
    {
        if (_ui.GetUIController<AHelpUIController>().UIHelper is AdminAHelpUIHandler helper)
            ShowTip(helper, msg.Channel, msg.Tip);
    }

    private void TryReminder(NetUserId channel)
    {
        if (_timing.RealTime < _nextReminder
            || _ui.GetUIController<AHelpUIController>().UIHelper is not AdminAHelpUIHandler { IsOpen: true } helper)
            return;

        var seen = SeenTips();
        if (Reminders.FirstOrDefault(r => seen.GetValueOrDefault(r) < TipShows) is not { } tip)
            return;

        if (ShowTip(helper, channel, tip))
            _nextReminder = _timing.RealTime + ReminderEvery;
    }

    private bool ShowTip(AdminAHelpUIHandler helper, NetUserId channel, string tip)
    {
        if (!_cfg.GetCVar(NCCVars.AdminAssistTipsShown) || !Loc.TryGetString($"admin-assist-tip-{tip}", out var text))
            return false;

        var seen = SeenTips();
        if (seen.GetValueOrDefault(tip) >= TipShows)
            return false;

        helper.EnsurePanel(channel).AddAdminAssistTip(text);
        seen[tip] = seen.GetValueOrDefault(tip) + 1;
        _cfg.SetCVar(NCCVars.AdminAssistTipsSeen, string.Join(',', seen.Select(p => $"{p.Key}:{p.Value}")));
        if (AiTips.Contains(tip))
            SendWantedTips();
        return true;
    }

    private Dictionary<string, int> SeenTips()
    {
        var seen = new Dictionary<string, int>();
        foreach (var part in _cfg.GetCVar(NCCVars.AdminAssistTipsSeen).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split(':');
            if (pair.Length == 2 && int.TryParse(pair[1], out var count))
                seen[pair[0]] = count;
        }

        return seen;
    }
}

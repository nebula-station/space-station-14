// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Client.Administration.Managers;
using Content.Client.Administration.Systems;
using Content.Client.Administration.UI.Bwoink;
using Content.Client.Administration.UI.CustomControls;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.Systems.Bwoink;
using Content.Shared._Nebula.Administration;
using Content.Shared._Nebula.CCVar;
using Content.Shared.Administration;
using Robust.Client.Console;
using Robust.Client.Player;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;
using Robust.Shared.Network;
using Robust.Shared.Timing;

namespace Content.Client._Nebula.Administration;

public sealed partial class AdminAssistBriefingSystem : EntitySystem
{
    [Dependency] private IUserInterfaceManager _ui = default!;
    [Dependency] private IClientAdminManager _admin = default!;
    [Dependency] private IClientConsoleHost _console = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPlayerManager _player = default!;
    [Dependency] private AdminSystem _adminSystem = default!;

    private static readonly TimeSpan NoteDraftTimeout = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan JobLostAfter = TimeSpan.FromSeconds(90);

    private readonly Dictionary<NetUserId, AdminAssistBriefingEvent> _briefings = new();
    private readonly HashSet<long> _voted = new();
    private Dictionary<NetUserId, AdminAssistClaim> _claims = new();
    private readonly HashSet<long> _closed = new();
    private readonly Dictionary<NetUserId, (AdminAssistJobEvent Job, TimeSpan At)> _jobs = new();
    private readonly HashSet<NetUserId> _lost = new();
    private readonly List<AdminAssistJobLine> _lines = new();
    private readonly Dictionary<NetUserId, int> _newer = new();
    private readonly Dictionary<NetUserId, long> _dismissed = new();
    private readonly Dictionary<NetUserId, long> _drafted = new();
    private BwoinkSystem? _bwoink;

    private IAHelpUIHandler? _shownIn;

    private BwoinkControl? _listShownIn;

    private Comparison<PlayerInfo>? _listOrder;

    private Comparison<PlayerInfo>? _channelComparison;

    private (string Username, string Draft, TimeSpan Until)? _noteDraft;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeNetworkEvent<AdminAssistBriefingEvent>(OnBriefing);
        SubscribeNetworkEvent<AdminAssistClaimsEvent>(OnClaims);
        SubscribeNetworkEvent<AdminAssistTimelineEvent>(OnTimeline);
        SubscribeNetworkEvent<AdminAssistTicketClosedEvent>(OnTicketClosed);
        SubscribeNetworkEvent<AdminAssistJobEvent>(OnJob);
        SubscribeNetworkEvent<AdminAssistProofreadResultEvent>(OnProofreadResult);
        _bwoink = EntityManager.System<BwoinkSystem>();
        _bwoink.OnBwoinkTextMessageRecieved += OnBwoink;
        InitializeDesk();
        InitializeTips();
        Subs.CVar(_cfg, NCCVars.AdminAssistTicketsUi, _ => TicketsUiChanged());
        _adminSystem.PlayerListChanged += OnPlayerListChanged;
    }

    public override void Shutdown()
    {
        base.Shutdown();

        _adminSystem.PlayerListChanged -= OnPlayerListChanged;
        if (_bwoink != null)
            _bwoink.OnBwoinkTextMessageRecieved -= OnBwoink;
        var list = _listShownIn?.ChannelSelector;
        UnhookChannelList();
        _shownIn = null;
        if (list is { Disposed: false })
            list.PopulateList();
    }

    private void OnPlayerListChanged(List<PlayerInfo> players)
    {
        foreach (var briefing in _briefings.Values)
        {
            if (FindControl(briefing.Channel) is { } control)
                control.SetPlayers(players);
        }
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);

        var helper = _ui.GetUIController<AHelpUIController>().UIHelper;
        if (helper != _shownIn)
        {
            _shownIn = helper;
            foreach (var briefing in _briefings.Values)
            {
                Show(briefing);
            }
        }

        if (helper is AdminAHelpUIHandler { Control: { Disposed: false } bwoink })
        {
            if (bwoink != _listShownIn)
                HookChannelList(bwoink);
        }
        else
        {
            UnhookChannelList();
        }

        UpdateDesk(helper as AdminAHelpUIHandler);

        foreach (var (channel, (job, at)) in _jobs)
        {
            if (AdminAssistJobLine.IsRunning(job.State) && _timing.RealTime - at >= JobLostAfter && _lost.Add(channel))
                ShowJob(channel);
        }
    }

    private void HookChannelList(BwoinkControl bwoink)
    {
        UnhookChannelList();
        _listShownIn = bwoink;
        var list = bwoink.ChannelSelector;
        _listOrder = list.Comparison;
        _channelComparison ??= CompareChannels;
        list.Comparison = _channelComparison;
        list.PlayerListContainer.GenerateItem += AddStripe;
        list.OnSelectionChanged += OnChannelSelected;
        list.PopulateList();
    }

    private void UnhookChannelList()
    {
        if (_listShownIn is not { } bwoink)
            return;

        var list = bwoink.ChannelSelector;
        if (ReferenceEquals(list.Comparison, _channelComparison))
            list.Comparison = _listOrder;
        list.PlayerListContainer.GenerateItem -= AddStripe;
        list.OnSelectionChanged -= OnChannelSelected;
        _listShownIn = null;
        _listOrder = null;
    }

    private int CompareChannels(PlayerInfo a, PlayerInfo b)
    {
        if (a.IsPinned != b.IsPinned)
            return a.IsPinned ? -1 : 1;

        var urgent = IsUrgent(b.SessionId).CompareTo(IsUrgent(a.SessionId));
        if (urgent != 0)
            return urgent;

        var aWaits = _waiting.TryGetValue(a.SessionId, out var aSince);
        var bWaits = _waiting.TryGetValue(b.SessionId, out var bSince);
        if (aWaits != bWaits)
            return aWaits ? -1 : 1;
        if (aWaits && aSince != bSince)
            return aSince.CompareTo(bSince);

        var rank = ListRank(a.SessionId).CompareTo(ListRank(b.SessionId));
        if (rank != 0)
            return rank;

        return _listOrder?.Invoke(a, b) ?? 0;
    }

    private void AddStripe(ListData data, ListContainerButton button)
    {
        if (data is not PlayerListData { Info: var info }
            || button.ChildCount == 0
            || button.GetChild(0) is not PlayerListEntry entry)
            return;

        if (Chip(info.SessionId) is { } chip)
            entry.AddChild(chip);

        if (_waiting.TryGetValue(info.SessionId, out var since))
            entry.AddChild(new AdminAssistWaitLabel(_timing, since));

        if (OpenTicket(info.SessionId) is { } briefing)
        {
            var claim = TicketsUi ? _claims.GetValueOrDefault(info.SessionId) : null;
            var stripe = AdminAssistPriority.Stripe(briefing.Priority, claim?.AdminName);
            entry.AddChild(stripe);
            stripe.SetPositionInParent(0);
        }
    }

    private bool IsUrgent(NetUserId channel)
    {
        return _jobs.TryGetValue(channel, out var entry)
               && entry.Job.Kind == "urgent"
               && _waiting.ContainsKey(channel);
    }

    private Control? Chip(NetUserId channel)
    {
        if (!_jobs.TryGetValue(channel, out var entry) || !entry.Job.Automatic)
            return null;

        var kind = AdminAssistPriority.KindText(entry.Job.Kind);
        if (entry.Job.State == AdminAssistJobState.Done)
            return AdminAssistPriority.Chip(Loc.GetString("admin-assist-chip-ready"), kind);

        return kind.Length > 0 ? AdminAssistPriority.Chip(kind, entry.Job.Detail) : null;
    }

    private bool TicketsUi => _cfg.GetCVar(NCCVars.AdminAssistTicketsUi);

    private void OnChannelSelected(PlayerInfo? selected)
    {
        if (selected == null)
            return;

        EnsureJobLine(selected.SessionId);
        DeskChannelSelected(selected.SessionId);
    }

    private void RefreshChannelList()
    {
        if (_listShownIn is { Disposed: false } bwoink)
            bwoink.ChannelSelector.PopulateList();
    }

    private AdminAssistBriefingEvent? CurrentBriefing(NetUserId channel)
    {
        if (!_briefings.TryGetValue(channel, out var briefing))
            return null;

        return briefing.RoundNumber == _briefings.Values.Max(b => b.RoundNumber) ? briefing : null;
    }

    private AdminAssistBriefingEvent? OpenTicket(NetUserId channel)
    {
        return CurrentBriefing(channel) is { } briefing && !_closed.Contains(briefing.SummaryId) ? briefing : null;
    }

    private int ListRank(NetUserId channel)
    {
        return OpenTicket(channel) is { } briefing
            ? AdminAssistPriority.Rank(briefing.Priority)
            : AdminAssistPriority.NoTicket;
    }

    private void OnBriefing(AdminAssistBriefingEvent msg)
    {
        if (_briefings.TryGetValue(msg.Channel, out var current) && current.SummaryId > msg.SummaryId)
            return;

        _briefings[msg.Channel] = msg;
        _newer[msg.Channel] = msg.NewerMessages;
        if (msg.Voted)
            _voted.Add(msg.SummaryId);
        Show(msg);
        RefreshChannelList();
    }

    private void OnTicketClosed(AdminAssistTicketClosedEvent msg)
    {
        if (!_briefings.TryGetValue(msg.Channel, out var briefing) || briefing.SummaryId > msg.SummaryId)
            return;

        _claims.Remove(msg.Channel);
        _closed.Add(briefing.SummaryId);
        _cards.RemoveAll(c => c.Channel == msg.Channel);
        FindControl(msg.Channel)?.SetExpanded(false);
        if (_ui.GetUIController<AHelpUIController>().UIHelper is AdminAHelpUIHandler helper)
            helper.EnsurePanel(msg.Channel).AddAdminAssistNote(Loc.GetString("admin-assist-ticket-closed", ("admin", msg.AdminName)));

        RefreshChannelList();
    }

    private void TicketsUiChanged()
    {
        foreach (var briefing in _briefings.Values)
        {
            Show(briefing);
        }

        RefreshChannelList();
    }

    private AdminAssistJobLine? EnsureJobLine(NetUserId channel)
    {
        if (!_cfg.GetCVar(NCCVars.AdminAssistInGameBriefings)
            || _ui.GetUIController<AHelpUIController>().UIHelper is not AdminAHelpUIHandler helper)
            return null;

        var panel = helper.EnsurePanel(channel);
        panel.InitAdminAssist(this, channel);
        var area = panel.AdminAssistArea;
        if (area.Children.OfType<AdminAssistJobLine>().FirstOrDefault() is { } existing)
            return existing;

        var line = new AdminAssistJobLine(channel);
        line.OnRequest += id => RaiseNetworkEvent(new AdminAssistRequestBriefingEvent(id));
        line.OnStop += id => RaiseNetworkEvent(new AdminAssistStopEvent(id));
        line.OnQuickReply += InsertQuickReply;
        line.SetQuickReplies(_quickReplies);
        _lines.RemoveAll(l => l.Disposed);
        _lines.Add(line);
        line.OnHint += (id, text) => RaiseNetworkEvent(new AdminAssistHintEvent(id, text));
        area.AddChild(line);
        line.SetPositionInParent(area.GetChild(0) is AdminAssistFactsStrip ? 1 : 0);
        UpdateJobLine(line);
        return line;
    }

    private void UpdateJobLine(AdminAssistJobLine line)
    {
        var job = _jobs.TryGetValue(line.Channel, out var entry) ? entry.Job : null;
        line.SetHasBriefing(CurrentBriefing(line.Channel) != null);
        line.SetNewer(_newer.GetValueOrDefault(line.Channel));
        line.SetJob(job, _lost.Contains(line.Channel));
    }

    private void ShowJob(NetUserId channel)
    {
        if (EnsureJobLine(channel) is { } line)
            UpdateJobLine(line);
    }

    private void OnJob(AdminAssistJobEvent msg)
    {
        var fresh = !_jobs.TryGetValue(msg.Channel, out var last) || !AdminAssistJobLine.IsRunning(last.Job.State);
        _jobs[msg.Channel] = (msg, _timing.RealTime);
        _lost.Remove(msg.Channel);
        ShowJob(msg.Channel);
        if (fresh
            && msg.State == AdminAssistJobState.Queued
            && msg.AdminName != null
            && _ui.GetUIController<AHelpUIController>().UIHelper is AdminAHelpUIHandler helper)
            helper.EnsurePanel(msg.Channel).AddAdminAssistNote(AdminAssistJobLine.Text(msg, false));

        if (msg.Automatic)
            RefreshChannelList();
    }

    private void OnBwoink(object? sender, SharedBwoinkSystem.BwoinkTextMessage message)
    {
        TrackWaiting(message);
        if (message.TrueSender != message.UserId || !_briefings.ContainsKey(message.UserId) || message.TrueSender == Me() || AdminAssistAck.IsAck(message.Text))
            return;

        _newer[message.UserId] = _newer.GetValueOrDefault(message.UserId) + 1;
        ShowJob(message.UserId);
    }

    private void OnTimeline(AdminAssistTimelineEvent msg)
    {
        foreach (var briefing in _briefings.Values)
        {
            if (briefing.SummaryId == msg.SummaryId
                && FindControl(briefing.Channel) is { } control
                && control.SummaryId == msg.SummaryId)
                control.SetTimeline(msg.Entries);
        }
    }

    private void OnClaims(AdminAssistClaimsEvent msg)
    {
        _claims = msg.Claims;
        foreach (var briefing in _briefings.Values)
        {
            FindControl(briefing.Channel)?.SetClaim(_claims.GetValueOrDefault(briefing.Channel), Me());
        }

        RefreshChannelList();
    }

    private NetUserId Me()
    {
        return _player.LocalSession?.UserId ?? default;
    }

    private void Claim(NetUserId channel, bool take)
    {
        RaiseNetworkEvent(new AdminAssistClaimEvent(channel, take));
    }

    private void Show(AdminAssistBriefingEvent briefing)
    {
        if (_ui.GetUIController<AHelpUIController>().UIHelper is not AdminAHelpUIHandler helper)
            return;

        ShowJob(briefing.Channel);
        var area = helper.EnsurePanel(briefing.Channel).AdminAssistArea;
        if (FindControl(briefing.Channel) is not { } control)
        {
            control = new AdminAssistBriefingControl();
            control.OnVote += Vote;
            control.OnReply += Reply;
            control.OnTicketLogs += id => RaiseNetworkEvent(new AdminAssistOpenTicketLogsEvent(id));
            control.OnTimeline += id => RaiseNetworkEvent(new AdminAssistTimelineRequestEvent(id));
            control.OnFollow += player => _console.ExecuteCommand($"follow \"{player.NetEntity}\"");
            control.OnNote += OpenNote;
            control.OnClaim += Claim;
            control.OnDismiss += Dismiss;
            control.OnClose += channel => RaiseNetworkEvent(new AdminAssistCloseTicketEvent(channel));
            control.OnAct += Act;
            control.OnAsk += Ask;
            control.OnStep += OpenStep;
            control.CanAct = CanAct;
            area.AddChild(control);
        }

        control.CanLogs = _admin.HasFlag(AdminFlags.Logs);
        control.CanNotes = _admin.HasFlag(AdminFlags.ViewNotes);
        control.CanFollow = _admin.CanCommand("follow");
        control.CanPlayerPanel = _admin.CanCommand("playerpanel");
        control.SetBriefing(briefing, _voted.Contains(briefing.SummaryId));
        control.SetPlayers(_adminSystem.PlayerList);
        control.SetClaim(_claims.GetValueOrDefault(briefing.Channel), Me());
        control.TicketsUi = TicketsUi;
        control.Visible = !_dismissed.TryGetValue(briefing.Channel, out var dismissed) || dismissed < briefing.SummaryId;
        control.SetAsks(_asks.GetValueOrDefault(briefing.SummaryId) ?? new());
        TryAutoDraft(briefing.Channel);
    }

    public void TryAutoDraft(NetUserId channel)
    {
        if (!_briefings.TryGetValue(channel, out var briefing)
            || briefing.Data.Draft is not { } draft
            || _drafted.GetValueOrDefault(channel) >= briefing.SummaryId
            || _ui.GetUIController<AHelpUIController>().UIHelper is not AdminAHelpUIHandler helper)
            return;

        if (!helper.EnsurePanel(channel).TryInsertAdminAssistDraft(draft))
            return;

        _drafted[channel] = briefing.SummaryId;
        RaiseNetworkEvent(new AdminAssistDraftInsertedEvent(briefing.SummaryId, false));
    }

    private void FocusDrafts(AdminAHelpUIHandler helper)
    {
        foreach (var channel in _briefings.Keys)
        {
            if (!helper.TryGetChannel(channel, out var panel) || !panel.NeedsDraftFocus || !panel.VisibleInTree)
                continue;

            if (_ui.KeyboardFocused is LineEdit { VisibleInTree: true } focused && !panel.IsInput(focused))
                return;

            panel.FocusAdminAssistDraft();
            return;
        }
    }

    public void Replied(NetUserId channel)
    {
        FindControl(channel)?.SetExpanded(false);
    }

    private void Dismiss(NetUserId channel, long summaryId)
    {
        _dismissed[channel] = summaryId;
        if (FindControl(channel) is { } control)
            control.Visible = false;
    }

    private AdminAssistBriefingControl? FindControl(NetUserId channel)
    {
        if (_ui.GetUIController<AHelpUIController>().UIHelper is not AdminAHelpUIHandler helper)
            return null;

        var area = helper.EnsurePanel(channel).AdminAssistArea;
        return area.Children.OfType<AdminAssistBriefingControl>().FirstOrDefault();
    }

    private void Reply(NetUserId channel, long summaryId, string draft, bool refusal)
    {
        if (_ui.GetUIController<AHelpUIController>().UIHelper is not AdminAHelpUIHandler helper)
            return;

        helper.EnsurePanel(channel).SetAdminAssistDraft(draft);
        RaiseNetworkEvent(new AdminAssistDraftInsertedEvent(summaryId, refusal));
    }

    private bool CanAct(string kind)
    {
        return kind switch
        {
            "respawn" or "follow" or "playerpanel" => _admin.CanCommand(kind),
            "logs" => _admin.HasFlag(AdminFlags.Logs),
            _ => false,
        };
    }

    private void Act(string kind, string username)
    {
        if (!CanAct(kind) || _adminSystem.PlayerList.FirstOrDefault(p => p.Username == username) is not { } player)
            return;

        _console.ExecuteCommand(kind switch
        {
            "respawn" => $"respawn \"{player.Username}\"",
            "follow" => $"follow \"{player.NetEntity}\"",
            "playerpanel" => $"playerpanel \"{player.SessionId}\"",
            _ => $"adminlogs \"{player.SessionId}\"",
        });
    }

    public void Proofread(NetUserId channel, string text)
    {
        RaiseNetworkEvent(new AdminAssistProofreadRequestEvent(channel, text));
    }

    private void OnProofreadResult(AdminAssistProofreadResultEvent msg)
    {
        if (_ui.GetUIController<AHelpUIController>().UIHelper is AdminAHelpUIHandler helper)
            helper.EnsurePanel(msg.Channel).ShowProofread(msg, _cfg.GetCVar(NCCVars.AdminAssistProofreadSend));
    }

    private void OpenNote(PlayerInfo player, string draft)
    {
        _noteDraft = (player.Username, draft, _timing.RealTime + NoteDraftTimeout);
        _console.ExecuteCommand($"adminnotes \"{player.SessionId}\"");
    }

    public string? TakeNoteDraft(string username)
    {
        if (_noteDraft is not { } pending || pending.Username != username || _timing.RealTime > pending.Until)
            return null;

        _noteDraft = null;
        return pending.Draft;
    }

    public void OpenCitation(long summaryId, string citation)
    {
        RaiseNetworkEvent(new AdminAssistOpenCitationEvent(summaryId, citation));
    }

    private void Vote(long summaryId, short vote)
    {
        _voted.Add(summaryId);
        RaiseNetworkEvent(new AdminAssistVoteEvent(summaryId, vote));
    }
}

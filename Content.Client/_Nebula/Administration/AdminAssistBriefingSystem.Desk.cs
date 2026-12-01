// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Client.UserInterface.Systems.Bwoink;
using Content.Shared._Nebula.Administration;
using Content.Shared._Nebula.CCVar;
using Content.Shared.Administration;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers.Implementations;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Network;

namespace Content.Client._Nebula.Administration;

public sealed partial class AdminAssistBriefingSystem
{
    [Dependency] private IUriOpener _uri = default!;

    private static readonly TimeSpan FactsEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CardShownFor = TimeSpan.FromMinutes(1);
    private const int MaxCards = 20;

    private readonly Dictionary<NetUserId, AdminAssistFactsEvent> _facts = new();
    private readonly Dictionary<NetUserId, TimeSpan> _waiting = new();
    private readonly Dictionary<long, List<AdminAssistAskEvent>> _asks = new();
    private readonly List<AdminAssistProposalEvent> _cards = new();
    private List<(string Title, string Text)> _quickReplies = new();
    private AdminAssistProposalCard? _card;
    private TimeSpan _cardUntil;
    private AdminAssistQueueWindow? _queue;
    private NetUserId? _selected;
    private TimeSpan _nextFacts;

    private void InitializeDesk()
    {
        SubscribeNetworkEvent<AdminAssistFactsEvent>(OnFacts);
        SubscribeNetworkEvent<AdminAssistAskEvent>(OnAskChanged);
        SubscribeNetworkEvent<AdminAssistProposalEvent>(OnProposal);
        SubscribeNetworkEvent<AdminAssistQueueEvent>(OnQueue);
        SubscribeNetworkEvent<AdminAssistQuickRepliesEvent>(OnQuickReplies);
    }

    private void UpdateDesk(AdminAHelpUIHandler? helper)
    {
        var now = _timing.RealTime;
        if (_card != null && _cardUntil == default && helper is { IsOpen: true } && _selected == _card.Proposal.Channel)
            _cardUntil = now + CardShownFor;
        if (_card != null && !_card.Expanded && _cardUntil != default && now >= _cardUntil)
            HideCard();
        if (_card == null && _cards.Count > 0)
            ShowCard(helper);

        if (helper is { IsOpen: true })
            FocusDrafts(helper);

        if (_selected is not { } channel || helper is not { IsOpen: true } || now < _nextFacts)
            return;

        _nextFacts = now + FactsEvery;
        RaiseNetworkEvent(new AdminAssistFactsRequestEvent(channel));
    }

    private void DeskChannelSelected(NetUserId channel)
    {
        if (_selected != channel)
        {
            _nextFacts = TimeSpan.Zero;
            if (_card != null && _card.Proposal.Channel != channel && !_card.Expanded)
                HideCard();
        }

        _selected = channel;
        TryAutoDraft(channel);
        TryReminder(channel);
    }

    private void OnFacts(AdminAssistFactsEvent msg)
    {
        _facts[msg.Channel] = msg;
        if (_ui.GetUIController<AHelpUIController>().UIHelper is not AdminAHelpUIHandler helper)
            return;

        var area = helper.EnsurePanel(msg.Channel).AdminAssistArea;
        if (area.Children.OfType<AdminAssistFactsStrip>().FirstOrDefault() is not { } strip)
        {
            strip = new AdminAssistFactsStrip();
            area.AddChild(strip);
            strip.SetPositionInParent(0);
        }

        strip.SetFacts(msg, _adminSystem.PlayerList.FirstOrDefault(p => p.SessionId == msg.Channel));
    }

    private void TrackWaiting(SharedBwoinkSystem.BwoinkTextMessage message)
    {
        if (message.AdminOnly || message.TrueSender == SharedBwoinkSystem.SystemUserId)
            return;

        if (message.TrueSender == message.UserId)
        {
            if (AdminAssistAck.IsAck(message.Text))
                return;

            _waiting.TryAdd(message.UserId, _timing.RealTime);
        }
        else
            _waiting.Remove(message.UserId);
        RefreshChannelList();
    }

    private void OnQuickReplies(AdminAssistQuickRepliesEvent msg)
    {
        _quickReplies = msg.Replies;
        foreach (var line in _lines)
        {
            line.SetQuickReplies(_quickReplies);
        }
    }

    private void InsertQuickReply(NetUserId channel, string text)
    {
        if (_ui.GetUIController<AHelpUIController>().UIHelper is AdminAHelpUIHandler helper)
            helper.EnsurePanel(channel).SetAdminAssistDraft(text);
    }

    private void OnAskChanged(AdminAssistAskEvent msg)
    {
        if (!_asks.TryGetValue(msg.SummaryId, out var asks))
            _asks[msg.SummaryId] = asks = new List<AdminAssistAskEvent>();

        var at = asks.FindIndex(a => a.AskId == msg.AskId);
        if (at >= 0)
            asks[at] = msg;
        else
            asks.Add(msg);

        if (FindControl(msg.Channel) is { } control && control.SummaryId == msg.SummaryId)
            control.SetAsks(asks);
    }

    private void Ask(long summaryId, string text)
    {
        RaiseNetworkEvent(new AdminAssistAskRequestEvent(summaryId, text));
    }

    private void OpenStep(long summaryId, int index, AdminAssistStep step)
    {
        switch (step.Link)
        {
            case AdminAssistStepLink.Logs:
                RaiseNetworkEvent(new AdminAssistOpenStepEvent(summaryId, index));
                break;
            case AdminAssistStepLink.Url:
                if (step.Value.StartsWith("https://", StringComparison.Ordinal))
                    _uri.OpenUri(step.Value);
                break;
            case AdminAssistStepLink.Prototype:
                OpenPrototype(step.Value);
                break;
        }
    }

    private void OpenPrototype(string id)
    {
        if (!_admin.CanAdminPlace())
            return;

        if (SpawnWindow() is not { IsOpen: true })
            _ui.GetUIController<EntitySpawningUIController>().ToggleWindow();
        SpawnWindow()?.SearchBar.SetText(id, true);
    }

    private EntitySpawnWindow? SpawnWindow()
    {
        return _ui.WindowRoot.Children.OfType<EntitySpawnWindow>().FirstOrDefault(w => w.IsOpen);
    }

    private void OnProposal(AdminAssistProposalEvent msg)
    {
        if (_cfg.GetCVar(NCCVars.AdminAssistProposalCards) != "cards")
            return;

        _cards.Add(msg);
        if (_cards.Count > MaxCards)
            _cards.RemoveAt(0);
    }

    private void ShowCard(AdminAHelpUIHandler? helper)
    {
        if (_cfg.GetCVar(NCCVars.AdminAssistProposalCards) != "cards")
        {
            _cards.Clear();
            return;
        }

        if (helper == null
            || _jobs.Values.Any(j => j.Job.Kind == "urgent" && AdminAssistJobLine.IsRunning(j.Job.State)))
            return;

        var index = _cards.FindIndex(c => c.Channel == _selected);
        if (index < 0)
            return;

        var card = new AdminAssistProposalCard(_cards[index]);
        _cards.RemoveAt(index);
        card.OnSave += (id, question, answer) => DecideCard(AdminAssistQueueAction.ProposalSave, id, question, answer);
        card.OnSkip += id => DecideCard(AdminAssistQueueAction.ProposalSkip, id, null, null);
        helper.EnsurePanel(card.Proposal.Channel).AdminAssistArea.AddChild(card);
        _card = card;
        _cardUntil = default;
    }

    private void DecideCard(AdminAssistQueueAction action, long id, string? question, string? answer)
    {
        Decide(action, id, question, answer);
        HideCard();
    }

    private void HideCard()
    {
        _card?.Orphan();
        _card = null;
        _cardUntil = default;
    }

    private void Decide(AdminAssistQueueAction action, long id, string? question, string? answer)
    {
        RaiseNetworkEvent(new AdminAssistDecisionEvent(action, id, question, answer));
    }

    public void OpenQueue()
    {
        if (_queue is not { Disposed: false })
        {
            _queue = new AdminAssistQueueWindow();
            _queue.OnDecision += Decide;
        }

        _queue.OpenCentered();
        RaiseNetworkEvent(new AdminAssistQueueRequestEvent());
    }

    private void OnQueue(AdminAssistQueueEvent msg)
    {
        if (_queue is { Disposed: false })
            _queue.SetItems(msg.Items, msg.Curator);
    }
}

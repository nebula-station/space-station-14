// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server.Chat.Managers;
using Content.Server.Database;
using Content.Shared._Nebula.Administration;
using Content.Shared._Nebula.CCVar;
using Content.Shared.Administration;
using Robust.Shared.Enums;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Server._Nebula.Administration.Systems;

public sealed partial class AdminAssistBriefingSystem
{
    [Dependency] private AdminAssistFactsSystem _facts = default!;
    [Dependency] private AdminAssistSidecarSystem _sidecar = default!;
    [Dependency] private IChatManager _chat = default!;

    private const int MaxAskLength = 600;
    private const int MaxAnswerLength = 2000;
    private const int MaxQuickReplies = 30;
    private const int MaxQuickReplyLength = 600;
    private const int QueueLimit = 50;
    private const AdminFlags CuratorFlag = AdminFlags.Permissions;

    private static readonly TimeSpan FactsCooldown = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ProposalMaxAge = TimeSpan.FromMinutes(10);

    private readonly Dictionary<long, (string State, string Detail)> _seenAsks = new();
    private readonly Dictionary<NetUserId, TimeSpan> _nextFacts = new();
    private DateTime? _asksAfter;
    private long _lastProposal;
    private bool _deskFailed;

    private bool IsHelper(ICommonSession session)
    {
        return _enabled && (_admin.GetAdminData(session)?.HasFlag(AdminFlags.Adminhelp) ?? false);
    }

    private bool IsCurator(ICommonSession session)
    {
        return _admin.GetAdminData(session)?.HasFlag(CuratorFlag) ?? false;
    }

    private void OnAsk(AdminAssistAskRequestEvent msg, EntitySessionEventArgs args)
    {
        var text = msg.Text.Trim();
        if (!IsHelper(args.SenderSession)
            || text.Length is 0 or > MaxAskLength
            || !_briefings.TryGetValue(msg.SummaryId, out var briefing)
            || !TakeClick(args.SenderSession))
            return;

        SendRequest(
            AHelpTicketRequestKind.Ask,
            briefing.Channel,
            args.SenderSession,
            briefing.RoundId,
            summaryId: briefing.SummaryId,
            text: text);
    }

    public bool Assist(ICommonSession session, string text)
    {
        text = text.Trim();
        if (!IsHelper(session) || text.Length is 0 or > MaxAskLength || !TakeClick(session))
            return false;

        SendRequest(AHelpTicketRequestKind.Assist, session.UserId, session, CurrentRound(), text: text);
        return true;
    }

    private async Task PollDesk()
    {
        try
        {
            _serverId ??= (await _serverDbEntry.ServerEntity).Id;
            await PollAsks(_serverId.Value);
            await PollProposals(_serverId.Value);
            if (_deskFailed)
                _sawmill.Info("Reading Admin Assist answers works again.");
            _deskFailed = false;
        }
        catch (Exception e)
        {
            if (!_deskFailed)
                _sawmill.Warning($"Could not read Admin Assist answers: {e.Message}");
            _deskFailed = true;
        }
    }

    private async Task PollAsks(int serverId)
    {
        var after = _asksAfter ?? DateTime.UtcNow - JobsLookback;
        var rows = await _db.GetAdminAssistAsks(serverId, after - JobsOverlap, PollLimit);
        _asksAfter = after;
        foreach (var row in rows)
        {
            var updatedAt = DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc);
            if (_asksAfter < updatedAt)
                _asksAfter = updatedAt;

            var seen = (row.State, row.Detail);
            if (_seenAsks.TryGetValue(row.AskId, out var last) && last == seen)
                continue;

            _seenAsks[row.AskId] = seen;
            AskChanged(row);
        }

        foreach (var id in _seenAsks.Keys.Where(id => rows.All(r => r.AskId != id)).Order().SkipLast(PollLimit * 2).ToList())
        {
            _seenAsks.Remove(id);
        }
    }

    private void AskChanged(AdminAssistAskRow row)
    {
        if (ParseState(row.State) is not { } state)
            return;

        var answer = Cut(row.Answer, MaxAnswerLength) ?? string.Empty;
        var asker = new NetUserId(row.AdminUserId);
        _player.TryGetSessionById(asker, out var session);
        if (row.SummaryId is not { } summaryId || row.OwnerUserId is not { } owner)
        {
            if (session == null || !IsHelper(session) || state == AdminAssistJobState.Generating)
                return;

            _chat.DispatchServerMessage(
                session,
                Loc.GetString("admin-assist-assist-answer",
                    ("question", row.Question),
                    ("answer", state == AdminAssistJobState.Done ? answer : row.Detail)),
                suppressLog: true);
            return;
        }

        var sources = JsonSerializer.Deserialize<List<FieldSource>>(row.Sources, FieldsOptions) ?? new();
        var steps = JsonSerializer.Deserialize<List<FieldStep>>(row.Steps, FieldsOptions) ?? new();
        var ev = new AdminAssistAskEvent(
            row.AskId,
            new NetUserId(owner),
            summaryId,
            session?.Name ?? string.Empty,
            Cut(row.Question, MaxAskLength) ?? string.Empty,
            state,
            Cut(row.Detail, MaxLogLineLength) ?? string.Empty,
            answer,
            ReadSources(sources),
            ReadSteps(steps).Select(s => s.Link == AdminAssistStepLink.Logs ? s with { Link = AdminAssistStepLink.None } : s).ToList());

        if (session != null && IsHelper(session))
            RaiseNetworkEvent(ev, session);
    }

    private async Task PollProposals(int serverId)
    {
        var rows = await _db.GetAdminAssistProposals(serverId, _lastProposal, DateTime.UtcNow - ProposalMaxAge, PollLimit);
        foreach (var row in rows)
        {
            _lastProposal = Math.Max(_lastProposal, row.ProposalId);
            if (row.AdminUserId is not { } admin
                || !_player.TryGetSessionById(new NetUserId(admin), out var session)
                || !IsHelper(session))
                continue;

            RaiseNetworkEvent(new AdminAssistProposalEvent(
                row.ProposalId,
                new NetUserId(row.OwnerUserId),
                row.Kind,
                row.Question,
                row.Answer,
                row.Unsure,
                row.Updates != null), session);
        }
    }

    private void OnDecision(AdminAssistDecisionEvent msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (RequestKind(msg.Action) is not { } kind
            || !IsHelper(session)
            || IsCuratorOnly(msg.Action) && !IsCurator(session)
            || msg.Question?.Length > MaxQuickReplyLength
            || msg.Answer?.Length > MaxQuickReplyLength
            || !TakeClick(session))
            return;

        var text = msg.Question == null && msg.Answer == null
            ? null
            : JsonSerializer.Serialize(new { question = msg.Question, answer = msg.Answer });
        SendRequest(kind, session.UserId, session, CurrentRound(), summaryId: msg.Id, text: text);
    }

    public static bool IsCuratorOnly(AdminAssistQueueAction action)
    {
        return action is not (AdminAssistQueueAction.ProposalSave
            or AdminAssistQueueAction.ProposalSkip
            or AdminAssistQueueAction.ProposalDrop);
    }

    public static AHelpTicketRequestKind? RequestKind(AdminAssistQueueAction action)
    {
        return action switch
        {
            AdminAssistQueueAction.ProposalSave => AHelpTicketRequestKind.ProposalSave,
            AdminAssistQueueAction.ProposalSkip => AHelpTicketRequestKind.ProposalSkip,
            AdminAssistQueueAction.ProposalDrop => AHelpTicketRequestKind.ProposalDrop,
            AdminAssistQueueAction.TestCaseSave => AHelpTicketRequestKind.TestCaseSave,
            AdminAssistQueueAction.TestCaseDrop => AHelpTicketRequestKind.TestCaseDrop,
            AdminAssistQueueAction.EntryCheck => AHelpTicketRequestKind.EntryCheck,
            AdminAssistQueueAction.EntryDelete => AHelpTicketRequestKind.EntryDelete,
            AdminAssistQueueAction.ReportDone => AHelpTicketRequestKind.ReportDone,
            _ => null,
        };
    }

    private async void OnQueueRequest(AdminAssistQueueRequestEvent msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!IsHelper(session) || !TakeClick(session))
            return;

        List<AdminAssistQueueRow> rows;
        try
        {
            rows = await _db.GetAdminAssistQueue(QueueLimit);
        }
        catch (Exception e)
        {
            _sawmill.Warning($"Could not read the Admin Assist queue: {e.Message}");
            return;
        }

        if (session.Status != SessionStatus.InGame && session.Status != SessionStatus.Connected)
            return;

        var curator = IsCurator(session);
        var items = rows
            .Select(row => new AdminAssistQueueItem(
                row.Item switch
                {
                    "testcase" => AdminAssistQueueKind.TestCase,
                    "entry" => AdminAssistQueueKind.Entry,
                    "report" => AdminAssistQueueKind.Report,
                    _ => AdminAssistQueueKind.Proposal,
                },
                row.Id,
                Cut(row.Title, MaxQuickReplyLength) ?? string.Empty,
                Cut(row.Body, MaxAnswerLength) ?? string.Empty,
                row.Unsure))
            .Where(item => curator || item.Kind == AdminAssistQueueKind.Proposal)
            .ToList();
        RaiseNetworkEvent(new AdminAssistQueueEvent(items, curator), session);
    }

    private void OnFactsRequest(AdminAssistFactsRequestEvent msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        var now = _timing.RealTime;
        if (!IsHelper(session) || _nextFacts.TryGetValue(session.UserId, out var next) && now < next)
            return;

        _nextFacts[session.UserId] = now + FactsCooldown;
        if (!_player.TryGetSessionById(msg.Channel, out var target))
            return;

        var facts = _facts.GetFacts(target);
        RaiseNetworkEvent(new AdminAssistFactsEvent(
            msg.Channel,
            facts.Job,
            facts.Antags.Select(a => a.Name).ToList(),
            facts.Objectives,
            facts.State,
            facts.Ssd,
            facts.Beacon,
            facts.InRound), session);
    }

    private void SendQuickReplies(ICommonSession session)
    {
        var file = _config.GetCVar(NCCVars.AdminAssistQuickRepliesFile);
        if (file == string.Empty)
            return;

        try
        {
            var path = Path.Combine(_sidecar.SidecarDir(), file);
            if (File.Exists(path))
                RaiseNetworkEvent(new AdminAssistQuickRepliesEvent(ReadQuickReplies(File.ReadLines(path))), session);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _sawmill.Warning($"Could not read the quick replies: {e.Message}");
        }
    }

    public static List<(string Title, string Text)> ReadQuickReplies(IEnumerable<string> lines)
    {
        return lines
            .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2
                            && parts[0].Length > 0
                            && parts[1].Length is > 0 and <= MaxQuickReplyLength)
            .Select(parts => (Cut(parts[0], 60)!, parts[1]))
            .Take(MaxQuickReplies)
            .ToList();
    }
}

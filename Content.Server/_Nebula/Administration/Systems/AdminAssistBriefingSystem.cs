// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server.Administration.Logs;
using Content.Server.Administration.Managers;
using Content.Server.Chat.Systems;
using Content.Server.Database;
using Content.Server.EUI;
using Content.Server.GameTicking;
using Content.Shared._Nebula.Administration;
using Content.Shared._Nebula.CCVar;
using Content.Shared.Administration;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Network;
using Robust.Shared.Enums;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._Nebula.Administration.Systems;

public sealed partial class AdminAssistBriefingSystem : EntitySystem
{
    [Dependency] private IAdminManager _admin = default!;
    [Dependency] private ChatSystem _chatSystem = default!;
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private IServerDbManager _db = default!;
    [Dependency] private EuiManager _eui = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ServerGameTicker _gameTicker = default!;
    [Dependency] private ISharedPlayerManager _player = default!;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(60);
    private const int PollLimit = 50;
    private const int MaxTextLength = 4000;
    private const int MaxLogIdsPerCitation = 3;
    private const int MaxLogLineLength = 500;
    private static readonly TimeSpan CitationWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClickCooldown = TimeSpan.FromSeconds(1);

    private const int MaxDraftLength = 600;
    private const int MaxLines = 16;
    private const int MaxListItems = 30;
    private static readonly TimeSpan NewerSlack = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan TicketBefore = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TicketAfter = TimeSpan.FromSeconds(30);

    private ISawmill _sawmill = default!;
    private bool _enabled;
    private bool _ticketsUi;
    private bool _polling;
    private TimeSpan _nextPoll;
    private long _lastSummaryId;
    private int _failures;

    private readonly Dictionary<long, Briefing> _briefings = new();

    private readonly Dictionary<NetUserId, long> _latest = new();

    private readonly HashSet<(long, NetUserId)> _votesInFlight = new();
    private readonly Dictionary<NetUserId, TimeSpan> _nextClick = new();

    private sealed record Briefing(
        long SummaryId,
        int RoundId,
        int RoundNumber,
        NetUserId Channel,
        DateTime CreatedAt,
        DateTime OpenedAt,
        DateTime LastMessageAt,
        DateTime InputUntil,
        int LogsRoundId,
        int LogsRoundNumber,
        AdminAssistBriefingData Data,
        List<StepFilter?> StepFilters,
        string? Priority,
        bool Unreliable,
        Guid[] Participants,
        Dictionary<string, CitedLog> Citations);

    private sealed record StepFilter(List<NetUserId>? Players, DateTime? Since, DateTime? Until);

    private sealed record CitedLog(string Text, HashSet<int> LogIds, DateTime First, DateTime Last);

    public override void Initialize()
    {
        base.Initialize();

        _sawmill = Logger.GetSawmill("admin_assist");
        Subs.CVar(_config, NCCVars.AdminAssistInGameBriefings, value => _enabled = value, true);
        Subs.CVar(_config, NCCVars.AdminAssistTicketsUi, value => _ticketsUi = value, true);
        SubscribeNetworkEvent<AdminAssistVoteEvent>(OnVote);
        SubscribeNetworkEvent<AdminAssistOpenCitationEvent>(OnOpenCitation);
        SubscribeNetworkEvent<AdminAssistOpenTicketLogsEvent>(OnOpenTicketLogs);
        SubscribeNetworkEvent<AdminAssistClaimEvent>(OnClaim);
        SubscribeNetworkEvent<AdminAssistCloseTicketEvent>(OnCloseTicket);
        SubscribeNetworkEvent<AdminAssistTimelineRequestEvent>(OnTimeline);
        SubscribeNetworkEvent<AdminAssistRequestBriefingEvent>(OnRequestBriefing);
        SubscribeNetworkEvent<AdminAssistStopEvent>(OnStop);
        SubscribeNetworkEvent<AdminAssistHintEvent>(OnHint);
        SubscribeNetworkEvent<AdminAssistDraftInsertedEvent>(OnDraftInserted);
        SubscribeNetworkEvent<AdminAssistProofreadRequestEvent>(OnProofread);
        SubscribeNetworkEvent<AdminAssistTipsWantedEvent>(OnTipsWanted);
        SubscribeNetworkEvent<AdminAssistOpenStepEvent>(OnOpenStep);
        SubscribeNetworkEvent<AdminAssistAskRequestEvent>(OnAsk);
        SubscribeNetworkEvent<AdminAssistDecisionEvent>(OnDecision);
        SubscribeNetworkEvent<AdminAssistQueueRequestEvent>(OnQueueRequest);
        SubscribeNetworkEvent<AdminAssistFactsRequestEvent>(OnFactsRequest);
        SubscribeNetworkEvent<BwoinkClientTypingUpdated>(OnTyping);
        SubscribeNetworkEvent<SharedBwoinkSystem.BwoinkTextMessage>(OnPlayerMessage);
        _admin.OnPermsChanged += OnPermsChanged;
        _player.PlayerStatusChanged += OnPlayerStatusChanged;
    }

    public override void Shutdown()
    {
        base.Shutdown();

        _admin.OnPermsChanged -= OnPermsChanged;
        _player.PlayerStatusChanged -= OnPlayerStatusChanged;
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (!_enabled || _polling || _timing.RealTime < _nextPoll)
            return;

        var roundId = _gameTicker.RoundDatabaseId;
        if (roundId == 0)
            return;

        _nextPoll = _timing.RealTime + PollInterval;
        Poll(roundId, _gameTicker.RoundId);
    }

    private async void Poll(int roundId, int roundNumber)
    {
        _polling = true;
        try
        {
            await PollJobs();
            await PollDesk();
            var rows = await _db.GetAdminAssistBriefings(roundId, _lastSummaryId, PollLimit);
            if (_failures > 0)
                _sawmill.Info("Reading briefings works again.");
            _failures = 0;

            DropOldRounds(roundId);
            foreach (var row in rows)
            {
                _lastSummaryId = Math.Max(_lastSummaryId, row.SummaryId);
                var logsRoundId = row.LogsRoundId ?? roundId;
                var fields = JsonSerializer.Deserialize<BriefingFields>(row.Fields, FieldsOptions) ?? new BriefingFields();
                var briefing = new Briefing(
                    row.SummaryId,
                    roundId,
                    roundNumber,
                    new NetUserId(row.OwnerUserId),
                    DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
                    DateTime.SpecifyKind(row.WindowFrom, DateTimeKind.Utc),
                    DateTime.SpecifyKind(row.WindowTo, DateTimeKind.Utc),
                    DateTime.SpecifyKind(row.InputUntil, DateTimeKind.Utc),
                    logsRoundId,
                    row.LogsRoundNumber ?? roundNumber,
                    ReadFields(fields),
                    fields.Steps.Take(MaxListItems).Select(ReadFilter).ToList(),
                    Priorities.Contains(row.Priority) ? row.Priority : null,
                    row.Unreliable,
                    row.Participants,
                    await ReadCitations(logsRoundId, row.Citations));

                _briefings[briefing.SummaryId] = briefing;
                _latest[briefing.Channel] = briefing.SummaryId;
                _closed.Remove(briefing.Channel);
                ReleaseClaimFromOtherRound(briefing.Channel, roundId);

                foreach (var admin in AHelpAdmins())
                {
                    RaiseNetworkEvent(ToEvent(briefing, admin, voted: false), admin);
                }
            }
        }
        catch (Exception e)
        {
            if (_failures++ % 10 == 0)
                _sawmill.Warning($"Could not read Admin Assist briefings (try {_failures}): {e.Message}");
            _nextPoll = _timing.RealTime + FailureBackoff;
        }
        finally
        {
            _polling = false;
        }
    }

    private async Task<Dictionary<string, CitedLog>> ReadCitations(int roundId, string citationsJson)
    {
        var citations = JsonSerializer.Deserialize<Dictionary<string, List<int>>>(citationsJson) ?? new();
        if (citations.Count == 0)
            return new Dictionary<string, CitedLog>();

        var ids = citations.Values.SelectMany(list => list.Take(MaxLogIdsPerCitation)).Distinct().ToList();
        var lines = await _db.GetAdminLogLines(roundId, ids);

        var cited = new Dictionary<string, CitedLog>();
        foreach (var (cite, logIds) in citations)
        {
            var found = logIds.Take(MaxLogIdsPerCitation).Where(lines.ContainsKey).ToList();
            if (found.Count == 0)
                continue;

            var text = string.Join("\n", found.Select(id => lines[id].Message.Length > MaxLogLineLength
                ? lines[id].Message[..MaxLogLineLength] + "…"
                : lines[id].Message));
            var dates = found.Select(id => DateTime.SpecifyKind(lines[id].Date, DateTimeKind.Utc)).ToList();
            cited[cite] = new CitedLog(text, found.ToHashSet(), dates.Min(), dates.Max());
        }

        return cited;
    }

    private AdminAssistBriefingData ReadFields(BriefingFields fields)
    {
        return new AdminAssistBriefingData
        {
            Kind = Cut(fields.Kind, 40) ?? string.Empty,
            Title = Cut(fields.Title, 80) ?? string.Empty,
            Gist = Cut(fields.Gist, MaxTextLength) ?? string.Empty,
            Lines = fields.Lines
                .Take(MaxLines)
                .Select(line => new AdminAssistLine(
                    Cut(line.Label, 80) ?? string.Empty,
                    Cut(line.Text, MaxTextLength) ?? string.Empty,
                    line.Mark switch
                    {
                        "logs" => AdminAssistLineMark.Logs,
                        "claims" => AdminAssistLineMark.Claims,
                        _ => AdminAssistLineMark.None,
                    }))
                .ToList(),
            Confidence = Cut(fields.Confidence, 40),
            Draft = Cut(fields.Draft, MaxDraftLength),
            DraftNo = Cut(fields.DraftNo, MaxDraftLength),
            NoDraft = Cut(fields.NoDraft, MaxDraftLength),
            Sources = ReadSources(fields.Sources),
            Steps = ReadSteps(fields.Steps),
            ActionKind = Cut(fields.Action?.Kind, 40),
            ActionPlayer = Cut(fields.Action?.Player, 64),
            Note = Cut(fields.Note, 200),
        };
    }

    private static List<AdminAssistSource> ReadSources(List<FieldSource> sources)
    {
        return sources
            .Take(MaxListItems)
            .Select(source => new AdminAssistSource(
                Cut(source.Id, 10) ?? string.Empty,
                Cut(source.Title, 160) ?? string.Empty,
                Cut(source.Detail, MaxLogLineLength) ?? string.Empty))
            .ToList();
    }

    private List<AdminAssistStep> ReadSteps(List<FieldStep> steps)
    {
        return steps
            .Take(MaxListItems)
            .Select(step =>
            {
                var value = Cut(step.Value, 200) ?? string.Empty;
                var link = step.Link switch
                {
                    "logs" => AdminAssistStepLink.Logs,
                    "proto" when value.Length > 0 => AdminAssistStepLink.Prototype,
                    "code" when SourceUrl(value) != null => AdminAssistStepLink.Url,
                    _ => AdminAssistStepLink.None,
                };
                return new AdminAssistStep(
                    Cut(step.Text, 200) ?? string.Empty,
                    link,
                    link == AdminAssistStepLink.Url ? SourceUrl(value)! : value);
            })
            .ToList();
    }

    private string? SourceUrl(string path)
    {
        var template = _config.GetCVar(NCCVars.AdminAssistSourceUrl);
        if (template == string.Empty || path == string.Empty)
            return null;

        return template.Replace("{commit}", Uri.EscapeDataString(_config.GetCVar(CVars.BuildVersion))).TrimEnd('/')
               + "/"
               + string.Join('/', path.Split('/').Select(part => part.Contains('#')
                   ? Uri.EscapeDataString(part[..part.IndexOf('#')]) + part[part.IndexOf('#')..]
                   : Uri.EscapeDataString(part)));
    }

    private static StepFilter? ReadFilter(FieldStep step)
    {
        if (step.Link != "logs")
            return null;

        var players = step.Players
            .Where(p => Guid.TryParse(p, out _))
            .Select(p => new NetUserId(Guid.Parse(p)))
            .ToList();
        return new StepFilter(
            players.Count > 0 ? players : null,
            step.Since?.UtcDateTime,
            step.Until?.UtcDateTime);
    }

    private static string? Cut(string? text, int limit)
    {
        return text != null && text.Length > limit ? text[..limit] : text;
    }

    private static readonly JsonSerializerOptions FieldsOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private sealed class BriefingFields
    {
        public string? Kind { get; set; }
        public string? Title { get; set; }
        public string? Gist { get; set; }
        public List<FieldLine> Lines { get; set; } = new();
        public string? Confidence { get; set; }
        public string? Draft { get; set; }
        public string? DraftNo { get; set; }
        public string? NoDraft { get; set; }
        public List<FieldSource> Sources { get; set; } = new();
        public List<FieldStep> Steps { get; set; } = new();
        public FieldAction? Action { get; set; }
        public string? Note { get; set; }
    }

    private sealed class FieldLine
    {
        public string? Label { get; set; }
        public string? Text { get; set; }
        public string? Mark { get; set; }
    }

    private sealed class FieldSource
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Detail { get; set; }
    }

    private sealed class FieldStep
    {
        public string? Text { get; set; }
        public string? Link { get; set; }
        public string? Value { get; set; }
        public List<string> Players { get; set; } = new();
        public DateTimeOffset? Since { get; set; }
        public DateTimeOffset? Until { get; set; }
    }

    private sealed class FieldAction
    {
        public string? Kind { get; set; }
        public string? Player { get; set; }
    }

    private void DropOldRounds(int roundId)
    {
        foreach (var (id, briefing) in _briefings.ToList())
        {
            if (briefing.RoundId >= roundId - 1)
                continue;

            _briefings.Remove(id);
            if (_latest.TryGetValue(briefing.Channel, out var latest) && latest == id)
                _latest.Remove(briefing.Channel);
        }

        ForgetTicketsWithoutBriefing();
    }

    private async void OnPermsChanged(Content.Server.Administration.AdminPermsChangedEventArgs args)
    {
        if (!args.IsAdmin || args.Flags is not { } held || !held.HasFlag(AdminFlags.Adminhelp))
            ReleaseClaims(args.Player.UserId);

        if (!_enabled || !args.IsAdmin || args.Flags is not { } flags || !flags.HasFlag(AdminFlags.Adminhelp))
            return;

        var session = args.Player;
        SendJobs(session);
        SendQuickReplies(session);
        RaiseNetworkEvent(new AdminAssistTipsAskEvent(), session);

        var briefings = _latest.Select(l => _briefings[l.Value]).ToList();
        if (briefings.Count == 0)
            return;

        HashSet<long> voted;
        try
        {
            voted = (await _db.GetAHelpBriefingVotes(session.UserId, briefings.Select(b => b.SummaryId).ToList()))
                .ToHashSet();
        }
        catch (Exception e)
        {
            _sawmill.Error($"Could not read briefing votes of {session.Name}: {e}");
            return;
        }

        if (session.Status != SessionStatus.InGame && session.Status != SessionStatus.Connected)
            return;

        foreach (var briefing in briefings)
        {
            RaiseNetworkEvent(ToEvent(briefing, session, voted.Contains(briefing.SummaryId)), session);
        }

        if (_ticketsUi)
            RaiseNetworkEvent(ClaimsEvent(), session);
    }

    private async void OnVote(AdminAssistVoteEvent msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (_admin.GetAdminData(session) is not { } data || !data.HasFlag(AdminFlags.Adminhelp))
            return;

        if (msg.Vote is not (1 or -1) || !_briefings.ContainsKey(msg.SummaryId))
            return;

        var key = (msg.SummaryId, session.UserId);
        if (!_votesInFlight.Add(key))
            return;

        try
        {
            await _db.AddAHelpBriefingVote(new AHelpBriefingVote
            {
                SummaryId = msg.SummaryId,
                AdminUserId = session.UserId,
                Vote = msg.Vote,
                VotedAt = DateTime.UtcNow,
            });
        }
        catch (Exception e)
        {
            _sawmill.Error($"Could not store the briefing vote of {session.Name}: {e}");
        }
        finally
        {
            _votesInFlight.Remove(key);
        }
    }

    private void OnOpenCitation(AdminAssistOpenCitationEvent msg, EntitySessionEventArgs args)
    {
        if (!TryGetLogsBriefing(args.SenderSession, msg.SummaryId, out var briefing)
            || !briefing.Citations.TryGetValue(msg.Citation, out var cited)
            || !TakeClick(args.SenderSession))
            return;

        OpenLogs(args.SenderSession, briefing, cited.First - CitationWindow, cited.Last + CitationWindow, cited.LogIds);
    }

    private void OnOpenTicketLogs(AdminAssistOpenTicketLogsEvent msg, EntitySessionEventArgs args)
    {
        if (!TryGetLogsBriefing(args.SenderSession, msg.SummaryId, out var briefing)
            || !TakeClick(args.SenderSession))
            return;

        OpenLogs(args.SenderSession, briefing, briefing.OpenedAt - TicketBefore, briefing.LastMessageAt + TicketAfter, []);
    }

    private void OnOpenStep(AdminAssistOpenStepEvent msg, EntitySessionEventArgs args)
    {
        if (!TryGetLogsBriefing(args.SenderSession, msg.SummaryId, out var briefing)
            || msg.Step < 0
            || msg.Step >= briefing.StepFilters.Count
            || briefing.StepFilters[msg.Step] is not { } filter
            || !TakeClick(args.SenderSession))
            return;

        OpenLogs(
            args.SenderSession,
            briefing,
            filter.Since ?? briefing.OpenedAt - TicketBefore,
            filter.Until ?? briefing.LastMessageAt + TicketAfter,
            [],
            filter.Players);
    }

    private bool TryGetLogsBriefing(ICommonSession session, long summaryId, [NotNullWhen(true)] out Briefing? briefing)
    {
        briefing = null;
        if (_admin.GetAdminData(session) is not { } data
            || !data.HasFlag(AdminFlags.Adminhelp)
            || !data.HasFlag(AdminFlags.Logs))
            return false;

        return _briefings.TryGetValue(summaryId, out briefing);
    }

    private bool TakeClick(ICommonSession session)
    {
        var now = _timing.RealTime;
        if (_nextClick.TryGetValue(session.UserId, out var next) && now < next)
            return false;

        _nextClick[session.UserId] = now + ClickCooldown;
        return true;
    }

    private void OpenLogs(
        ICommonSession session,
        Briefing briefing,
        DateTime after,
        DateTime before,
        HashSet<int> cited,
        List<NetUserId>? players = null)
    {
        var ui = new AdminLogsEui();
        _eui.OpenEui(ui, session);
        ui.FocusAdminAssistCitation(new AdminAssistLogFocusMessage(
            briefing.LogsRoundNumber,
            (players ?? Participants(briefing)).Select(p => p.UserId).ToList(),
            after,
            before,
            cited));
    }

    private static List<NetUserId> Participants(Briefing briefing)
    {
        var players = new List<NetUserId> { briefing.Channel };
        foreach (var user in briefing.Participants)
        {
            if (user != briefing.Channel.UserId)
                players.Add(new NetUserId(user));
        }

        return players;
    }

    private AdminAssistBriefingEvent ToEvent(Briefing briefing, ICommonSession admin, bool voted)
    {
        var lines = _admin.GetAdminData(admin)?.HasFlag(AdminFlags.Logs) ?? false
            ? briefing.Citations.ToDictionary(c => c.Key, c => c.Value.Text)
            : new Dictionary<string, string>();

        return new AdminAssistBriefingEvent(
            briefing.Channel,
            briefing.SummaryId,
            briefing.RoundNumber,
            briefing.CreatedAt,
            briefing.Data,
            briefing.Priority,
            briefing.Unreliable,
            lines,
            briefing.Citations.Keys.ToHashSet(),
            Participants(briefing),
            NewerMessages(briefing),
            voted);
    }

    private List<ICommonSession> AHelpAdmins()
    {
        return _admin.ActiveAdmins
            .Where(p => _admin.GetAdminData(p)?.HasFlag(AdminFlags.Adminhelp) ?? false)
            .ToList();
    }
}

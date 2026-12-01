// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Shared._Nebula.Administration;
using Content.Shared.Administration;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Server._Nebula.Administration.Systems;

public sealed partial class AdminAssistBriefingSystem
{
    [Dependency] private ServerDbEntryManager _serverDbEntry = default!;

    private const string ManualTrigger = "manual";
    private const string AutoTrigger = "auto";
    private const int MaxHintLength = 300;
    private const int MaxEventBriefLength = 1000;
    private const int MaxRecentMessages = 50;

    private static readonly TimeSpan RequestWait = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan TypingTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan JobsLookback = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan JobsOverlap = TimeSpan.FromSeconds(10);

    private readonly Dictionary<NetUserId, PendingRequest> _requested = new();
    private readonly Dictionary<NetUserId, AdminAssistJobEvent> _jobs = new();
    private readonly Dictionary<long, (string State, string Detail, string? Kind)> _seenJobs = new();
    private readonly Dictionary<NetUserId, TimeSpan> _typing = new();
    private readonly Dictionary<NetUserId, List<DateTime>> _recentMessages = new();

    private DateTime? _jobsAfter;
    private bool _jobsFailed;
    private int? _serverId;

    private sealed record PendingRequest(string AdminName, TimeSpan Until);

    private void OnRequestBriefing(AdminAssistRequestBriefingEvent msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!_enabled
            || _admin.GetAdminData(session) is not { } data
            || !data.HasFlag(AdminFlags.Adminhelp)
            || !TakeClick(session))
            return;

        var now = _timing.RealTime;
        if (_requested.TryGetValue(msg.Channel, out var pending) && now < pending.Until)
        {
            if (_jobs.TryGetValue(msg.Channel, out var job))
                RaiseNetworkEvent(job, session);
            return;
        }

        _requested[msg.Channel] = new PendingRequest(session.Name, now + RequestWait);
        SendJob(new AdminAssistJobEvent(
            msg.Channel,
            AdminAssistJobState.Queued,
            string.Empty,
            null,
            session.Name,
            false));
        SendRequest(AHelpTicketRequestKind.Briefing, msg.Channel, session, CurrentRound(), IsTyping(msg.Channel));
    }

    private void OnStop(AdminAssistStopEvent msg, EntitySessionEventArgs args)
    {
        if (!CanSteer(args.SenderSession, msg.Channel))
            return;

        SendRequest(AHelpTicketRequestKind.Stop, msg.Channel, args.SenderSession, CurrentRound());
    }

    private void OnHint(AdminAssistHintEvent msg, EntitySessionEventArgs args)
    {
        var text = msg.Text.Trim();
        if (text.Length is 0 or > MaxHintLength || !CanSteer(args.SenderSession, msg.Channel))
            return;

        SendRequest(AHelpTicketRequestKind.Hint, msg.Channel, args.SenderSession, CurrentRound(), text: text);
    }

    private bool CanSteer(ICommonSession session, NetUserId channel)
    {
        return _enabled
               && _admin.GetAdminData(session) is { } data
               && data.HasFlag(AdminFlags.Adminhelp)
               && _jobs.TryGetValue(channel, out var job)
               && IsRunning(job.State)
               && TakeClick(session);
    }

    private void OnDraftInserted(AdminAssistDraftInsertedEvent msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!_enabled
            || _admin.GetAdminData(session) is not { } data
            || !data.HasFlag(AdminFlags.Adminhelp)
            || !_briefings.TryGetValue(msg.SummaryId, out var briefing)
            || (msg.Refusal ? briefing.Data.DraftNo : briefing.Data.Draft) is not { } draft
            || !TakeClick(session))
            return;

        SendRequest(
            AHelpTicketRequestKind.DraftInserted,
            briefing.Channel,
            session,
            briefing.RoundId,
            summaryId: briefing.SummaryId,
            text: draft);
    }

    public bool SetEventBrief(ICommonSession session, string text)
    {
        text = text.Trim();
        if (!_enabled || CurrentRound() is not { } roundId || text.Length > MaxEventBriefLength)
            return false;

        SendRequest(AHelpTicketRequestKind.EventBrief, session.UserId, session, roundId, text: text);
        return true;
    }

    private void OnTyping(BwoinkClientTypingUpdated msg, EntitySessionEventArgs args)
    {
        var user = args.SenderSession.UserId;
        if (!_enabled || msg.Channel != user)
            return;

        if (msg.Typing)
            _typing[user] = _timing.RealTime + TypingTimeout;
        else
            _typing.Remove(user);
    }

    private bool IsTyping(NetUserId user)
    {
        return _typing.TryGetValue(user, out var until) && _timing.RealTime < until;
    }

    private void OnPlayerMessage(SharedBwoinkSystem.BwoinkTextMessage msg, EntitySessionEventArgs args)
    {
        var user = args.SenderSession.UserId;
        if (!_enabled
            || msg.UserId != user
            || (_admin.GetAdminData(args.SenderSession)?.HasFlag(AdminFlags.Adminhelp) ?? false))
            return;

        _typing.Remove(user);
        if (AdminAssistAck.IsAck(msg.Text))
            return;

        RequestTip(user, msg.Text);

        if (!_recentMessages.TryGetValue(user, out var recent))
            _recentMessages[user] = recent = new List<DateTime>();

        if (recent.Count >= MaxRecentMessages)
            recent.RemoveAt(0);
        recent.Add(DateTime.UtcNow);
    }

    private int NewerMessages(Briefing briefing)
    {
        return _recentMessages.TryGetValue(briefing.Channel, out var recent)
            ? recent.Count(at => at > briefing.InputUntil + NewerSlack)
            : 0;
    }

    private int? CurrentRound()
    {
        var roundId = _gameTicker.RoundDatabaseId;
        return roundId == 0 ? null : roundId;
    }

    private async Task PollJobs()
    {
        try
        {
            _serverId ??= (await _serverDbEntry.ServerEntity).Id;
            var after = _jobsAfter ?? DateTime.UtcNow - JobsLookback;
            var rows = await _db.GetAdminAssistJobs(_serverId.Value, after - JobsOverlap, PollLimit);
            if (_jobsFailed)
                _sawmill.Info("Reading Admin Assist jobs works again.");
            _jobsFailed = false;
            _jobsAfter = after;
            foreach (var row in rows)
            {
                var updatedAt = DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc);
                if (_jobsAfter < updatedAt)
                    _jobsAfter = updatedAt;

                var seen = (row.State, row.Detail, row.Kind);
                if (_seenJobs.TryGetValue(row.JobId, out var last) && last == seen)
                    continue;

                _seenJobs[row.JobId] = seen;
                JobChanged(row);
            }

            foreach (var id in _seenJobs.Keys.Where(id => rows.All(r => r.JobId != id)).Order().SkipLast(PollLimit * 2).ToList())
            {
                _seenJobs.Remove(id);
            }
        }
        catch (Exception e)
        {
            if (!_jobsFailed)
                _sawmill.Warning($"Could not read Admin Assist jobs: {e.Message}");
            _jobsFailed = true;
        }
    }

    private void JobChanged(AdminAssistJobRow row)
    {
        if (ParseState(row.State) is not { } state)
            return;

        var channel = new NetUserId(row.OwnerUserId);
        var pending = row.Trigger == ManualTrigger ? _requested.GetValueOrDefault(channel) : null;
        if (pending != null)
        {
            if (IsRunning(state))
                _requested[channel] = pending with { Until = _timing.RealTime + RequestWait };
            else
                _requested.Remove(channel);
        }

        var detail = row.Detail.Length > MaxLogLineLength ? row.Detail[..MaxLogLineLength] : row.Detail;
        SendJob(new AdminAssistJobEvent(
            channel,
            state,
            detail,
            row.Kind,
            pending?.AdminName,
            row.Trigger == AutoTrigger));
    }

    private void SendJob(AdminAssistJobEvent job)
    {
        _jobs[job.Channel] = job;
        foreach (var admin in AHelpAdmins())
        {
            RaiseNetworkEvent(job, admin);
        }
    }

    private void SendJobs(ICommonSession session)
    {
        foreach (var job in _jobs.Values.Where(job => IsRunning(job.State) || job.State == AdminAssistJobState.Triaged))
        {
            RaiseNetworkEvent(job, session);
        }
    }

    private static bool IsRunning(AdminAssistJobState state)
    {
        return state is AdminAssistJobState.Queued or AdminAssistJobState.WaitingTyping or AdminAssistJobState.Generating;
    }

    public static AdminAssistJobState? ParseState(string state)
    {
        return state switch
        {
            "queued" => AdminAssistJobState.Queued,
            "waiting_typing" => AdminAssistJobState.WaitingTyping,
            "generating" => AdminAssistJobState.Generating,
            "done" => AdminAssistJobState.Done,
            "empty" => AdminAssistJobState.Empty,
            "failed" => AdminAssistJobState.Failed,
            "triaged" => AdminAssistJobState.Triaged,
            _ => null,
        };
    }

    private async void SendRequest(
        AHelpTicketRequestKind kind,
        NetUserId channel,
        ICommonSession admin,
        int? roundId,
        bool typing = false,
        long? summaryId = null,
        string? text = null)
    {
        var request = new AHelpTicketRequest
        {
            RoundId = roundId,
            TicketOwnerUserId = channel,
            AdminUserId = admin.UserId,
            Kind = kind,
            RequestedAt = DateTime.UtcNow,
            PlayerTyping = typing,
            SummaryId = summaryId,
            Text = text,
        };

        try
        {
            request.ServerId = (await _serverDbEntry.ServerEntity).Id;
            await _db.AddAHelpTicketRequest(request);
        }
        catch (Exception e)
        {
            _sawmill.Error($"Could not store the Admin Assist {kind} request of {admin.Name}: {e.Message}");
            if (kind != AHelpTicketRequestKind.Briefing)
                return;

            _requested.Remove(channel);
            SendJob(new AdminAssistJobEvent(
                channel,
                AdminAssistJobState.Failed,
                Loc.GetString("admin-assist-job-not-stored"),
                null,
                admin.Name,
                false));
        }
    }
}

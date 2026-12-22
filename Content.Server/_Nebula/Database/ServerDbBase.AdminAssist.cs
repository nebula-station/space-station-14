// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Threading.Tasks;
using Content.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Content.Server.Database;

public sealed class AdminAssistBriefingRow
{
    [Column("summary_id")] public long SummaryId { get; set; }
    [Column("owner_user_id")] public Guid OwnerUserId { get; set; }
    [Column("created_at")] public DateTime CreatedAt { get; set; }

    [Column("window_from")] public DateTime WindowFrom { get; set; }
    [Column("window_to")] public DateTime WindowTo { get; set; }
    [Column("input_until")] public DateTime InputUntil { get; set; }
    [Column("logs_round_id")] public int? LogsRoundId { get; set; }
    [Column("logs_round_number")] public int? LogsRoundNumber { get; set; }
    [Column("fields")] public string Fields { get; set; } = default!;
    [Column("priority")] public string? Priority { get; set; }
    [Column("unreliable")] public bool Unreliable { get; set; }

    [Column("citations")] public string Citations { get; set; } = default!;

    [Column("participants")] public Guid[] Participants { get; set; } = [];
}

public sealed class AdminAssistJobRow
{
    [Column("job_id")] public long JobId { get; set; }
    [Column("request_id")] public int? RequestId { get; set; }
    [Column("owner_user_id")] public Guid OwnerUserId { get; set; }
    [Column("round_id")] public int? RoundId { get; set; }
    [Column("trigger")] public string Trigger { get; set; } = default!;
    [Column("state")] public string State { get; set; } = default!;
    [Column("detail")] public string Detail { get; set; } = default!;
    [Column("kind")] public string? Kind { get; set; }
    [Column("updated_at")] public DateTime UpdatedAt { get; set; }
}

public sealed class AdminAssistAskRow
{
    [Column("ask_id")] public long AskId { get; set; }
    [Column("owner_user_id")] public Guid? OwnerUserId { get; set; }
    [Column("summary_id")] public long? SummaryId { get; set; }
    [Column("admin_user_id")] public Guid AdminUserId { get; set; }
    [Column("question")] public string Question { get; set; } = default!;
    [Column("state")] public string State { get; set; } = default!;
    [Column("detail")] public string Detail { get; set; } = default!;
    [Column("answer")] public string Answer { get; set; } = default!;
    [Column("sources")] public string Sources { get; set; } = default!;
    [Column("steps")] public string Steps { get; set; } = default!;
    [Column("updated_at")] public DateTime UpdatedAt { get; set; }
}

public sealed class AdminAssistProposalRow
{
    [Column("proposal_id")] public long ProposalId { get; set; }
    [Column("owner_user_id")] public Guid OwnerUserId { get; set; }
    [Column("admin_user_id")] public Guid? AdminUserId { get; set; }
    [Column("kind")] public string Kind { get; set; } = default!;
    [Column("question")] public string Question { get; set; } = default!;
    [Column("answer")] public string Answer { get; set; } = default!;
    [Column("unsure")] public bool Unsure { get; set; }
    [Column("updates")] public long? Updates { get; set; }
}

public sealed class AdminAssistQueueRow
{
    [Column("item")] public string Item { get; set; } = default!;
    [Column("id")] public long Id { get; set; }
    [Column("title")] public string Title { get; set; } = default!;
    [Column("body")] public string Body { get; set; } = default!;
    [Column("unsure")] public bool Unsure { get; set; }
}

public sealed record AdminLogLine(string Message, DateTime Date);

public sealed record AdminLogTimelineLine(int Id, LogImpact Impact, string Message, DateTime Date);

public abstract partial class ServerDbBase
{
    public virtual Task<List<AdminAssistBriefingRow>> GetAdminAssistBriefings(int roundId, long afterSummaryId, int limit)
    {
        return Task.FromResult(new List<AdminAssistBriefingRow>());
    }

    public virtual Task<List<AdminAssistJobRow>> GetAdminAssistJobs(int serverId, DateTime after, int limit)
    {
        return Task.FromResult(new List<AdminAssistJobRow>());
    }

    public virtual Task<List<AdminAssistAskRow>> GetAdminAssistAsks(int serverId, DateTime after, int limit)
    {
        return Task.FromResult(new List<AdminAssistAskRow>());
    }

    public virtual Task<List<AdminAssistProposalRow>> GetAdminAssistProposals(int serverId, long afterId, DateTime since, int limit)
    {
        return Task.FromResult(new List<AdminAssistProposalRow>());
    }

    public virtual Task<List<AdminAssistQueueRow>> GetAdminAssistQueue(int limit)
    {
        return Task.FromResult(new List<AdminAssistQueueRow>());
    }

    public async Task<Dictionary<int, AdminLogLine>> GetAdminLogLines(int roundId, List<int> logIds)
    {
        await using var db = await GetDb();

        return await db.DbContext.AdminLog
            .AsNoTracking()
            .Where(log => log.RoundId == roundId && logIds.Contains(log.Id))
            .ToDictionaryAsync(log => log.Id, log => new AdminLogLine(log.Message, log.Date));
    }

    private static readonly List<LogType> AdminAssistTimelineSkippedTypes =
    [
        LogType.Chat,
        LogType.Erp,
        LogType.ChatRateLimited,
        LogType.RateLimited,
        LogType.AdminCommands,
        LogType.AdminMessage,
        LogType.AdminFollow,
        LogType.GhostWarp,
        LogType.Connection,
        LogType.Vote,
        LogType.RoundStartJoin,
        LogType.LateJoin,
        LogType.Respawn,
        LogType.GhostRoleTaken,
        LogType.AntagSelection,
        LogType.Identity,
        LogType.Mind,
        LogType.Action,
    ];

    public async Task<List<AdminLogTimelineLine>> GetAdminAssistTimeline(
        int roundId,
        List<Guid> players,
        DateTime after,
        DateTime before,
        int limit)
    {
        await using var db = await GetDb();

        return await db.DbContext.AdminLog
            .AsNoTracking()
            .Where(log => log.RoundId == roundId
                          && log.Date >= after
                          && log.Date <= before
                          && log.Impact >= LogImpact.Medium
                          && !AdminAssistTimelineSkippedTypes.Contains(log.Type)
                          && log.Players.Any(p => players.Contains(p.PlayerUserId)))
            .OrderByDescending(log => log.Players.Count(p => players.Contains(p.PlayerUserId)) >= 2)
            .ThenByDescending(log => log.Impact)
            .ThenBy(log => log.Date)
            .Take(limit)
            .Select(log => new AdminLogTimelineLine(log.Id, log.Impact, log.Message, log.Date))
            .ToListAsync();
    }

    public async Task<bool> AddAHelpBriefingVote(AHelpBriefingVote vote)
    {
        await using var db = await GetDb();

        if (await db.DbContext.AHelpBriefingVote.AnyAsync(v =>
                v.SummaryId == vote.SummaryId && v.AdminUserId == vote.AdminUserId))
            return false;

        db.DbContext.AHelpBriefingVote.Add(vote);
        try
        {
            await db.DbContext.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return false;
        }

        return true;
    }

    public async Task<List<long>> GetAHelpBriefingVotes(Guid admin, List<long> summaryIds)
    {
        await using var db = await GetDb();

        return await db.DbContext.AHelpBriefingVote
            .AsNoTracking()
            .Where(v => v.AdminUserId == admin && summaryIds.Contains(v.SummaryId))
            .Select(v => v.SummaryId)
            .ToListAsync();
    }

    public async Task AddAHelpTicketRequest(AHelpTicketRequest request)
    {
        await using var db = await GetDb();

        db.DbContext.AHelpTicketRequest.Add(request);
        await db.DbContext.SaveChangesAsync();
    }
}

public sealed partial class ServerDbPostgres
{
    public override async Task<List<AdminAssistBriefingRow>> GetAdminAssistBriefings(
        int roundId,
        long afterSummaryId,
        int limit)
    {
        await using var db = await GetDbImpl();

        return await db.PgDbContext.Database.SqlQuery<AdminAssistBriefingRow>($"""
SELECT s.summary_id, s.owner_user_id, s.created_at, s.window_from, s.window_to, s.input_until, s.logs_round_id,
       r.number AS logs_round_number, s.fields::text AS fields, s.priority, s.unreliable, s.citations::text AS citations, s.participants
FROM admin_assist.ahelp_summary AS s
LEFT JOIN round AS r ON r.round_id = s.logs_round_id
WHERE s.round_id = {roundId} AND s.summary_id > {afterSummaryId} AND s.owner_user_id IS NOT NULL AND s.input_until IS NOT NULL
ORDER BY s.summary_id
LIMIT {limit}
""").ToListAsync();
    }

    public override async Task<List<AdminAssistJobRow>> GetAdminAssistJobs(int serverId, DateTime after, int limit)
    {
        await using var db = await GetDbImpl();

        return await db.PgDbContext.Database.SqlQuery<AdminAssistJobRow>($"""
SELECT job_id, request_id, owner_user_id, round_id, trigger, state, detail, kind, updated_at
FROM admin_assist.ahelp_briefing_job
WHERE server_id = {serverId} AND updated_at > {after}
ORDER BY updated_at
LIMIT {limit}
""").ToListAsync();
    }

    public override async Task<List<AdminAssistAskRow>> GetAdminAssistAsks(int serverId, DateTime after, int limit)
    {
        await using var db = await GetDbImpl();

        return await db.PgDbContext.Database.SqlQuery<AdminAssistAskRow>($"""
SELECT ask_id, owner_user_id, summary_id, admin_user_id, question, state, detail, answer, sources::text AS sources, steps::text AS steps, updated_at
FROM admin_assist.ahelp_ask
WHERE server_id = {serverId} AND updated_at > {after}
ORDER BY updated_at
LIMIT {limit}
""").ToListAsync();
    }

    public override async Task<List<AdminAssistProposalRow>> GetAdminAssistProposals(
        int serverId,
        long afterId,
        DateTime since,
        int limit)
    {
        await using var db = await GetDbImpl();

        return await db.PgDbContext.Database.SqlQuery<AdminAssistProposalRow>($"""
SELECT proposal_id, owner_user_id, admin_user_id, kind, question, answer, unsure, updates
FROM admin_assist.proposal
WHERE server_id = {serverId} AND proposal_id > {afterId} AND created_at > {since} AND state = 'new' AND kind IN ('faq', 'issue')
ORDER BY proposal_id
LIMIT {limit}
""").ToListAsync();
    }

    public override async Task<List<AdminAssistQueueRow>> GetAdminAssistQueue(int limit)
    {
        await using var db = await GetDbImpl();

        return await db.PgDbContext.Database.SqlQuery<AdminAssistQueueRow>($"""
(SELECT CASE kind WHEN 'testcase' THEN 'testcase' ELSE 'proposal' END AS item, proposal_id AS id, question AS title, answer AS body, unsure
 FROM admin_assist.proposal WHERE state IN ('new', 'queued') AND kind <> 'none' ORDER BY proposal_id DESC LIMIT {limit})
UNION ALL
(SELECT 'entry', entry_id, question, answer, unsure
 FROM admin_assist.knowledge_entry WHERE NOT checked AND NOT deleted ORDER BY entry_id DESC LIMIT {limit})
UNION ALL
(SELECT 'report', report_id, title, body, false
 FROM admin_assist.bug_report WHERE state = 'new' ORDER BY report_id DESC LIMIT {limit})
""").ToListAsync();
    }
}

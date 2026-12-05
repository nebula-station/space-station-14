// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Database;
using Content.Shared.Eui;
using Robust.Shared.Network;
using Robust.Shared.Serialization;

namespace Content.Shared._Nebula.Administration;

[Serializable, NetSerializable]
public sealed class AdminAssistBriefingEvent(
    NetUserId channel,
    long summaryId,
    int roundNumber,
    DateTime createdAt,
    AdminAssistBriefingData data,
    string? priority,
    bool unreliable,
    Dictionary<string, string> citedLines,
    HashSet<string> checkedCitations,
    List<NetUserId> participants,
    int newerMessages,
    bool voted) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly long SummaryId = summaryId;
    public readonly int RoundNumber = roundNumber;
    public readonly DateTime CreatedAt = createdAt;
    public readonly AdminAssistBriefingData Data = data;
    public readonly string? Priority = priority;
    public readonly bool Unreliable = unreliable;
    public readonly Dictionary<string, string> CitedLines = citedLines;
    public readonly HashSet<string> CheckedCitations = checkedCitations;
    public readonly List<NetUserId> Participants = participants;
    public readonly int NewerMessages = newerMessages;
    public readonly bool Voted = voted;
}

[Serializable, NetSerializable]
public sealed class AdminAssistBriefingData
{
    public string Kind = string.Empty;
    public string Title = string.Empty;
    public string Gist = string.Empty;
    public List<AdminAssistLine> Lines = new();
    public string? Confidence;
    public string? Draft;
    public string? DraftNo;
    public string? NoDraft;
    public List<AdminAssistSource> Sources = new();
    public List<AdminAssistStep> Steps = new();
    public string? ActionKind;
    public string? ActionPlayer;
    public string? Note;
}

[Serializable, NetSerializable]
public readonly record struct AdminAssistLine(string Label, string Text, AdminAssistLineMark Mark);

[Serializable, NetSerializable]
public readonly record struct AdminAssistSource(string Id, string Title, string Detail);

[Serializable, NetSerializable]
public readonly record struct AdminAssistStep(string Text, AdminAssistStepLink Link, string Value);

[Serializable, NetSerializable]
public enum AdminAssistStepLink : byte
{
    None,
    Logs,
    Url,
    Prototype,
}

[Serializable, NetSerializable]
public enum AdminAssistLineMark : byte
{
    None,
    Logs,
    Claims,
}

[Serializable, NetSerializable]
public enum AdminAssistJobState : byte
{
    Queued,
    WaitingTyping,
    Generating,
    Done,
    Empty,
    Failed,
    Triaged,
}

[Serializable, NetSerializable]
public sealed class AdminAssistJobEvent(
    NetUserId channel,
    AdminAssistJobState state,
    string detail,
    string? kind,
    string? adminName,
    bool automatic) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly AdminAssistJobState State = state;
    public readonly string Detail = detail;
    public readonly string? Kind = kind;
    public readonly string? AdminName = adminName;
    public readonly bool Automatic = automatic;
}

[Serializable, NetSerializable]
public sealed class AdminAssistOpenStepEvent(long summaryId, int step) : EntityEventArgs
{
    public readonly long SummaryId = summaryId;
    public readonly int Step = step;
}

[Serializable, NetSerializable]
public sealed class AdminAssistAskRequestEvent(long summaryId, string text) : EntityEventArgs
{
    public readonly long SummaryId = summaryId;
    public readonly string Text = text;
}

[Serializable, NetSerializable]
public sealed class AdminAssistAskEvent(
    long askId,
    NetUserId channel,
    long summaryId,
    string adminName,
    string question,
    AdminAssistJobState state,
    string detail,
    string answer,
    List<AdminAssistSource> sources,
    List<AdminAssistStep> steps) : EntityEventArgs
{
    public readonly long AskId = askId;
    public readonly NetUserId Channel = channel;
    public readonly long SummaryId = summaryId;
    public readonly string AdminName = adminName;
    public readonly string Question = question;
    public readonly AdminAssistJobState State = state;
    public readonly string Detail = detail;
    public readonly string Answer = answer;
    public readonly List<AdminAssistSource> Sources = sources;
    public readonly List<AdminAssistStep> Steps = steps;
}

[Serializable, NetSerializable]
public sealed class AdminAssistProposalEvent(
    long proposalId,
    NetUserId channel,
    string kind,
    string question,
    string answer,
    bool unsure,
    bool update) : EntityEventArgs
{
    public readonly long ProposalId = proposalId;
    public readonly NetUserId Channel = channel;
    public readonly string Kind = kind;
    public readonly string Question = question;
    public readonly string Answer = answer;
    public readonly bool Unsure = unsure;
    public readonly bool Update = update;
}

[Serializable, NetSerializable]
public enum AdminAssistQueueAction : byte
{
    ProposalSave,
    ProposalSkip,
    ProposalDrop,
    TestCaseSave,
    TestCaseDrop,
    EntryCheck,
    EntryDelete,
    ReportDone,
}

[Serializable, NetSerializable]
public sealed class AdminAssistDecisionEvent(
    AdminAssistQueueAction action,
    long id,
    string? question,
    string? answer) : EntityEventArgs
{
    public readonly AdminAssistQueueAction Action = action;
    public readonly long Id = id;
    public readonly string? Question = question;
    public readonly string? Answer = answer;
}

[Serializable, NetSerializable]
public sealed class AdminAssistQueueRequestEvent : EntityEventArgs;

[Serializable, NetSerializable]
public enum AdminAssistQueueKind : byte
{
    Proposal,
    TestCase,
    Entry,
    Report,
}

[Serializable, NetSerializable]
public readonly record struct AdminAssistQueueItem(
    AdminAssistQueueKind Kind,
    long Id,
    string Title,
    string Text,
    bool Unsure);

[Serializable, NetSerializable]
public sealed class AdminAssistQueueEvent(List<AdminAssistQueueItem> items, bool curator) : EntityEventArgs
{
    public readonly List<AdminAssistQueueItem> Items = items;
    public readonly bool Curator = curator;
}

[Serializable, NetSerializable]
public sealed class AdminAssistFactsRequestEvent(NetUserId channel) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
}

[Serializable, NetSerializable]
public sealed class AdminAssistFactsEvent(
    NetUserId channel,
    string? job,
    List<string> antags,
    List<string> objectives,
    string state,
    bool ssd,
    string? beacon,
    TimeSpan? inRound) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly string? Job = job;
    public readonly List<string> Antags = antags;
    public readonly List<string> Objectives = objectives;
    public readonly string State = state;
    public readonly bool Ssd = ssd;
    public readonly string? Beacon = beacon;
    public readonly TimeSpan? InRound = inRound;
}

[Serializable, NetSerializable]
public sealed class AdminAssistQuickRepliesEvent(List<(string Title, string Text)> replies) : EntityEventArgs
{
    public readonly List<(string Title, string Text)> Replies = replies;
}

[Serializable, NetSerializable]
public sealed class AdminAssistStopEvent(NetUserId channel) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
}

[Serializable, NetSerializable]
public sealed class AdminAssistHintEvent(NetUserId channel, string text) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly string Text = text;
}

[Serializable, NetSerializable]
public sealed class AdminAssistDraftInsertedEvent(long summaryId, bool refusal) : EntityEventArgs
{
    public readonly long SummaryId = summaryId;
    public readonly bool Refusal = refusal;
}

[Serializable, NetSerializable]
public sealed class AdminAssistProofreadRequestEvent(NetUserId channel, string text) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly string Text = text;
}

[Serializable, NetSerializable]
public sealed class AdminAssistTipsAskEvent : EntityEventArgs;

[Serializable, NetSerializable]
public sealed class AdminAssistTipsWantedEvent(List<string> tips) : EntityEventArgs
{
    public readonly List<string> Tips = tips;
}

[Serializable, NetSerializable]
public sealed class AdminAssistTipEvent(NetUserId channel, string tip) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly string Tip = tip;
}

[Serializable, NetSerializable]
public sealed class AdminAssistProofreadResultEvent(
    NetUserId channel,
    string original,
    string? text,
    int words,
    int marks,
    bool usedModel,
    string? layout) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly string Original = original;
    public readonly string? Text = text;
    public readonly int Words = words;
    public readonly int Marks = marks;
    public readonly bool UsedModel = usedModel;
    public readonly string? Layout = layout;
}

[Serializable, NetSerializable]
public sealed class AdminAssistVoteEvent(long summaryId, short vote) : EntityEventArgs
{
    public readonly long SummaryId = summaryId;
    public readonly short Vote = vote;
}

[Serializable, NetSerializable]
public sealed class AdminAssistOpenCitationEvent(long summaryId, string citation) : EntityEventArgs
{
    public readonly long SummaryId = summaryId;
    public readonly string Citation = citation;
}

[Serializable, NetSerializable]
public sealed class AdminAssistClaimEvent(NetUserId channel, bool take) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly bool Take = take;
}

[Serializable, NetSerializable]
public sealed class AdminAssistCloseTicketEvent(NetUserId channel) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
}

[Serializable, NetSerializable]
public sealed class AdminAssistRequestBriefingEvent(NetUserId channel) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
}

[Serializable, NetSerializable]
public sealed class AdminAssistTicketClosedEvent(NetUserId channel, long summaryId, string adminName) : EntityEventArgs
{
    public readonly NetUserId Channel = channel;
    public readonly long SummaryId = summaryId;
    public readonly string AdminName = adminName;
}

[Serializable, NetSerializable]
public sealed class AdminAssistClaimsEvent(Dictionary<NetUserId, AdminAssistClaim> claims) : EntityEventArgs
{
    public readonly Dictionary<NetUserId, AdminAssistClaim> Claims = claims;
}

[Serializable, NetSerializable]
public sealed class AdminAssistClaim(NetUserId admin, string adminName)
{
    public readonly NetUserId Admin = admin;
    public readonly string AdminName = adminName;
}

[Serializable, NetSerializable]
public sealed class AdminAssistOpenTicketLogsEvent(long summaryId) : EntityEventArgs
{
    public readonly long SummaryId = summaryId;
}

[Serializable, NetSerializable]
public sealed class AdminAssistTimelineRequestEvent(long summaryId) : EntityEventArgs
{
    public readonly long SummaryId = summaryId;
}

[Serializable, NetSerializable]
public sealed class AdminAssistTimelineEvent(long summaryId, List<AdminAssistTimelineEntry> entries) : EntityEventArgs
{
    public readonly long SummaryId = summaryId;
    public readonly List<AdminAssistTimelineEntry> Entries = entries;
}

[Serializable, NetSerializable]
public enum AdminAssistTimelineKind : byte
{
    Log,
    TicketOpened,
    LastMessage,
}

[Serializable, NetSerializable]
public sealed class AdminAssistTimelineEntry(
    DateTime time,
    AdminAssistTimelineKind kind,
    LogImpact impact,
    string text,
    bool cited)
{
    public readonly DateTime Time = time;
    public readonly AdminAssistTimelineKind Kind = kind;
    public readonly LogImpact Impact = impact;
    public readonly string Text = text;

    public readonly bool Cited = cited;
}

[Serializable, NetSerializable]
public sealed class AdminAssistLogFocusMessage(
    int roundNumber,
    List<Guid> players,
    DateTime after,
    DateTime before,
    HashSet<int> citedLogIds) : EuiMessageBase
{
    public readonly int RoundNumber = roundNumber;

    public readonly List<Guid> Players = players;

    public readonly DateTime After = after;

    public readonly DateTime Before = before;

    public readonly HashSet<int> CitedLogIds = citedLogIds;
}

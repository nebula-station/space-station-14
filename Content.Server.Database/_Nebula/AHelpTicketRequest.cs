// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Content.Server.Database;

[Table("ahelp_ticket_request")]
[Index(nameof(RequestedAt))]
public sealed class AHelpTicketRequest
{
    [Key, DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    [ForeignKey(nameof(Round))] public int? RoundId { get; set; }
    public Round? Round { get; set; }

    [ForeignKey(nameof(Server))] public int ServerId { get; set; }
    public Server Server { get; set; } = default!;

    public Guid TicketOwnerUserId { get; set; }

    public Guid AdminUserId { get; set; }

    public AHelpTicketRequestKind Kind { get; set; }

    public DateTime RequestedAt { get; set; }

    public bool PlayerTyping { get; set; }

    public long? SummaryId { get; set; }

    public string? Text { get; set; }
}

public enum AHelpTicketRequestKind : short
{
    Close = 1,

    Briefing = 2,

    Claim = 3,

    Release = 4,

    DraftInserted = 5,

    Hint = 6,

    Stop = 7,

    EventBrief = 8,

    ProposalSave = 9,

    ProposalSkip = 10,

    EntryCheck = 11,

    EntryDelete = 12,

    ReportDone = 13,

    Ask = 14,

    Assist = 15,

    ProposalDrop = 16,

    TestCaseSave = 17,

    TestCaseDrop = 18,
}

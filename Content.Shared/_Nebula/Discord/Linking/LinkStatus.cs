// SPDX-FileCopyrightText: 2026 Lytheriia
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared._Nebula.Roles;

namespace Content.Shared._Nebula.Discord.Linking;

public sealed class LinkStatus
{
    public bool Linked { get; set; }
    public string? DiscordId { get; set; }
    public PlaytimeAccess PlaytimeAccess { get; set; }
}

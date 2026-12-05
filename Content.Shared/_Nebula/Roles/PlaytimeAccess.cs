// SPDX-FileCopyrightText: 2026 DefinitelyNotMori
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Roles;
using Robust.Shared.Prototypes;

namespace Content.Shared._Nebula.Roles;

public enum PlaytimeAccess : byte
{
    Normal,
    NonCommand,
    All,
}

public static class PlaytimeAccessExtensions
{
    private static readonly ProtoId<DepartmentPrototype> CommandDepartment = "Command";

    public static bool Bypasses(this PlaytimeAccess access, JobRequirement requirement)
    {
        return (access is PlaytimeAccess.NonCommand or PlaytimeAccess.All)
            && requirement is OverallPlaytimeRequirement or RoleTimeRequirement or DepartmentTimeRequirement;
    }

    public static PlaytimeAccess ForJob(this PlaytimeAccess access, IPrototypeManager prototypes, ProtoId<JobPrototype> job)
    {
        if (access == PlaytimeAccess.NonCommand
            && (!prototypes.TryIndex(CommandDepartment, out var command) || command.Roles.Contains(job)))
        {
            return PlaytimeAccess.Normal;
        }

        return access;
    }
}

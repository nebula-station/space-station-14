// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Server._Nebula.Administration.Systems;
using Content.Server.Administration;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server._Nebula.Administration;

[AdminCommand(AdminFlags.Adminhelp)]
public sealed partial class AssistBriefCommand : LocalizedEntityCommands
{
    [Dependency] private AdminAssistBriefingSystem _briefing = default!;

    public override string Command => "assistbrief";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (shell.Player is not { } player)
        {
            shell.WriteError(Loc.GetString("shell-cannot-run-command-from-server"));
            return;
        }

        var text = argStr.Length > Command.Length ? argStr[Command.Length..].Trim().Trim('"') : string.Empty;
        shell.WriteLine(Loc.GetString(_briefing.SetEventBrief(player, text)
            ? text.Length == 0 ? "cmd-assistbrief-cleared" : "cmd-assistbrief-set"
            : "cmd-assistbrief-failed"));
    }
}

// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Console;

namespace Content.Client._Nebula.Administration;

public sealed partial class AssistQueueCommand : LocalizedEntityCommands
{
    [Dependency] private AdminAssistBriefingSystem _briefing = default!;

    public override string Command => "assistqueue";

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        _briefing.OpenQueue();
    }
}

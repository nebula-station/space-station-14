// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Shared._Nebula.Administration;
using Content.Shared.Administration;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._Nebula.Administration;

public sealed class AdminAssistFactsStrip : BoxContainer
{
    private readonly Label _label;

    public AdminAssistFactsStrip()
    {
        Orientation = LayoutOrientation.Horizontal;
        Margin = new Thickness(0, 0, 0, 2);
        _label = new Label
        {
            HorizontalExpand = true,
            ClipText = true,
            MouseFilter = MouseFilterMode.Pass,
            StyleClasses = { "LabelSubText" },
        };
        AddChild(_label);
    }

    public void SetFacts(AdminAssistFactsEvent facts, PlayerInfo? player)
    {
        _label.Text = Text(facts, player);
        _label.ToolTip = string.Join('\n', facts.Objectives.Prepend(_label.Text));
    }

    public static string Text(AdminAssistFactsEvent facts, PlayerInfo? player)
    {
        var parts = new List<string>();
        if (facts.Job is { } job)
            parts.Add(job);
        if (facts.Antags.Count > 0)
            parts.Add(Loc.GetString("admin-assist-facts-antag", ("roles", string.Join(", ", facts.Antags))));
        if (facts.Objectives.Count > 0)
            parts.Add(Loc.GetString("admin-assist-facts-objectives", ("count", facts.Objectives.Count)));
        parts.Add(Loc.GetString(facts.Ssd ? "admin-assist-facts-ssd" : $"admin-assist-facts-{facts.State}"));
        if (facts.Beacon is { } beacon)
            parts.Add(beacon);
        if (facts.InRound is { } inRound)
            parts.Add(Loc.GetString("admin-assist-facts-in-round", ("time", AdminAssistWaitLabel.Format(inRound))));
        if (player?.OverallPlaytime is { } playtime)
            parts.Add(Loc.GetString("admin-assist-facts-playtime", ("hours", (int) playtime.TotalHours)));
        return string.Join(" · ", parts);
    }
}

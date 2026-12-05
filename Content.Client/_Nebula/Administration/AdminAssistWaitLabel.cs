// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Client.UserInterface.Controls;
using Robust.Shared.Timing;

namespace Content.Client._Nebula.Administration;

public sealed class AdminAssistWaitLabel : Label
{
    public static readonly TimeSpan TooLong = TimeSpan.FromMinutes(3);

    private readonly IGameTiming _timing;
    private readonly TimeSpan _since;

    public AdminAssistWaitLabel(IGameTiming timing, TimeSpan since)
    {
        _timing = timing;
        _since = since;
        Margin = new Thickness(4, 0);
        MouseFilter = MouseFilterMode.Pass;
        ToolTip = Loc.GetString("admin-assist-wait-tooltip");
        UpdateTime();
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        UpdateTime();
    }

    private void UpdateTime()
    {
        var waited = _timing.RealTime - _since;
        var text = Format(waited);
        if (Text == text)
            return;

        Text = text;
        FontColorOverride = waited >= TooLong ? Color.Red : Color.Gray;
    }

    public static string Format(TimeSpan waited)
    {
        return waited.TotalHours >= 1
            ? $"{(int) waited.TotalHours}:{waited.Minutes:00}:{waited.Seconds:00}"
            : $"{waited.Minutes}:{waited.Seconds:00}";
    }
}

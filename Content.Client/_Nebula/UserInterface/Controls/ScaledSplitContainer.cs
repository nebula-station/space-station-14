// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Numerics;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._Nebula.UserInterface.Controls;

public sealed class ScaledSplitContainer : SplitContainer
{
    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        var measured = base.MeasureOverride(availableSize);
        if (ChildCount < 3)
            return measured;

        var first = GetChild(0).DesiredSize;
        var second = GetChild(1).DesiredSize;

        return Orientation == SplitOrientation.Vertical
            ? new Vector2(MathF.Max(first.X, second.X), first.Y + SplitWidth + second.Y)
            : new Vector2(first.X + SplitWidth + second.X, MathF.Max(first.Y, second.Y));
    }
}

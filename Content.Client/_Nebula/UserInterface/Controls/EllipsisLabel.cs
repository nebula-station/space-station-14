// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Numerics;
using System.Text;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._Nebula.UserInterface.Controls;

public sealed class EllipsisLabel : Label
{
    private const string Ellipsis = "…";

    private string _full = string.Empty;
    private float _fittedWidth = -1;

    public EllipsisLabel()
    {
        ClipText = true;
    }

    public string FullText
    {
        get => _full;
        set
        {
            if (_full == value)
                return;

            _full = value;
            _fittedWidth = -1;
            Text = value;
            InvalidateArrange();
        }
    }

    protected override Vector2 ArrangeOverride(Vector2 finalSize)
    {
        if (!MathHelper.CloseTo(_fittedWidth, finalSize.X))
        {
            _fittedWidth = finalSize.X;
            var fitted = Fit(finalSize.X * UIScale);
            if (Text != fitted)
                Text = fitted;
        }

        return base.ArrangeOverride(finalSize);
    }

    private string Fit(float width)
    {
        var font = FontOverride
                   ?? (TryGetStyleProperty<Font>(StylePropertyFont, out var styled) ? styled : null)
                   ?? IoCManager.Resolve<IUserInterfaceManager>().ThemeDefaults.LabelFont;

        if (Measure(font, _full) <= width)
            return _full;

        var budget = width - Measure(font, Ellipsis);
        var builder = new StringBuilder();
        var used = 0f;
        foreach (var rune in _full.EnumerateRunes())
        {
            var advance = font.TryGetCharMetrics(rune, UIScale, out var metrics) ? metrics.Advance : 0;
            if (used + advance > budget)
                break;

            used += advance;
            builder.Append(rune.ToString());
        }

        return builder.ToString().TrimEnd(' ', '·') + Ellipsis;
    }

    private float Measure(Font font, string text)
    {
        var total = 0f;
        foreach (var rune in text.EnumerateRunes())
        {
            if (font.TryGetCharMetrics(rune, UIScale, out var metrics))
                total += metrics.Advance;
        }

        return total;
    }
}

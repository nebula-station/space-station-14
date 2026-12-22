// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Utility;

namespace Content.Client._Nebula.Administration;

public sealed class AdminAssistFoldLine : ContainerButton
{
    private readonly Color? _color;
    private string _text;
    private bool _open;

    public event Action<bool>? OnFolded;

    public AdminAssistFoldLine(string text, Color? color = null, bool open = false)
    {
        _text = text;
        _color = color;
        _open = open;
        HorizontalExpand = true;
        OnPressed += _ =>
        {
            _open = !_open;
            Render();
            OnFolded?.Invoke(_open);
        };
        Render();
    }

    public void SetText(string text)
    {
        _text = text;
        Render();
    }

    private void Render()
    {
        RemoveAllChildren();
        ToolTip = Loc.GetString(_open ? "admin-assist-step-fold" : "admin-assist-step-unfold");
        if (_open)
        {
            var message = new FormattedMessage();
            message.PushColor(_color ?? Color.LightGray);
            message.AddText(_text);
            message.Pop();
            var rich = new RichTextLabel { HorizontalExpand = true };
            rich.SetMessage(message);
            AddChild(rich);
            return;
        }

        AddChild(new Label { Text = _text, ClipText = true, HorizontalExpand = true, FontColorOverride = _color, StyleClasses = { "LabelSubText" } });
    }
}

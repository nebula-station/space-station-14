// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using System.Numerics;
using Content.Shared._Nebula.Administration;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Utility;

namespace Content.Client._Nebula.Administration;

public sealed class AdminAssistQueueWindow : DefaultWindow
{
    private readonly BoxContainer _list;
    private bool _curator;

    public event Action<AdminAssistQueueAction, long, string?, string?>? OnDecision;

    public AdminAssistQueueWindow()
    {
        Title = Loc.GetString("admin-assist-queue-title");
        MinSize = new Vector2(620, 420);
        _list = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Vertical, HorizontalExpand = true };
        var scroll = new ScrollContainer { HScrollEnabled = false, VerticalExpand = true };
        scroll.AddChild(_list);
        Contents.AddChild(scroll);
    }

    public void SetItems(List<AdminAssistQueueItem> items, bool curator)
    {
        _curator = curator;
        _list.RemoveAllChildren();
        if (items.Count == 0)
            _list.AddChild(new Label { Text = Loc.GetString("admin-assist-queue-empty") });

        foreach (var group in items.GroupBy(item => item.Kind).OrderBy(group => group.Key))
        {
            _list.AddChild(new Label
            {
                Text = Loc.GetString($"admin-assist-queue-{group.Key.ToString().ToLowerInvariant()}"),
                StyleClasses = { "LabelKeyText" },
                Margin = new Thickness(0, 6, 0, 2),
            });
            foreach (var item in group)
            {
                _list.AddChild(Row(item));
            }
        }
    }

    private Control Row(AdminAssistQueueItem item)
    {
        var row = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Vertical, Margin = new Thickness(0, 0, 0, 6) };
        var buttons = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal };
        if (item.Kind == AdminAssistQueueKind.Proposal)
        {
            var question = new LineEdit { Text = item.Title, HorizontalExpand = true };
            var answer = new LineEdit { Text = item.Text, HorizontalExpand = true };
            row.AddChild(question);
            row.AddChild(answer);
            Add(row, buttons, "admin-assist-proposal-save", AdminAssistQueueAction.ProposalSave, item.Id, () => (
                question.Text == item.Title ? null : question.Text,
                answer.Text == item.Text ? null : answer.Text));
            Add(row, buttons, "admin-assist-queue-drop", AdminAssistQueueAction.ProposalDrop, item.Id);
        }
        else
        {
            var text = new RichTextLabel();
            var message = new FormattedMessage();
            message.AddText(item.Text.Length == 0 ? item.Title : $"{item.Title}\n{item.Text}");
            text.SetMessage(message);
            row.AddChild(text);
            switch (item.Kind)
            {
                case AdminAssistQueueKind.TestCase when _curator:
                    Add(row, buttons, "admin-assist-proposal-save", AdminAssistQueueAction.TestCaseSave, item.Id);
                    Add(row, buttons, "admin-assist-queue-drop", AdminAssistQueueAction.TestCaseDrop, item.Id);
                    break;
                case AdminAssistQueueKind.Entry when _curator:
                    Add(row, buttons, "admin-assist-queue-check", AdminAssistQueueAction.EntryCheck, item.Id);
                    Add(row, buttons, "admin-assist-queue-delete", AdminAssistQueueAction.EntryDelete, item.Id);
                    break;
                case AdminAssistQueueKind.Report when _curator:
                    Add(row, buttons, "admin-assist-queue-done", AdminAssistQueueAction.ReportDone, item.Id);
                    break;
            }
        }

        if (item.Unsure)
            buttons.AddChild(new Label { Text = Loc.GetString("admin-assist-proposal-unsure"), StyleClasses = { "LabelSubText" } });
        row.AddChild(buttons);
        return row;
    }

    private void Add(
        Control row,
        Control buttons,
        string text,
        AdminAssistQueueAction action,
        long id,
        Func<(string? Question, string? Answer)>? edited = null)
    {
        var button = new Button { Text = Loc.GetString(text) };
        button.OnPressed += _ =>
        {
            var (question, answer) = edited?.Invoke() ?? (null, null);
            OnDecision?.Invoke(action, id, question, answer);
            row.Visible = false;
        };
        buttons.AddChild(button);
    }
}

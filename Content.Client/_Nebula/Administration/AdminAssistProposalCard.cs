// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared._Nebula.Administration;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._Nebula.Administration;

public sealed class AdminAssistProposalCard : BoxContainer
{
    private readonly LineEdit _question;
    private readonly LineEdit _answer;
    private readonly BoxContainer _body;

    public AdminAssistProposalEvent Proposal { get; }

    public bool Expanded => _body.Visible;

    public event Action<long, string?, string?>? OnSave;

    public event Action<long>? OnSkip;

    public AdminAssistProposalCard(AdminAssistProposalEvent proposal)
    {
        Proposal = proposal;
        Orientation = LayoutOrientation.Vertical;
        Margin = new Thickness(0, 0, 0, 4);

        var title = Loc.GetString(proposal.Update
            ? "admin-assist-proposal-update"
            : $"admin-assist-proposal-{proposal.Kind}");
        if (proposal.Unsure)
            title += " · " + Loc.GetString("admin-assist-proposal-unsure");

        var look = new Button { Text = Loc.GetString("admin-assist-proposal-look") };
        var head = new BoxContainer { Orientation = LayoutOrientation.Horizontal };
        head.AddChild(new Label { Text = title, HorizontalExpand = true, ClipText = true, StyleClasses = { "LabelSubText" } });
        head.AddChild(look);
        AddChild(head);

        _question = new LineEdit { Text = proposal.Question, Editable = false, HorizontalExpand = true };
        _answer = new LineEdit { Text = proposal.Answer, Editable = false, HorizontalExpand = true };
        var save = new Button { Text = Loc.GetString("admin-assist-proposal-save"), StyleClasses = { "OpenRight" } };
        var edit = new Button { Text = Loc.GetString("admin-assist-proposal-edit"), StyleClasses = { "OpenBoth" } };
        var skip = new Button { Text = Loc.GetString("admin-assist-proposal-skip"), StyleClasses = { "OpenLeft" } };
        var buttons = new BoxContainer { Orientation = LayoutOrientation.Horizontal };
        buttons.AddChild(save);
        buttons.AddChild(edit);
        buttons.AddChild(skip);

        _body = new BoxContainer { Orientation = LayoutOrientation.Vertical, Visible = false };
        _body.AddChild(_question);
        _body.AddChild(_answer);
        _body.AddChild(buttons);
        AddChild(_body);

        look.OnPressed += _ =>
        {
            _body.Visible = !_body.Visible;
            look.Text = Loc.GetString(_body.Visible ? "admin-assist-briefing-hide" : "admin-assist-proposal-look");
        };
        edit.OnPressed += _ =>
        {
            _question.Editable = true;
            _answer.Editable = true;
            edit.Disabled = true;
            _answer.GrabKeyboardFocus();
        };
        skip.OnPressed += _ => OnSkip?.Invoke(proposal.ProposalId);
        save.OnPressed += _ => OnSave?.Invoke(
            proposal.ProposalId,
            _question.Text == proposal.Question ? null : _question.Text,
            _answer.Text == proposal.Answer ? null : _answer.Text);
    }
}

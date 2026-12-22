// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Client._Nebula.Administration;
using Content.Shared._Nebula.Administration;
using Content.Shared.Input;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Network;
using Robust.Shared.Utility;

namespace Content.Client.Administration.UI.Bwoink;

public sealed partial class BwoinkPanel
{
    private const int MaxProofreadLength = 1000;

    private AdminAssistBriefingSystem? _adminAssist;
    private NetUserId _adminAssistChannel;
    private Label? _proofreadNote;
    private Button? _proofreadUndo;
    private BoxContainer? _proofreadRow;
    private string? _adminAssistDraft;
    private string? _proofreadOriginal;
    private string? _proofreadReplacement;
    private string? _proofreadRequested;

    public void InitAdminAssist(AdminAssistBriefingSystem system, NetUserId channel)
    {
        if (_adminAssist != null)
            return;

        _adminAssist = system;
        _adminAssistChannel = channel;
        _proofreadNote = new Label { HorizontalExpand = true, ClipText = true, StyleClasses = { "LabelSubText" } };
        _proofreadUndo = new Button { Text = Loc.GetString("admin-assist-proofread-undo") };
        _proofreadUndo.OnPressed += _ => SwapProofread();
        _proofreadRow = new BoxContainer { Orientation = LayoutOrientation.Horizontal, Visible = false };
        _proofreadRow.AddChild(_proofreadNote);
        _proofreadRow.AddChild(_proofreadUndo);
        AddChild(_proofreadRow);
        _proofreadRow.SetPositionInParent(SenderLineEdit.GetPositionInParent());

        SenderLineEdit.OnTextChanged += args =>
        {
            if (_adminAssistDraft != null && args.Text != _adminAssistDraft)
                ForgetAdminAssistDraft();
        };
        SenderLineEdit.OnTextEntered += _ =>
        {
            ForgetAdminAssistDraft();
            HideProofread();
            _adminAssist?.Replied(_adminAssistChannel);
        };
        SenderLineEdit.OnKeyBindDown += args =>
        {
            if (args.Function == ContentKeyFunctions.AdminAssistProofread)
            {
                RequestProofread();
                args.Handle();
            }
            else if (args.Function == ContentKeyFunctions.AdminAssistProofreadUndo && _proofreadRow.Visible)
            {
                SwapProofread();
                args.Handle();
            }
        };
    }

    private void RequestProofread()
    {
        var text = SenderLineEdit.Text;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxProofreadLength)
            return;

        _proofreadRequested = text;
        ShowProofreadNote(Loc.GetString("admin-assist-proofread-running"), undo: false);
        _adminAssist?.Proofread(_adminAssistChannel, text);
    }

    public void ShowProofread(AdminAssistProofreadResultEvent result, bool send)
    {
        if (result.Original != _proofreadRequested)
            return;

        _proofreadRequested = null;
        if (SenderLineEdit.Text != result.Original)
        {
            HideProofread();
            return;
        }

        if (result.Layout is { } layout)
        {
            _proofreadOriginal = result.Original;
            _proofreadReplacement = layout;
            ShowProofreadNote(Loc.GetString("admin-assist-proofread-layout", ("text", layout)), undo: true, "admin-assist-proofread-replace");
            return;
        }

        if (result.Text is not { } text)
        {
            ShowProofreadNote(Loc.GetString("admin-assist-proofread-unavailable"), undo: false);
            return;
        }

        if (send && result.UsedModel)
        {
            HideProofread();
            SenderLineEdit.Clear();
            _messageSender.Invoke(text);
            return;
        }

        var changed = text != result.Original;
        _proofreadOriginal = text;
        _proofreadReplacement = result.Original;
        if (changed)
            SetProofreadText(text);

        var note = !result.UsedModel
            ? Loc.GetString("admin-assist-proofread-cleanup")
            : changed
                ? Loc.GetString("admin-assist-proofread-done", ("words", result.Words), ("marks", result.Marks))
                : Loc.GetString("admin-assist-proofread-nothing");
        ShowProofreadNote(note, changed);
    }

    private void SwapProofread()
    {
        if (_proofreadReplacement is { } text && SenderLineEdit.Text == _proofreadOriginal)
            SetProofreadText(text);

        HideProofread();
        SenderLineEdit.GrabKeyboardFocus();
    }

    private void SetProofreadText(string text)
    {
        SenderLineEdit.Text = text;
        SenderLineEdit.CursorPosition = text.Length;
    }

    private void ShowProofreadNote(string text, bool undo, string undoText = "admin-assist-proofread-undo")
    {
        if (_proofreadRow == null || _proofreadNote == null || _proofreadUndo == null)
            return;

        _proofreadNote.Text = text;
        _proofreadUndo.Text = Loc.GetString(undoText);
        _proofreadUndo.Visible = undo;
        _proofreadRow.Visible = true;
        if (!undo)
            _proofreadReplacement = null;
    }

    private void HideProofread()
    {
        if (_proofreadRow != null)
            _proofreadRow.Visible = false;
        _proofreadOriginal = null;
        _proofreadReplacement = null;
    }

    public bool NeedsDraftFocus { get; private set; }

    public bool TryInsertAdminAssistDraft(string draft)
    {
        if (SenderLineEdit.Text.Length > 0 && SenderLineEdit.Text != _adminAssistDraft)
            return false;

        HideProofread();
        SenderLineEdit.Text = draft;
        _adminAssistDraft = draft;
        SenderLineEdit.SelectAllOnFocus = true;
        SelectAdminAssistDraft();
        NeedsDraftFocus = true;
        return true;
    }

    public bool IsInput(Control control)
    {
        return control == SenderLineEdit;
    }

    public void FocusAdminAssistDraft()
    {
        NeedsDraftFocus = false;
        if (_adminAssistDraft == null || SenderLineEdit.Text != _adminAssistDraft)
            return;

        SelectAdminAssistDraft();
        SenderLineEdit.GrabKeyboardFocus();
    }

    private void SelectAdminAssistDraft()
    {
        SenderLineEdit.CursorPosition = SenderLineEdit.Text.Length;
        SenderLineEdit.SelectionStart = 0;
    }

    private void ForgetAdminAssistDraft()
    {
        _adminAssistDraft = null;
        NeedsDraftFocus = false;
        SenderLineEdit.SelectAllOnFocus = false;
    }

    public void SetAdminAssistDraft(string draft, bool focus = true)
    {
        ForgetAdminAssistDraft();
        HideProofread();
        SenderLineEdit.Text = draft;
        SenderLineEdit.CursorPosition = draft.Length;
        SenderLineEdit.SelectionStart = 0;
        if (!focus)
            return;
        SenderLineEdit.GrabKeyboardFocus();
    }

    private static readonly Color TipColor = Color.FromHex("#B48CF2");

    public void AddAdminAssistTip(string text)
    {
        var formatted = new FormattedMessage(1);
        formatted.PushColor(TipColor);
        formatted.AddText($"{DateTime.Now.ToShortTimeString()} {text}");
        formatted.Pop();
        TextOutput.AddMessage(formatted);
    }

    public void AddAdminAssistNote(string text)
    {
        var formatted = new FormattedMessage(1);
        formatted.PushColor(Color.Gray);
        formatted.AddText($"{DateTime.Now.ToShortTimeString()} {text}");
        formatted.Pop();
        TextOutput.AddMessage(formatted);
    }
}

// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared._Nebula.Administration;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Network;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Client._Nebula.Administration;

public sealed class AdminAssistJobLine : BoxContainer
{
    private static readonly Color FailedColor = Color.Orange;
    private static readonly Color StaleColor = Color.Gold;

    private static readonly string[] Spinner = { "◐", "◓", "◑", "◒" };
    private static readonly Color DoneColor = Color.FromHex("#8A8F98");

    private readonly BoxContainer _row;
    private readonly BoxContainer _steps;
    private Action<string>? _current;
    private readonly HashSet<string> _unfolded = new();
    private string _detail = string.Empty;
    private string _currentText = string.Empty;
    private float _spin;
    private int _frame = -1;
    private float _elapsed;
    private readonly Label _state;
    private readonly Label _stale;
    private readonly LineEdit _hint;
    private readonly Button _stop;
    private readonly Button _request;
    private readonly OptionButton _quick;
    private List<(string Title, string Text)> _replies = new();

    private bool _hasBriefing;
    private bool _running;
    private bool _failed;

    public NetUserId Channel { get; }

    public event Action<NetUserId>? OnRequest;

    public event Action<NetUserId>? OnStop;

    public event Action<NetUserId, string>? OnHint;

    public event Action<NetUserId, string>? OnQuickReply;

    public AdminAssistJobLine(NetUserId channel)
    {
        Channel = channel;
        Orientation = LayoutOrientation.Vertical;
        Margin = new Thickness(0, 0, 0, 4);
        _row = new BoxContainer { Orientation = LayoutOrientation.Horizontal };
        _steps = new BoxContainer { Orientation = LayoutOrientation.Vertical, Margin = new Thickness(8, 2, 0, 0), Visible = false };

        _state = new Label { HorizontalExpand = true, ClipText = true, StyleClasses = { "LabelSubText" } };
        _stale = new Label { FontColorOverride = StaleColor, Margin = new Thickness(0, 0, 6, 0), Visible = false };
        _hint = new LineEdit
        {
            PlaceHolder = Loc.GetString("admin-assist-hint-placeholder"),
            ToolTip = Loc.GetString("admin-assist-hint-tooltip"),
            MinWidth = 160,
            Visible = false,
        };
        _stop = new Button
        {
            Text = Loc.GetString("admin-assist-stop"),
            Margin = new Thickness(4, 0),
            Visible = false,
        };
        _quick = new OptionButton
        {
            ToolTip = Loc.GetString("admin-assist-quick-tooltip"),
            Margin = new Thickness(0, 0, 4, 0),
            Visible = false,
        };
        _quick.OnItemSelected += args =>
        {
            _quick.SelectId(0);
            if (args.Id > 0 && args.Id <= _replies.Count)
                OnQuickReply?.Invoke(Channel, _replies[args.Id - 1].Text);
        };
        _request = new Button { ToolTip = Loc.GetString("admin-assist-request-tooltip") };

        _request.OnPressed += _ => OnRequest?.Invoke(Channel);
        _stop.OnPressed += _ =>
        {
            _stop.Disabled = true;
            OnStop?.Invoke(Channel);
        };
        _hint.OnTextEntered += args =>
        {
            if (string.IsNullOrWhiteSpace(args.Text))
                return;

            OnHint?.Invoke(Channel, args.Text);
            _hint.Clear();
        };

        _row.AddChild(_state);
        _row.AddChild(_stale);
        _row.AddChild(_hint);
        _row.AddChild(_stop);
        _row.AddChild(_quick);
        _row.AddChild(_request);
        AddChild(_row);
        AddChild(_steps);
        UpdateButton();
    }

    public void SetQuickReplies(List<(string Title, string Text)> replies)
    {
        _replies = replies;
        _quick.Clear();
        _quick.AddItem(Loc.GetString("admin-assist-quick"), 0);
        for (var i = 0; i < replies.Count; i++)
        {
            _quick.AddItem(replies[i].Title, i + 1);
        }

        _quick.SelectId(0);
        _quick.Visible = replies.Count > 0;
    }

    public void SetHasBriefing(bool hasBriefing)
    {
        _hasBriefing = hasBriefing;
        UpdateButton();
    }

    public void SetNewer(int count)
    {
        _stale.Visible = count > 0;
        _stale.Text = Loc.GetString("admin-assist-stale", ("count", count));
    }

    public void SetJob(AdminAssistJobEvent? job, bool lost)
    {
        var wasRunning = _running;
        _running = job != null && !lost && IsRunning(job.State);
        if (_running && !wasRunning)
            _elapsed = 0;
        _failed = lost || job?.State == AdminAssistJobState.Failed;
        _state.Text = Text(job, lost);
        _state.ToolTip = _state.Text;
        _state.FontColorOverride = _failed ? FailedColor : null;
        ShowSteps(_running && job!.State == AdminAssistJobState.Generating ? job.Detail : string.Empty);
        _hint.Visible = _running;
        _stop.Visible = _running;
        if (!_running)
        {
            _stop.Disabled = false;
            _unfolded.Clear();
        }
        UpdateButton();
    }

    private void ShowSteps(string detail)
    {
        _detail = detail;
        var lines = detail.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        _steps.Visible = lines.Length > 0;
        _steps.RemoveAllChildren();
        _current = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var last = i == lines.Length - 1;
            var earlier = line.StartsWith('…');
            var text = earlier ? line : last ? $"{Spinner[0]} {line}" : $"✓ {line}";
            var item = new AdminAssistFoldLine(text, last ? null : DoneColor, _unfolded.Contains(line));
            item.OnFolded += open =>
            {
                if (open)
                    _unfolded.Add(line);
                else
                    _unfolded.Remove(line);
            };
            _steps.AddChild(item);
            if (last && !earlier)
            {
                _current = item.SetText;
                _currentText = line;
            }
        }
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (!_running)
            return;

        _elapsed += args.DeltaSeconds;
        _spin += args.DeltaSeconds;
        var frame = (int) (_spin * 6) % Spinner.Length;
        if (_current != null && frame != _frame)
            _current($"{Spinner[frame]} {_currentText}");
        _frame = frame;
        if (_steps.Visible)
            _state.Text = Loc.GetString("admin-assist-job-working", ("seconds", (int) _elapsed));
    }

    public static bool IsRunning(AdminAssistJobState state)
    {
        return state is AdminAssistJobState.Queued or AdminAssistJobState.WaitingTyping or AdminAssistJobState.Generating;
    }

    public static string Text(AdminAssistJobEvent? job, bool lost)
    {
        if (lost)
            return Loc.GetString("admin-assist-job-lost");

        switch (job?.State)
        {
            case AdminAssistJobState.Queued:
                return job.AdminName == null
                    ? Loc.GetString("admin-assist-job-queued-auto")
                    : Loc.GetString("admin-assist-job-queued", ("admin", job.AdminName));
            case AdminAssistJobState.WaitingTyping:
                return Loc.GetString("admin-assist-job-typing");
            case AdminAssistJobState.Generating:
                return job.Detail.Length == 0
                    ? Loc.GetString("admin-assist-job-generating")
                    : Loc.GetString("admin-assist-job-step", ("step", job.Detail));
            case AdminAssistJobState.Empty:
            case AdminAssistJobState.Failed:
                return job.Detail;
            case AdminAssistJobState.Triaged:
                return job.Detail.Length == 0
                    ? AdminAssistPriority.KindText(job.Kind)
                    : Loc.GetString("admin-assist-job-triaged", ("kind", AdminAssistPriority.KindText(job.Kind)), ("item", job.Detail));
            default:
                return string.Empty;
        }
    }

    private void UpdateButton()
    {
        _request.Disabled = _running;
        _request.Text = Loc.GetString(_running
            ? "admin-assist-request-pending"
            : _failed
                ? "admin-assist-request-retry"
                : _hasBriefing
                    ? "admin-assist-request-refresh"
                    : "admin-assist-request");
    }
}

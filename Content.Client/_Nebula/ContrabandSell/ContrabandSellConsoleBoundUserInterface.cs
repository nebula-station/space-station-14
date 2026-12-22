// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared._Nebula.ContrabandSell;
using Robust.Client.UserInterface;

namespace Content.Client._Nebula.ContrabandSell;

public sealed class ContrabandSellConsoleBoundUserInterface(EntityUid owner, Enum uiKey) : BoundUserInterface(owner, uiKey)
{
    [ViewVariables]
    private ContrabandSellConsoleWindow? _window;

    protected override void Open()
    {
        base.Open();

        _window = this.CreateWindow<ContrabandSellConsoleWindow>();
        _window.OnAppraise += () => SendMessage(new ContrabandSellAppraiseMessage());
        _window.OnSell += () => SendMessage(new ContrabandSellSellMessage());
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);

        if (state is ContrabandSellConsoleState sellState)
            _window?.UpdateState(sellState);
    }
}

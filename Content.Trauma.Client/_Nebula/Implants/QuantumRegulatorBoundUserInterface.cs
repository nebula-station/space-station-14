// SPDX-FileCopyrightText: 2026 Lytheriia
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Client.UserInterface.Controls;
using Content.Trauma.Shared._Nebula.Implants.Cyberpunk;
using Robust.Client.UserInterface;

namespace Content.Trauma.Client._Nebula.Implants;

/// <summary>
/// Radial menu of the recharging implants the quantum regulator can reset.
/// </summary>
public sealed partial class QuantumRegulatorBoundUserInterface(EntityUid owner, Enum uiKey) : BoundUserInterface(owner, uiKey)
{
    private SimpleRadialMenu? _menu;

    protected override void Open()
    {
        base.Open();

        _menu = this.CreateWindow<SimpleRadialMenu>();
        if (State is QuantumRegulatorBoundUiState state)
            Populate(state);
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);

        if (state is QuantumRegulatorBoundUiState cast)
            Populate(cast);
    }

    private void Populate(QuantumRegulatorBoundUiState state)
    {
        if (_menu == null)
            return;

        var options = new List<RadialMenuOptionBase>(state.Entries.Count);
        foreach (var entry in state.Entries)
        {
            var icon = entry.IconProto is { } proto
                ? RadialMenuIconSpecifier.With(proto)
                : RadialMenuIconSpecifier.With(EntMan.GetEntity(entry.Implant));

            options.Add(new RadialMenuActionOption<NetEntity>(Select, entry.Implant)
            {
                IconSpecifier = icon,
                ToolTip = entry.Name,
            });
        }

        _menu.SetButtons(options);
        if (!_menu.IsOpen)
            _menu.OpenOverMouseScreenPosition();
    }

    private void Select(NetEntity implant)
    {
        SendMessage(new QuantumRegulatorSelectMessage(implant));
        Close();
    }
}

// SPDX-FileCopyrightText: 2026 Lytheriia
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Medical.Common.Body;
using Content.Shared.ActionBlocker;
using Content.Shared.Body;
using Content.Shared.Popups;

namespace Content.Trauma.Shared._Nebula.Implants.Cyberpunk;

public sealed partial class QuantumRegulatorSystem : EntitySystem
{
    [Dependency] private ActionBlockerSystem _actionBlocker = default!;
    [Dependency] private BodySystem _body = default!;
    [Dependency] private ImplantCooldownSystem _cooldown = default!;
    [Dependency] private INetManager _net = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;

    [SubscribeLocalEvent]
    private void OnAction(Entity<QuantumRegulatorComponent> ent, ref QuantumRegulatorActionEvent args)
    {
        if (args.Handled
            || _body.GetBody(ent) is not { } body
            || !HasComp<EnabledOrganComponent>(ent))
            return;

        args.Handled = true;
        if (_net.IsClient)
            return;

        var entries = _cooldown.GetCoolingEntries(body);
        if (entries.Count == 0)
        {
            _popup.PopupEntity(Loc.GetString("quantum-regulator-popup-nothing"), body, body);
            return;
        }

        _ui.SetUiState(ent.Owner, QuantumRegulatorUiKey.Key, new QuantumRegulatorBoundUiState(entries));
        _ui.OpenUi(ent.Owner, QuantumRegulatorUiKey.Key, body);
    }

    [SubscribeLocalEvent]
    private void OnDisabled(Entity<QuantumRegulatorComponent> ent, ref OrganDisabledEvent args)
    {
        if (_net.IsServer)
            _ui.CloseUi(ent.Owner, QuantumRegulatorUiKey.Key, args.Body);
    }

    [SubscribeLocalEvent]
    private void HandleSelectMessage(Entity<QuantumRegulatorComponent> ent, ref QuantumRegulatorSelectMessage args)
    {
        if (_net.IsClient)
            return;

        var implant = GetEntity(args.Implant);
        if (_body.GetBody(ent) is not { } body
            || args.Actor != body
            || !HasComp<EnabledOrganComponent>(ent)
            || !_actionBlocker.CanConsciouslyPerformAction(body)
            || _cooldown.IsOnCooldown(ent))
            return;

        string? label = null;
        foreach (var entry in _cooldown.GetCoolingEntries(body))
        {
            if (entry.Implant != args.Implant)
                continue;

            label = entry.Name;
            break;
        }

        if (label == null)
            return;

        _ui.CloseUi(ent.Owner, QuantumRegulatorUiKey.Key, body);
        _cooldown.ResetCooldown(implant);
        _cooldown.StartCooldown(ent, ent.Comp.Cooldown);

        _popup.PopupEntity(Loc.GetString("quantum-regulator-popup-reset", ("implant", label)), body, body);
    }
}

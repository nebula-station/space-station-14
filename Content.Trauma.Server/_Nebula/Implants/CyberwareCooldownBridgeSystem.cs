// SPDX-FileCopyrightText: 2026 Lytheriia
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Goobstation.Server.Chemistry.InjectOnMobState;
using Content.Medical.Common.Body;
using Content.Server._LuaM.Sandevistan;
using Content.Shared._Nebula.Implants;
using Content.Shared.Actions;
using Content.Shared.Body;
using Content.Trauma.Shared._Nebula.Implants.Cyberpunk;
using Robust.Shared.Timing;

namespace Content.Trauma.Server._Nebula.Implants;

/// <summary>
/// Connects server-only cyberware timers (CNS Sandevistan/Kerenzikov and jumpstarter heart)
/// to <see cref="ImplantCooldownSystem"/>.
/// </summary>
public sealed partial class CyberwareCooldownBridgeSystem : EntitySystem
{
    [Dependency] private SharedActionsSystem _actions = default!;
    [Dependency] private BodySystem _body = default!;
    [Dependency] private ImplantCooldownSystem _cooldown = default!;
    [Dependency] private IGameTiming _timing = default!;

    [SubscribeLocalEvent]
    private void OnOrganQuery(Entity<OrganComponent> ent, ref ImplantCooldownQueryEvent args)
    {
        // Cant be used with <OrganComponentsComponent>
        if (!TryComp<OrganComponentsComponent>(ent, out var orgComps)
            || orgComps.OnAdd is not { } added
            || _body.GetBody(ent) is not { } body)
            return;

        var now = _timing.CurTime;
        if (added.ContainsKey("CnsSandevistanUser")
            && TryComp<CnsSandevistanUserComponent>(body, out var sandy)
            && !sandy.Active
            && (sandy.RechargeAt is { } rechargeAt && rechargeAt > now
                || _actions.GetAction(sandy.ActionUid, false) is { Comp.Cooldown: { } cd } && cd.End > now))
            args.OnCooldown = true;

        if (added.ContainsKey("InjectOnMobState")
            && TryComp<InjectOnMobStateComponent>(body, out var inject)
            && inject.NextUse > now)
            args.OnCooldown = true;
    }

    [SubscribeLocalEvent]
    private void OnOrganReduce(Entity<OrganComponent> ent, ref ImplantCooldownReduceEvent args)
    {
        if (!TryComp<OrganComponentsComponent>(ent, out var orgComps)
            || orgComps.OnAdd is not { } added
            || _body.GetBody(ent) is not { } body)
            return;

        var now = _timing.CurTime;
        if (added.ContainsKey("CnsSandevistanUser")
            && TryComp<CnsSandevistanUserComponent>(body, out var sandy))
        {
            if (sandy.RechargeAt is { } rechargeAt && rechargeAt > now)
                sandy.RechargeAt = rechargeAt - (rechargeAt - now) * args.Fraction;

            if (_actions.GetAction(sandy.ActionUid, false) is { Comp.Cooldown: { } cd } action && cd.End > now)
                _actions.SetCooldown((action.Owner, action.Comp), cd.Start, cd.End - (cd.End - now) * args.Fraction);
        }

        if (added.ContainsKey("InjectOnMobState")
            && TryComp<InjectOnMobStateComponent>(body, out var inject)
            && inject.NextUse > now)
            inject.NextUse -= (inject.NextUse - now) * args.Fraction;
    }

    [SubscribeLocalEvent]
    private void OnOrganReset(Entity<OrganComponent> ent, ref ImplantCooldownResetEvent args)
    {
        if (!TryComp<OrganComponentsComponent>(ent, out var orgComps)
            || orgComps.OnAdd is not { } added
            || _body.GetBody(ent) is not { } body)
            return;

        if (added.ContainsKey("CnsSandevistanUser")
            && TryComp<CnsSandevistanUserComponent>(body, out var sandy))
        {
            sandy.RechargeAt = null;
            if (_actions.GetAction(sandy.ActionUid, false) is { } action)
                _actions.RemoveCooldown((action.Owner, action.Comp));
        }

        if (added.ContainsKey("InjectOnMobState")
            && TryComp<InjectOnMobStateComponent>(body, out var inject))
            inject.NextUse = _timing.CurTime;
    }

    [SubscribeLocalEvent]
    private void OnCnsSandevistanGetCooldown(Entity<CnsSandevistanUserComponent> ent, ref GetImplantCooldownEvent args)
    {
        if (args.ComponentName != nameof(CnsSandevistanUserComponent)
            || _cooldown.FindOrganWithComponent(args.Body, "CnsSandevistanUser") is not { } organ)
            return;

        args.Cooldown = _cooldown.ModifyCooldown(args.Body, organ, args.Cooldown);
    }

    [SubscribeLocalEvent]
    private void OnInjectOnMobStateGetCooldown(Entity<InjectOnMobStateComponent> ent, ref GetImplantCooldownEvent args)
    {
        if (args.ComponentName != nameof(InjectOnMobStateComponent)
            || _cooldown.FindOrganWithComponent(args.Body, "InjectOnMobState") is not { } organ)
            return;

        args.Cooldown = _cooldown.ModifyCooldown(args.Body, organ, args.Cooldown);
    }
}

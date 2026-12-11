// SPDX-FileCopyrightText: 2026 Lytheriia
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Goobstation.Shared.Dash;
using Content.Medical.Common.Body;
using Content.Shared._LuaM.Cyberware;
using Content.Shared._LuaM.Implants;
using Content.Shared._LuaM.MantisBlades;
using Content.Shared._Nebula.Implants;
using Content.Shared.Actions;
using Content.Shared.Actions.Components;
using Content.Shared.Actions.Events;
using Content.Shared.Body;
using Content.Shared.Charges.Components;
using Content.Shared.Charges.Systems;
using Content.Shared.Mobs;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Trauma.Shared._Nebula.Implants.Cyberpunk;

/// <summary>
/// Cooldowns of cyberware: their actions and the implants that keep their own timer.
/// </summary>
public sealed partial class ImplantCooldownSystem : EntitySystem
{
    [Dependency] private SharedActionsSystem _actions = default!;
    [Dependency] private BodySystem _body = default!;
    [Dependency] private SharedChargesSystem _charges = default!;
    [Dependency] private CyberwareCompatibilitySystem _compat = default!;
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private IGameTiming _timing = default!;

    private static readonly EntProtoId MuscleFibersDashAction = "ActionDashMuscleFibersImplant";

    #region Handle events

    [SubscribeLocalEvent]
    private void OnActionAdded(Entity<CyberwareHumanityComponent> ent, ref ActionAddedEvent args)
    {
        EnsureComp<ImplantActionComponent>(args.Action);
    }

    [SubscribeLocalEvent(after: [typeof(SharedChargesSystem)])]
    private void OnActionPerformed(Entity<ImplantActionComponent> ent, ref ActionPerformedEvent args)
    {
        if (_actions.GetAction(ent.Owner) is not { } action
            || ResolveActionImplant(args.Performer, action.Owner, action.Comp) is not { } implant
            || HasComp<ImplantShieldArmComponent>(implant))
            return;

        if (action.Comp.Cooldown is { } cooldown)
        {
            var length = cooldown.End - cooldown.Start;
            var modified = ModifyCooldown(args.Performer, implant, length);
            if (modified != length)
                _actions.SetCooldown((action.Owner, action.Comp), cooldown.Start, cooldown.Start + modified);

            return;
        }

        if (TryComp<LimitedChargesComponent>(action.Owner, out var charges)
            && TryComp<AutoRechargeComponent>(action.Owner, out var recharge))
        {
            var modified = ModifyCooldown(args.Performer, implant, recharge.RechargeDuration);
            if (modified != recharge.RechargeDuration)
                _charges.ShiftRechargeTime((action.Owner, charges, recharge), modified - recharge.RechargeDuration);
        }
    }

    [SubscribeLocalEvent]
    private void OnMobStateChanged(MobStateChangedEvent args)
    {
        if (args.OldMobState != MobState.Alive
            || args.NewMobState is not (MobState.SoftCrit or MobState.Critical)
            || args.Origin is not { } origin
            || GetAttacker<CritCooldownRefundComponent>(origin) is not { } attacker
            || attacker.Owner == args.Target)
            return;

        ReduceRemaining(attacker, attacker.Comp.Fraction);
    }

    [SubscribeLocalEvent]
    private void OnRebooterQuery(Entity<CnsRebooterComponent> ent, ref ImplantCooldownQueryEvent args)
    {
        args.OnCooldown |= _timing.CurTime < ent.Comp.NextUse;
    }

    [SubscribeLocalEvent]
    private void OnRebooterReduce(Entity<CnsRebooterComponent> ent, ref ImplantCooldownReduceEvent args)
    {
        var now = _timing.CurTime;
        if (ent.Comp.NextUse <= now)
            return;

        ent.Comp.NextUse -= (ent.Comp.NextUse - now) * args.Fraction;
        Dirty(ent);
    }

    [SubscribeLocalEvent]
    private void OnRebooterGetCooldown(Entity<CnsRebooterComponent> ent, ref GetImplantCooldownEvent args)
    {
        args.Cooldown = ModifyCooldown(args.Body, ent, args.Cooldown);
    }

    [SubscribeLocalEvent]
    private void OnRebooterReset(Entity<CnsRebooterComponent> ent, ref ImplantCooldownResetEvent args)
    {
        ent.Comp.NextUse = _timing.CurTime;
        Dirty(ent);
    }

    [SubscribeLocalEvent]
    private void OnShieldGetCooldown(Entity<ImplantShieldArmComponent> ent, ref GetImplantCooldownEvent args)
    {
        args.Cooldown = ModifyCooldown(args.Body, ent, args.Cooldown);
    }

    [SubscribeLocalEvent]
    private void OnInjectorQuery(Entity<InjectorImplantComponent> ent, ref ImplantCooldownQueryEvent args)
    {
        args.OnCooldown |= _timing.CurTime < ent.Comp.NextAutoInject;
    }

    [SubscribeLocalEvent]
    private void OnInjectorReduce(Entity<InjectorImplantComponent> ent, ref ImplantCooldownReduceEvent args)
    {
        var now = _timing.CurTime;
        if (ent.Comp.NextAutoInject <= now)
            return;

        ent.Comp.NextAutoInject -= (ent.Comp.NextAutoInject - now) * args.Fraction;
    }

    [SubscribeLocalEvent]
    private void OnInjectorGetCooldown(Entity<InjectorImplantComponent> ent, ref GetImplantCooldownEvent args)
    {
        args.Cooldown = ModifyCooldown(args.Body, ent, args.Cooldown);
    }

    [SubscribeLocalEvent]
    private void OnInjectorReset(Entity<InjectorImplantComponent> ent, ref ImplantCooldownResetEvent args)
    {
        ent.Comp.NextAutoInject = _timing.CurTime;
    }

    [SubscribeLocalEvent]
    private void OnBulletAbsorbGetCooldown(Entity<BulletAbsorbComponent> ent, ref GetImplantCooldownEvent args)
    {
        if (args.ComponentName != nameof(BulletAbsorbComponent)
            || FindOrganWithComponent(args.Body, "BulletAbsorb") is not { } organ)
            return;

        args.Cooldown = ModifyCooldown(args.Body, organ, args.Cooldown);
    }

    [SubscribeLocalEvent]
    private void OnGorillaSlamQuery(Entity<GorillaSlamComponent> ent, ref ImplantCooldownQueryEvent args)
    {
        if (_body.GetBody(ent) is { } body
            && TryComp<GorillaArmsComponent>(body, out var arms)
            && _timing.CurTime < arms.NextHardGrab)
            args.OnCooldown = true;
    }

    [SubscribeLocalEvent]
    private void OnGorillaSlamReduce(Entity<GorillaSlamComponent> ent, ref ImplantCooldownReduceEvent args)
    {
        var now = _timing.CurTime;
        if (_body.GetBody(ent) is not { } body
            || !TryComp<GorillaArmsComponent>(body, out var arms)
            || arms.NextHardGrab <= now)
            return;

        arms.NextHardGrab -= (arms.NextHardGrab - now) * args.Fraction;
        Dirty(body, arms);
    }

    [SubscribeLocalEvent]
    private void OnGorillaSlamReset(Entity<GorillaSlamComponent> ent, ref ImplantCooldownResetEvent args)
    {
        if (_body.GetBody(ent) is not { } body
            || !TryComp<GorillaArmsComponent>(body, out var arms))
            return;

        arms.NextHardGrab = _timing.CurTime;
        Dirty(body, arms);
    }

    [SubscribeLocalEvent]
    private void OnMantisQuery(Entity<MantisBladeImplantComponent> ent, ref ImplantCooldownQueryEvent args)
    {
        if (_body.GetBody(ent) is not { } body
            || FindFirstMantisBlade(body) != ent.Owner
            || !TryComp<MantisBladeComboUserComponent>(body, out var combo))
            return;

        if (IsActionCooling(combo.DashActionUid)
            || combo.DashCooldown is { } cached && cached.End > _timing.CurTime)
            args.OnCooldown = true;
    }

    [SubscribeLocalEvent]
    private void OnMantisReduce(Entity<MantisBladeImplantComponent> ent, ref ImplantCooldownReduceEvent args)
    {
        if (_body.GetBody(ent) is not { } body
            || FindFirstMantisBlade(body) != ent.Owner
            || !TryComp<MantisBladeComboUserComponent>(body, out var combo))
            return;

        ReduceActionCooldown(combo.DashActionUid, args.Fraction);

        var now = _timing.CurTime;
        if (combo.DashCooldown is { } cached && cached.End > now)
            combo.DashCooldown = (cached.Start, cached.End - (cached.End - now) * args.Fraction);
    }

    [SubscribeLocalEvent]
    private void OnMantisReset(Entity<MantisBladeImplantComponent> ent, ref ImplantCooldownResetEvent args)
    {
        if (_body.GetBody(ent) is not { } body
            || FindFirstMantisBlade(body) != ent.Owner
            || !TryComp<MantisBladeComboUserComponent>(body, out var combo))
            return;

        ResetActionCooldown(combo.DashActionUid);
        combo.DashCooldown = null;
    }

    [SubscribeLocalEvent]
    private void OnOrganComponentsQuery(Entity<OrganComponentsComponent> ent, ref ImplantCooldownQueryEvent args)
    {
        if (ent.Comp.OnAdd is not { } added || _body.GetBody(ent) is not { } body)
            return;

        if (added.ContainsKey("OpticalCamo")
            && TryComp<OpticalCamoComponent>(body, out var camo)
            && IsActionCooling(camo.ActionUid))
            args.OnCooldown = true;

        if (added.ContainsKey("BulletAbsorb")
            && TryComp<BulletAbsorbComponent>(body, out var absorb)
            && _timing.CurTime < absorb.NextAbsorb)
            args.OnCooldown = true;

        if (added.ContainsKey("DashAction")
            && TryComp<DashActionComponent>(body, out var dash)
            && dash.ActionProto == MuscleFibersDashAction
            && IsActionCooling(dash.ActionUid))
        {
            args.OnCooldown = true;
            if (dash.ActionUid is { } actionUid)
                args.Label ??= Name(actionUid);
            args.IconProto ??= dash.ActionProto;
        }
    }

    [SubscribeLocalEvent]
    private void OnOrganComponentsReduce(Entity<OrganComponentsComponent> ent, ref ImplantCooldownReduceEvent args)
    {
        if (ent.Comp.OnAdd is not { } added || _body.GetBody(ent) is not { } body)
            return;

        if (added.ContainsKey("OpticalCamo")
            && TryComp<OpticalCamoComponent>(body, out var camo))
            ReduceActionCooldown(camo.ActionUid, args.Fraction);

        var now = _timing.CurTime;
        if (added.ContainsKey("BulletAbsorb")
            && TryComp<BulletAbsorbComponent>(body, out var absorb)
            && absorb.NextAbsorb > now)
        {
            absorb.NextAbsorb -= (absorb.NextAbsorb - now) * args.Fraction;
            Dirty(body, absorb);
        }

        if (added.ContainsKey("DashAction")
            && TryComp<DashActionComponent>(body, out var dash)
            && dash.ActionProto == MuscleFibersDashAction)
            ReduceActionCooldown(dash.ActionUid, args.Fraction);
    }

    [SubscribeLocalEvent]
    private void OnOrganComponentsReset(Entity<OrganComponentsComponent> ent, ref ImplantCooldownResetEvent args)
    {
        if (ent.Comp.OnAdd is not { } added || _body.GetBody(ent) is not { } body)
            return;

        if (added.ContainsKey("OpticalCamo")
            && TryComp<OpticalCamoComponent>(body, out var camo))
            ResetActionCooldown(camo.ActionUid);

        if (added.ContainsKey("BulletAbsorb")
            && TryComp<BulletAbsorbComponent>(body, out var absorb))
        {
            absorb.NextAbsorb = _timing.CurTime;
            RemCompDeferred<BulletAbsorbRechargingComponent>(body);
            Dirty(body, absorb);
        }

        if (added.ContainsKey("DashAction")
            && TryComp<DashActionComponent>(body, out var dash)
            && dash.ActionProto == MuscleFibersDashAction)
            ResetActionCooldown(dash.ActionUid);
    }

    #endregion

    #region API

    /// <summary>
    /// Applies the cooldown modifiers of the body to a new cooldown of its implant.
    /// </summary>
    public TimeSpan ModifyCooldown(EntityUid body, EntityUid implant, TimeSpan cooldown)
    {
        if (TryComp<ImplantCooldownModifierComponent>(body, out var modifier)
            && !HasComp<QuantumRegulatorComponent>(implant))
            cooldown *= modifier.Multiplier;

        if (RemComp<ImplantDoubleCooldownComponent>(implant))
            cooldown *= 2;

        return cooldown;
    }

    /// <summary>
    /// Takes the given part off the remaining cooldown of every implant in the body.
    /// </summary>
    public void ReduceRemaining(EntityUid body, float fraction)
    {
        var now = _timing.CurTime;
        foreach (var implant in _compat.GetInstalled(body))
        {
            foreach (var action in GetActions(implant))
            {
                if (action.Comp.Cooldown is { } cooldown && cooldown.End > now)
                    _actions.SetCooldown((action.Owner, action.Comp), cooldown.Start, cooldown.End - (cooldown.End - now) * fraction);

                _charges.ReduceRechargeTime(action.Owner, fraction);
            }

            var ev = new ImplantCooldownReduceEvent(fraction);
            RaiseLocalEvent(implant, ref ev);
        }
    }

    /// <summary>
    /// Whether any action of the implant is cooling down, or its own timer is not ready.
    /// </summary>
    public bool IsOnCooldown(EntityUid implant)
    {
        return QueryCooldown(implant).OnCooldown;
    }

    /// <summary>
    /// Makes the implant ready at once. Its next cooldown lasts twice as long.
    /// </summary>
    public void ResetCooldown(EntityUid implant)
    {
        foreach (var action in GetActions(implant))
        {
            _actions.RemoveCooldown((action.Owner, action.Comp));
            if (HasComp<LimitedChargesComponent>(action.Owner) && HasComp<AutoRechargeComponent>(action.Owner))
                _charges.ResetCharges(action.Owner);
        }

        var ev = new ImplantCooldownResetEvent();
        RaiseLocalEvent(implant, ref ev);

        EnsureComp<ImplantDoubleCooldownComponent>(implant);
    }

    /// <summary>
    /// Puts every action of the implant on the given cooldown.
    /// </summary>
    public void StartCooldown(EntityUid implant, TimeSpan cooldown)
    {
        foreach (var action in GetActions(implant))
        {
            _actions.SetCooldown((action.Owner, action.Comp), cooldown);
        }
    }

    /// <summary>
    /// Implants of the body that are recharging and could be reset.
    /// </summary>
    public IEnumerable<EntityUid> GetCoolingImplants(EntityUid body)
    {
        foreach (var implant in _compat.GetInstalled(body))
        {
            if (!HasComp<QuantumRegulatorComponent>(implant) && IsOnCooldown(implant))
                yield return implant;
        }
    }

    /// <summary>
    /// Recharging implants of the body formatted for the quantum regulator radial menu.
    /// </summary>
    public List<QuantumRegulatorEntry> GetCoolingEntries(EntityUid body)
    {
        List<QuantumRegulatorEntry> entries = [];
        foreach (var implant in _compat.GetInstalled(body))
        {
            if (HasComp<QuantumRegulatorComponent>(implant))
                continue;

            var query = QueryCooldown(implant);
            if (!query.OnCooldown)
                continue;

            entries.Add(new QuantumRegulatorEntry(
                GetNetEntity(implant),
                query.Label ?? Name(implant),
                query.IconProto));
        }

        return entries;
    }

    /// <summary>
    /// Finds the organ in the body that adds the given component name via <see cref="OrganComponentsComponent"/>.
    /// </summary>
    public EntityUid? FindOrganWithComponent(EntityUid body, string componentName)
    {
        foreach (var organ in _body.GetOrgans<OrganComponentsComponent>(body))
        {
            if (organ.Comp.OnAdd?.ContainsKey(componentName) == true)
                return organ.Owner;
        }

        return null;
    }

    /// <summary>
    /// Finds who is behind an attack: the origin itself, or whoever holds the weapon that is the origin.
    /// </summary>
    public Entity<T>? GetAttacker<T>(EntityUid origin) where T : IComponent
    {
        if (TryComp<T>(origin, out var comp))
            return (origin, comp);

        if (_container.TryGetContainingContainer(origin, out var container)
            && TryComp(container.Owner, out comp))
            return (container.Owner, comp);

        return null;
    }

    #endregion

    private ImplantCooldownQueryEvent QueryCooldown(EntityUid implant)
    {
        var ev = new ImplantCooldownQueryEvent();
        var now = _timing.CurTime;
        foreach (var action in GetActions(implant))
        {
            if (action.Comp.Cooldown is { } cooldown && cooldown.End > now)
                ev.OnCooldown = true;

            if (TryComp<LimitedChargesComponent>(action.Owner, out var charges)
                && TryComp<AutoRechargeComponent>(action.Owner, out var recharge)
                && _charges.GetCurrentCharges((action.Owner, charges, recharge)) < charges.MaxCharges)
                ev.OnCooldown = true;
        }

        RaiseLocalEvent(implant, ref ev);
        return ev;
    }

    private EntityUid? ResolveActionImplant(EntityUid performer, EntityUid actionUid, ActionComponent action)
    {
        if (action.Container is { } container && container != performer)
            return container;

        if (TryComp<OpticalCamoComponent>(performer, out var camo) && camo.ActionUid == actionUid)
            return FindOrganWithComponent(performer, "OpticalCamo");

        if (TryComp<DashActionComponent>(performer, out var dash)
            && dash.ActionUid == actionUid
            && dash.ActionProto == MuscleFibersDashAction)
            return FindOrganWithComponent(performer, "DashAction");

        if (TryComp<MantisBladeComboUserComponent>(performer, out var combo) && combo.DashActionUid == actionUid)
            return FindFirstMantisBlade(performer);

        return null;
    }

    private EntityUid? FindFirstMantisBlade(EntityUid body)
    {
        var blades = _body.GetOrgans<MantisBladeImplantComponent>(body);
        return blades.Count > 0 ? blades[0].Owner : null;
    }

    private bool IsActionCooling(EntityUid? actionUid)
    {
        return _actions.GetAction(actionUid, false) is { Comp.Cooldown: { } cooldown }
            && cooldown.End > _timing.CurTime;
    }

    private void ReduceActionCooldown(EntityUid? actionUid, float fraction)
    {
        var now = _timing.CurTime;
        if (_actions.GetAction(actionUid, false) is not { Comp.Cooldown: { } cooldown } action
            || cooldown.End <= now)
            return;

        _actions.SetCooldown((action.Owner, action.Comp), cooldown.Start, cooldown.End - (cooldown.End - now) * fraction);
    }

    private void ResetActionCooldown(EntityUid? actionUid)
    {
        if (_actions.GetAction(actionUid, false) is { } action)
            _actions.RemoveCooldown((action.Owner, action.Comp));
    }

    private IEnumerable<Entity<ActionComponent>> GetActions(EntityUid implant)
    {
        if (!TryComp<ActionsContainerComponent>(implant, out var container))
            yield break;

        foreach (var uid in container.Container.ContainedEntities)
        {
            if (HasComp<ImplantActionComponent>(uid) && _actions.GetAction(uid, false) is { } action)
                yield return action;
        }
    }
}

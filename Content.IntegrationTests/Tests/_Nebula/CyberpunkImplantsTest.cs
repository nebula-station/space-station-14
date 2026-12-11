// SPDX-FileCopyrightText: 2026 Lytheriia
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Goobstation.Shared.Autosurgeon;
using Content.Medical.Common.Body;
using Content.Medical.Shared.Body;
using Content.Server._LuaM.Sandevistan;
using Content.Shared._LuaM.Cyberware;
using Content.Shared._Nebula.CCVar;
using Content.Shared._Nebula.Implants;
using Content.Shared.Actions;
using Content.Shared.Actions.Components;
using Content.Shared.Actions.Events;
using Content.Shared.Body;
using Content.Shared.Charges.Systems;
using Content.Shared.Damage.Components;
using Content.Shared.Examine;
using Content.Shared.Implants;
using Content.Shared.Implants.Components;
using Content.Trauma.Shared._Nebula.Implants.Cyberpunk;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._Nebula;

/// <summary>
/// Cyberpunk implants refuse incompatible neighbours, give their passives and share cooldown changes.
/// </summary>
[TestFixture]
[TestOf(typeof(CyberwareCompatibilitySystem))]
public sealed class CyberpunkImplantsTest
{
    private static readonly EntProtoId Mob = "MobHuman";
    private static readonly ProtoId<OrganCategoryPrototype> ArmLeft = "ArmLeft";
    private static readonly ProtoId<OrganCategoryPrototype> Head = "Head";
    private static readonly ProtoId<OrganCategoryPrototype> Torso = "Torso";

    [Test]
    public async Task ImplantsWork()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true });
        var server = pair.Server;
        var entMan = server.EntMan;

        var map = await pair.CreateTestMap();

        await server.WaitAssertion(() =>
        {
            List<string> errors = [];
            var body = entMan.System<BodySystem>();
            var part = entMan.System<BodyPartSystem>();
            var compat = entMan.System<CyberwareCompatibilitySystem>();
            var cooldown = entMan.System<ImplantCooldownSystem>();
            var actions = entMan.System<SharedActionsSystem>();
            var charges = entMan.System<SharedChargesSystem>();
            var examine = entMan.System<ExamineSystemShared>();
            var implants = entMan.System<SharedSubdermalImplantSystem>();
            var ui = entMan.System<SharedUserInterfaceSystem>();
            var timing = IoCManager.Resolve<IGameTiming>();

            if (NCCVars.HideInterfaceOnDeath.DefaultValue)
                errors.Add("HideInterfaceOnDeath defaults to true, expected false.");

            var mob = entMan.SpawnAtPosition(Mob, map.GridCoords);

            var rareBirdSurgeon = entMan.SpawnAtPosition("AutosurgeonRareBird", map.GridCoords);
            var surgeonComp = entMan.GetComponent<AutoSurgeonComponent>(rareBirdSurgeon);
            var unspentText = Loc.GetString("gun-cartridge-unspent");
            var spentText = Loc.GetString("gun-cartridge-spent");

            var beforeUse = examine.GetExamineText(rareBirdSurgeon, mob).ToMarkup();
            if (!beforeUse.Contains(unspentText))
                errors.Add($"Unused autosurgeon examine did not contain '{unspentText}': {beforeUse}");

            surgeonComp.Used = true;
            var afterUse = examine.GetExamineText(rareBirdSurgeon, mob).ToMarkup();
            if (!afterUse.Contains(spentText))
                errors.Add($"Used autosurgeon examine did not contain '{spentText}': {afterUse}");

            EntityUid Install(EntProtoId proto, ProtoId<OrganCategoryPrototype> partCategory)
            {
                var organ = entMan.SpawnAtPosition(proto, map.GridCoords);
                if (body.GetOrgan(mob, partCategory) is not { } parent || body.GetCategory(organ) is not { } category)
                {
                    errors.Add($"{proto}: no {partCategory} or organ category.");
                    return organ;
                }

                part.TryAddSlot(parent, category);
                if (!part.InsertOrgan(parent, organ))
                    errors.Add($"{proto}: could not be inserted.");

                return organ;
            }

            void ExpectBlocked(EntProtoId proto, string why)
            {
                if (compat.CanInstall(mob, proto, out _))
                    errors.Add($"{proto} can be installed {why}.");
            }

            ExpectBlocked("HeadImplantNewton", "without a mindshield");

            var regulator = Install("HeadImplantQuantumRegulator", Head);
            ExpectBlocked("HeadImplantAxolotl", "next to the quantum regulator");
            if (!entMan.HasComponent<ImplantCooldownModifierComponent>(mob))
                errors.Add("Quantum regulator gives no cooldown modifier.");

            Install("OrganDermalChitin", Torso);
            ExpectBlocked("ChestImplantRareBird", "next to the chitin");

            Install("ChestImplantAdrenaline", Torso);
            ExpectBlocked("StimulantImplant", "next to the adrenaline implant");

            var stamina = entMan.GetComponent<StaminaComponent>(mob);
            var threshold = stamina.CritThreshold;
            Install("ChestImplantIsometricStabilizer", Torso);
            if (!MathHelper.CloseTo(stamina.CritThreshold, threshold + 25f))
                errors.Add($"Stamina threshold went from {threshold} to {stamina.CritThreshold}, expected +25.");

            var panel = Install("HeadImplantFacePanel", Head);
            cooldown.StartCooldown(panel, TimeSpan.FromSeconds(100));
            cooldown.ReduceRemaining(mob, 0.5f);
            if (!cooldown.IsOnCooldown(panel))
                errors.Add("Face panel is not on cooldown.");

            if (entMan.TryGetComponent<ActionsContainerComponent>(panel, out var container))
            {
                foreach (var uid in container.Container.ContainedEntities)
                {
                    if (actions.GetAction(uid) is not { Comp.Cooldown: { } cd })
                        continue;

                    var remaining = (cd.End - timing.CurTime).TotalSeconds;
                    if (Math.Abs(remaining - 50) > 1)
                        errors.Add($"Face panel cooldown left {remaining:0.#} s after a 50% cut, expected 50 s.");
                }
            }
            else
                errors.Add("Face panel has no actions.");

            // Quantum regulator opens BUI with server-side Sandevistan cooldown and resets it with 2x next cooldown.
            var sandyOrgan = Install("OrganCNSTSFSandevistan", Torso);
            var sandy = entMan.GetComponent<CnsSandevistanUserComponent>(mob);
            sandy.RechargeAt = timing.CurTime + TimeSpan.FromSeconds(40);

            var actionEv = new QuantumRegulatorActionEvent { Performer = mob };
            entMan.EventBus.RaiseLocalEvent(regulator, actionEv);
            if (!ui.IsUiOpen(regulator, QuantumRegulatorUiKey.Key, mob))
                errors.Add("Quantum regulator UI did not open when Sandevistan was recharging.");

            if (!ui.TryGetUiState<QuantumRegulatorBoundUiState>(regulator, QuantumRegulatorUiKey.Key, out var state)
                || !state.Entries.Any(e => e.Implant == entMan.GetNetEntity(sandyOrgan)))
                errors.Add("Quantum regulator UI state did not include recharging Sandevistan.");

            var selectMsg = new QuantumRegulatorSelectMessage(entMan.GetNetEntity(sandyOrgan))
            {
                Actor = mob,
                UiKey = QuantumRegulatorUiKey.Key,
            };

            // Disabled regulator (e.g. EMP) must reject BUI select messages even with requireInputValidation: false.
            entMan.RemoveComponent<EnabledOrganComponent>(regulator);
            entMan.EventBus.RaiseLocalEvent(regulator, selectMsg);
            if (sandy.RechargeAt == null)
                errors.Add("Disabled quantum regulator still reset Sandevistan.");
            entMan.AddComponent<EnabledOrganComponent>(regulator);

            entMan.EventBus.RaiseLocalEvent(regulator, selectMsg);

            if (sandy.RechargeAt != null)
                errors.Add("Quantum regulator did not clear Sandevistan RechargeAt.");
            if (!cooldown.IsOnCooldown(regulator))
                errors.Add("Quantum regulator did not go on cooldown after resetting an implant.");

            var nextCdEv = new GetImplantCooldownEvent(mob, TimeSpan.FromSeconds(50), nameof(CnsSandevistanUserComponent));
            entMan.EventBus.RaiseLocalEvent(mob, ref nextCdEv);
            if (Math.Abs(nextCdEv.Cooldown.TotalSeconds - 85) > 0.1)
                errors.Add($"Next Sandevistan cooldown was {nextCdEv.Cooldown.TotalSeconds:0.#} s, expected 85 s (50 * 0.85 * 2).");

            // Optical camo mob-level action is tracked by ImplantCooldownSystem (separate mob since Subdermal slot holds chitin).
            var camoMob = entMan.SpawnAtPosition(Mob, map.GridCoords);
            var camoOrgan = entMan.SpawnAtPosition("OrganOpticalCamo", map.GridCoords);
            if (body.GetOrgan(camoMob, Torso) is { } camoTorso && body.GetCategory(camoOrgan) is { } camoCat)
            {
                part.TryAddSlot(camoTorso, camoCat);
                if (!part.InsertOrgan(camoTorso, camoOrgan))
                    errors.Add("OrganOpticalCamo: could not be inserted.");
            }
            else
                errors.Add("OrganOpticalCamo: no Torso or organ category.");

            if (entMan.TryGetComponent<OpticalCamoComponent>(camoMob, out var camo) && camo.ActionUid is { } camoAction)
            {
                actions.SetCooldown(camoAction, TimeSpan.FromSeconds(60));
                if (!cooldown.IsOnCooldown(camoOrgan))
                    errors.Add("Optical camo cooldown was not detected.");

                cooldown.ResetCooldown(camoOrgan);
                if (cooldown.IsOnCooldown(camoOrgan))
                    errors.Add("Optical camo cooldown was not reset.");

                // Next use of a mob-level action must resolve back to the organ and apply 2x cooldown.
                actions.SetCooldown(camoAction, TimeSpan.FromSeconds(60));
                var camoPerformed = new ActionPerformedEvent(camoMob, null);
                entMan.EventBus.RaiseLocalEvent(camoAction, ref camoPerformed);
                if (actions.GetAction(camoAction) is not { Comp.Cooldown: { } camoCd }
                    || Math.Abs((camoCd.End - camoCd.Start).TotalSeconds - 120) > 0.1)
                    errors.Add("Optical camo did not receive 2x cooldown after reset.");
            }
            else
                errors.Add("Optical camo gave no action.");

            // Riot shield deploy toggle (1 s useDelay) must not consume the 2x penalty meant for BrokenCooldown.
            var shieldArm = Install("ArmImplantRiotShield", ArmLeft);
            cooldown.ResetCooldown(shieldArm);
            if (entMan.TryGetComponent<ActionsContainerComponent>(shieldArm, out var shieldActions)
                && shieldActions.Container.ContainedEntities.Count > 0)
            {
                var shieldAction = shieldActions.Container.ContainedEntities[0];
                actions.SetCooldown(shieldAction, TimeSpan.FromSeconds(1));
                var togglePerformed = new ActionPerformedEvent(mob, null);
                entMan.EventBus.RaiseLocalEvent(shieldAction, ref togglePerformed);

                var shieldBreakCd = new GetImplantCooldownEvent(mob, TimeSpan.FromMinutes(4));
                entMan.EventBus.RaiseLocalEvent(shieldArm, ref shieldBreakCd);
                if (Math.Abs(shieldBreakCd.Cooldown.TotalSeconds - 408) > 0.1)
                    errors.Add($"Shield broken cooldown was {shieldBreakCd.Cooldown.TotalSeconds:0.#} s, expected 408 s (240 * 0.85 * 2).");
            }
            else
                errors.Add("ArmImplantRiotShield gave no action.");

            // Auto-recharging injector implant gets 2x charge recharge delay after reset without losing extra charges.
            if (implants.AddImplant(camoMob, "CombatMedipenImplant") is { } medipen
                && entMan.TryGetComponent<SubdermalImplantComponent>(medipen, out var medipenSub)
                && medipenSub.Action is { } medipenAction)
            {
                charges.TryUseCharge(medipenAction);
                if (!cooldown.IsOnCooldown(medipen))
                    errors.Add("Spent combat medipen implant was not detected as recharging.");

                cooldown.ResetCooldown(medipen);
                if (charges.GetCurrentCharges(medipenAction) != 3)
                    errors.Add("ResetCooldown did not refill combat medipen charges.");

                var medipenPerformed = new ActionPerformedEvent(camoMob, null);
                entMan.EventBus.RaiseLocalEvent(medipenAction, ref medipenPerformed);
                var currentCharges = charges.GetCurrentCharges(medipenAction);
                var nextRecharge = charges.GetNextRechargeTime(medipenAction).TotalSeconds;
                if (currentCharges != 2)
                    errors.Add($"Combat medipen had {currentCharges} charges after 1 use with 2x delay, expected 2.");
                if (Math.Abs(nextRecharge - 80) > 0.5)
                    errors.Add($"Combat medipen next recharge was {nextRecharge:0.#} s after reset, expected 80 s.");
            }
            else
                errors.Add("CombatMedipenImplant could not be implanted or gave no action.");

            Assert.That(errors, Is.Empty, "\n" + string.Join("\n", errors));
        });

        await pair.CleanReturnAsync();
    }
}

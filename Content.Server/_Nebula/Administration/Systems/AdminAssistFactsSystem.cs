// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Goobstation.Shared.Disease.Components;
using Content.Server.Pinpointer;
using Content.Server.Roles;
using Content.Shared.Anomaly.Components;
using Content.Shared.Body.Components;
using Content.Shared.Body.Systems;
using Content.Shared.Damage.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Ghost.Components;
using Content.Shared.GameTicking;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Mind;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Objectives.Systems;
using Content.Shared.Power.Components;
using Content.Shared.Roles.Jobs;
using Content.Shared.SSDIndicator;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Content.Shared.Temperature.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server._Nebula.Administration.Systems;

public sealed partial class AdminAssistFactsSystem : EntitySystem
{
    [Dependency] private BloodstreamSystem _bloodstream = default!;
    [Dependency] private DamageableSystem _damageable = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private ISharedPlayerManager _player = default!;
    [Dependency] private NavMapSystem _navMap = default!;
    [Dependency] private RoleSystem _roles = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedJobSystem _jobs = default!;
    [Dependency] private SharedMindSystem _minds = default!;
    [Dependency] private SharedObjectivesSystem _objectives = default!;
    [Dependency] private TransformSystem _transform = default!;

    public const int MaxObjectives = 10;
    public const float MaxRadius = 15;
    private const int MaxItems = 60;
    private const int MaxBagItems = 20;
    private const int MaxNearbyPlayers = 20;
    private const int MaxNearbyEntities = 30;
    private const int MaxNearbyScanned = 2000;
    private const int MaxComponents = 60;
    private const int MaxDescription = 300;

    private readonly Dictionary<NetUserId, TimeSpan> _spawnedAt = new();

    public sealed record PlayerFacts(
        string? Character,
        string? JobId,
        string? Job,
        List<(string Id, string Name)> Antags,
        List<string> Objectives,
        string? Briefing,
        string State,
        bool Ssd,
        string? Beacon,
        TimeSpan? InRound);

    public sealed record LiveItem(string Slot, string Name, string? Prototype, int Entity, float? Distance = null);

    public sealed record LivePlayer(string? Username, string Name, float Distance, string State);

    public sealed record Inventory(List<LiveItem> Items);

    public sealed record Health(
        string State,
        Dictionary<string, float> Damage,
        float? BloodLevel,
        float? Bleed,
        float? Temperature,
        List<string> Diseases);

    public sealed record Inspected(
        string Name,
        string? Prototype,
        string Description,
        Dictionary<string, object> Components);

    public sealed record Nearby(List<LivePlayer> Players, List<LiveItem> Entities);

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<PlayerSpawnCompleteEvent>(OnSpawned);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ => _spawnedAt.Clear());
    }

    private void OnSpawned(PlayerSpawnCompleteEvent args)
    {
        _spawnedAt.TryAdd(args.Player.UserId, _timing.CurTime);
    }

    public PlayerFacts GetFacts(ICommonSession session, bool withBeacon = true)
    {
        string? character = null;
        string? jobId = null;
        string? jobName = null;
        string? briefing = null;
        string? beacon = null;
        var antags = new List<(string, string)>();
        var objectives = new List<string>();
        var state = "lobby";
        var ssd = false;

        if (_minds.TryGetMind(session, out var mindId, out var mind))
        {
            character = mind.CharacterName;
            state = GetState(mind.OwnedEntity);

            if (_jobs.MindTryGetJob(mindId, out var job))
            {
                jobId = job.ID;
                jobName = job.LocalizedName;
            }

            foreach (var role in _roles.MindGetAllRoleInfo((mindId, mind)))
            {
                if (role.Antagonist)
                    antags.Add((role.Prototype, Loc.GetString(role.Name)));
            }

            foreach (var objective in mind.Objectives.Take(MaxObjectives))
            {
                if (_objectives.GetInfo(objective, mindId, mind) is { } info)
                    objectives.Add($"{info.Title} ({(int) Math.Round(info.Progress * 100)}%)");
            }

            if (antags.Count > 0)
                briefing = _roles.MindGetBriefing(mindId);

            if (mind.OwnedEntity is { } body && Exists(body))
            {
                ssd = TryComp(body, out SSDIndicatorComponent? indicator) && indicator.IsSSD;
                if (withBeacon && state != "ghost" && FormattedMessage.TryFromMarkup(_navMap.GetNearestBeaconString(body), out var nearest))
                    beacon = nearest.ToString();
            }
        }

        return new PlayerFacts(
            character,
            jobId,
            jobName,
            antags,
            objectives,
            briefing,
            state,
            ssd,
            beacon,
            _spawnedAt.TryGetValue(session.UserId, out var at) ? _timing.CurTime - at : null);
    }

    public string GetState(EntityUid? body)
    {
        if (body is not { } uid || !Exists(uid) || HasComp<GhostComponent>(uid))
            return "ghost";

        if (!TryComp(uid, out MobStateComponent? mobState))
            return "alive";

        return mobState.CurrentState switch
        {
            MobState.Dead => "dead",
            MobState.Critical or MobState.SoftCrit => "crit",
            _ => "alive",
        };
    }

    private EntityUid? Body(Guid user)
    {
        if (!_player.TryGetSessionById(new NetUserId(user), out var session))
            return null;

        if (session.AttachedEntity is { } attached && Exists(attached) && !HasComp<GhostComponent>(attached))
            return attached;

        return _minds.TryGetMind(session, out _, out var mind) && mind.OwnedEntity is { } owned && Exists(owned)
            ? owned
            : null;
    }

    public Inventory? GetInventory(Guid user)
    {
        if (Body(user) is not { } body)
            return null;

        var items = new List<LiveItem>();
        foreach (var held in _hands.EnumerateHeld(body))
        {
            AddItem(items, "hand", held);
        }

        if (_inventory.TryGetContainerSlotEnumerator(body, out var slots))
        {
            while (items.Count < MaxItems && slots.NextItem(out var item, out var slot))
            {
                AddItem(items, slot.Name, item);
            }
        }

        return new Inventory(items);
    }

    private void AddItem(List<LiveItem> items, string slot, EntityUid uid)
    {
        if (items.Count >= MaxItems)
            return;

        items.Add(Item(slot, uid));
        if (!TryComp(uid, out StorageComponent? storage))
            return;

        foreach (var inside in storage.Container.ContainedEntities.Take(MaxBagItems))
        {
            if (items.Count >= MaxItems)
                return;

            items.Add(Item($"{slot}/{Name(uid)}", inside));
        }
    }

    private LiveItem Item(string slot, EntityUid uid, float? distance = null)
    {
        return new LiveItem(slot, Name(uid), Prototype(uid)?.ID, GetNetEntity(uid).Id, distance);
    }

    public Health? GetHealth(Guid user)
    {
        if (Body(user) is not { } body)
            return null;

        var damage = TryComp(body, out DamageableComponent? damageable)
            ? _damageable.GetAllDamage((body, damageable)).DamageDict
                .Where(d => d.Value > 0)
                .ToDictionary(d => d.Key.ToString(), d => d.Value.Float())
            : new Dictionary<string, float>();

        float? blood = null;
        float? bleed = null;
        if (TryComp(body, out BloodstreamComponent? bloodstream))
        {
            blood = _bloodstream.GetBloodLevel((body, bloodstream));
            bleed = bloodstream.BleedAmount;
        }

        var diseases = TryComp(body, out DiseaseCarrierComponent? carrier)
            ? carrier.Diseases.ContainedEntities.Take(MaxItems).Select(d => Name(d)).ToList()
            : new List<string>();

        return new Health(
            GetState(body),
            damage,
            blood,
            bleed,
            TryComp(body, out TemperatureComponent? temperature) ? temperature.Temperature : null,
            diseases);
    }

    public Inspected? Inspect(int entity)
    {
        if (!TryGetEntity(new NetEntity(entity), out var found) || !Exists(found.Value))
            return null;

        var uid = found.Value;
        var components = new Dictionary<string, object>();
        if (TryComp(uid, out AnomalyCoreComponent? core))
        {
            components["AnomalyCore"] = new
            {
                core.IsDecayed,
                SecondsToDecay = Math.Max(0, (int) (core.DecayMoment - _timing.CurTime).TotalSeconds),
            };
        }

        if (TryComp(uid, out StackComponent? stack))
            components["Stack"] = new { stack.Count };
        if (TryComp(uid, out BatteryComponent? battery))
            components["Battery"] = new { battery.LastCharge, battery.MaxCharge };
        if (TryComp(uid, out DamageableComponent? damageable))
            components["Damageable"] = new { TotalDamage = _damageable.GetTotalDamage((uid, damageable)).Float() };
        if (TryComp(uid, out StorageComponent? storage))
            components["Storage"] = storage.Container.ContainedEntities.Take(MaxBagItems).Select(i => Name(i)).ToList();

        components["All"] = AllComps(uid)
            .Select(c => Factory.GetComponentName(c.GetType()))
            .Order()
            .Take(MaxComponents)
            .ToList();

        var description = Description(uid);
        return new Inspected(
            Name(uid),
            Prototype(uid)?.ID,
            description.Length > MaxDescription ? description[..MaxDescription] : description,
            components);
    }

    public Nearby? GetNearby(Guid user, float radius)
    {
        if (Body(user) is not { } body)
            return null;

        var center = _transform.GetMapCoordinates(body);
        if (center.MapId == MapId.Nullspace)
            return null;

        radius = Math.Clamp(radius, 1, MaxRadius);
        var players = new List<LivePlayer>();
        var entities = new List<LiveItem>();
        foreach (var uid in _lookup.GetEntitiesInRange(center, radius, LookupFlags.Dynamic | LookupFlags.Sundries)
                     .Take(MaxNearbyScanned))
        {
            if (uid == body || HasComp<GhostComponent>(uid))
                continue;

            var distance = (_transform.GetMapCoordinates(uid).Position - center.Position).Length();
            if (TryComp(uid, out ActorComponent? actor))
                players.Add(new LivePlayer(actor.PlayerSession.Name, Name(uid), distance, GetState(uid)));
            else if (HasComp<MobStateComponent>(uid))
                players.Add(new LivePlayer(null, Name(uid), distance, GetState(uid)));
            else
                entities.Add(Item("рядом", uid, distance));
        }

        return new Nearby(
            players.OrderBy(p => p.Distance).Take(MaxNearbyPlayers).ToList(),
            entities.OrderBy(e => e.Distance).Take(MaxNearbyEntities).ToList());
    }
}

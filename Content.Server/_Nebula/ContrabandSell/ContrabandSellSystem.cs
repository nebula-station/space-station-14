// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Server.Administration.Logs;
using Content.Server.Cargo.Systems;
using Content.Server.Store.Conditions;
using Content.Server._Nebula.Store.Conditions;
using Content.Shared._Nebula.ContrabandSell;
using Content.Shared._Nebula.Wardrobe;
using Content.Shared.Access.Systems;
using Content.Shared.Cargo.Components;
using Content.Shared.Cargo.Prototypes;
using Content.Shared.Containers;
using Content.Shared.Database;
using Content.Shared.EntityTable;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Research.Prototypes;
using Content.Shared.Station.Systems;
using Content.Shared.Storage.Components;
using Content.Shared.Store;
using Content.Shared.Store.Components;
using Content.Shared.Tag;
using Content.Shared.VendingMachines;
using Content.Shared.Whitelist;
using Robust.Server.GameObjects;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Prototypes;

namespace Content.Server._Nebula.ContrabandSell;

public sealed partial class ContrabandSellSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _proto = default!;
    [Dependency] private IComponentFactory _factory = default!;
    [Dependency] private IAdminLogManager _adminLog = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private StationSystem _station = default!;
    [Dependency] private CargoSystem _cargo = default!;
    [Dependency] private AccessReaderSystem _access = default!;
    [Dependency] private EntityTableSystem _entityTable = default!;

    private readonly Dictionary<string, Dictionary<EntProtoId, int>> _prices = new();
    private readonly HashSet<Entity<ContrabandSellPadComponent>> _pads = new();
    private readonly HashSet<EntityUid> _onPad = new();

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<ContrabandSellConsoleComponent, BoundUIOpenedEvent>(OnOpened);
        SubscribeLocalEvent<ContrabandSellConsoleComponent, ContrabandSellAppraiseMessage>(OnAppraise);
        SubscribeLocalEvent<ContrabandSellConsoleComponent, ContrabandSellSellMessage>(OnSell);
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnPrototypesReloaded);
    }

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        _prices.Clear();
    }

    private void OnOpened(Entity<ContrabandSellConsoleComponent> ent, ref BoundUIOpenedEvent args)
    {
        UpdateUi(ent);
    }

    private void OnAppraise(Entity<ContrabandSellConsoleComponent> ent, ref ContrabandSellAppraiseMessage args)
    {
        UpdateUi(ent);
    }

    private void OnSell(Entity<ContrabandSellConsoleComponent> ent, ref ContrabandSellSellMessage args)
    {
        if (!_access.IsAllowed(args.Actor, ent))
        {
            _audio.PlayPvs(ent.Comp.DenySound, ent);
            return;
        }

        if (_station.GetOwningStation(ent) is not { } station ||
            !TryComp<StationBankAccountComponent>(station, out var bank) ||
            !_cargo.TryGetAccount((station, bank), ent.Comp.Account, out _))
        {
            _audio.PlayPvs(ent.Comp.DenySound, ent);
            UpdateUi(ent);
            return;
        }

        var goods = GetGoods(ent);
        if (goods.Count == 0)
        {
            _audio.PlayPvs(ent.Comp.DenySound, ent);
            UpdateUi(ent);
            return;
        }

        var total = goods.Sum(g => g.Price);
        var names = string.Join(", ", goods.Select(g => ToPrettyString(g.Uid)));

        foreach (var (uid, _) in goods)
        {
            QueueDel(uid);
        }

        _cargo.UpdateBankAccount((station, bank), total, ent.Comp.Account);

        _adminLog.Add(LogType.Action,
            LogImpact.Medium,
            $"{ToPrettyString(args.Actor):user} sold {goods.Count} contraband items for {total} to the {ent.Comp.Account} account via {ToPrettyString(ent):console}: {names}");

        _audio.PlayPvs(ent.Comp.SellSound, ent);
        UpdateUi(ent, appraise: false);
    }

    private void UpdateUi(Entity<ContrabandSellConsoleComponent> ent, bool appraise = true)
    {
        var balance = 0;
        var enabled = _station.GetOwningStation(ent) is { } station &&
                      _cargo.TryGetAccount(station, ent.Comp.Account, out balance);

        var appraisal = 0;
        var count = 0;
        if (enabled && appraise)
        {
            var goods = GetGoods(ent);
            appraisal = goods.Sum(g => g.Price);
            count = goods.Count;
        }

        _ui.SetUiState(ent.Owner,
            ContrabandSellConsoleUiKey.Key,
            new ContrabandSellConsoleState(appraisal, count, balance, ent.Comp.Account, enabled));
    }

    public List<(EntityUid Uid, int Price)> GetGoods(Entity<ContrabandSellConsoleComponent> ent)
    {
        var goods = new List<(EntityUid Uid, int Price)>();
        var xform = Transform(ent);
        if (xform.GridUid is not { } grid)
            return goods;

        var prices = GetPrices(ent.Comp.Catalog);

        _pads.Clear();
        _lookup.GetEntitiesInRange(xform.Coordinates, ent.Comp.PadRange, _pads);

        var seen = new HashSet<EntityUid>();
        foreach (var pad in _pads)
        {
            var padXform = Transform(pad);
            if (!padXform.Anchored || padXform.GridUid != grid)
                continue;

            _onPad.Clear();
            _lookup.GetEntitiesIntersecting(pad, _onPad, LookupFlags.Dynamic | LookupFlags.Sundries);

            foreach (var item in _onPad)
            {
                if (Transform(item).Anchored || !seen.Add(item))
                    continue;

                Collect(item, prices, goods);
            }
        }

        return goods;
    }

    private void Collect(EntityUid uid, Dictionary<EntProtoId, int> prices, List<(EntityUid Uid, int Price)> goods)
    {
        if (EntityManager.IsQueuedForDeletion(uid) || IsAlive(uid))
            return;

        if (MetaData(uid).EntityPrototype is { } proto &&
            prices.TryGetValue(proto.ID, out var price))
        {
            if (HasLivingContents(uid))
                return;

            goods.Add((uid, price));
        }

        var children = Transform(uid).ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            Collect(child, prices, goods);
        }
    }

    private bool IsAlive(EntityUid uid)
    {
        return HasComp<MobStateComponent>(uid) ||
               TryComp<MindContainerComponent>(uid, out var mind) && mind.HasMind;
    }

    private bool HasLivingContents(EntityUid uid)
    {
        var children = Transform(uid).ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (IsAlive(child) || HasLivingContents(child))
                return true;
        }

        return false;
    }

    public Dictionary<EntProtoId, int> GetPrices(ProtoId<ContrabandSellCatalogPrototype> catalogId)
    {
        if (_prices.TryGetValue(catalogId, out var cached))
            return cached;

        var prices = new Dictionary<EntProtoId, int>();
        _prices[catalogId] = prices;

        if (!_proto.TryIndex(catalogId, out var catalog))
            return prices;

        var excluded = new HashSet<EntProtoId>(catalog.Blacklist);
        if (catalog.ExcludeObtainable)
            excluded.UnionWith(CollectObtainable());

        foreach (var group in catalog.Groups)
        {
            foreach (var id in GetGroupEntities(group))
            {
                if (excluded.Contains(id))
                    continue;

                if (!prices.TryGetValue(id, out var existing) || existing < group.Price)
                    prices[id] = group.Price;
            }
        }

        foreach (var (id, price) in GetUplinkPrices(catalog))
        {
            if (excluded.Contains(id) || prices.ContainsKey(id))
                continue;

            prices[id] = price;
        }

        return prices;
    }

    private HashSet<EntProtoId> GetGroupEntities(ContrabandSellGroup group)
    {
        var result = new HashSet<EntProtoId>(group.Entities);

        if (group.Parents.Count > 0)
        {
            var parents = group.Parents.Select(p => p.Id).ToHashSet();
            foreach (var proto in _proto.EnumeratePrototypes<EntityPrototype>())
            {
                if (proto.Abstract)
                    continue;

                foreach (var (parent, _) in _proto.EnumerateAllParents<EntityPrototype>(proto.ID, true))
                {
                    if (!parents.Contains(parent))
                        continue;

                    result.Add(proto.ID);
                    break;
                }
            }
        }

        if (group.StoreCurrencies.Count > 0)
        {
            foreach (var listing in _proto.EnumeratePrototypes<ListingPrototype>())
            {
                if (listing.ProductEntity is not { } product)
                    continue;

                if (group.StoreCurrencies.Any(c => listing.Cost.ContainsKey(c)))
                    result.Add(product);
            }
        }

        return result;
    }

    private Dictionary<EntProtoId, int> GetUplinkPrices(ContrabandSellCatalogPrototype catalog)
    {
        var agent = new Dictionary<EntProtoId, int>();
        var operative = new Dictionary<EntProtoId, int>();

        if (!_proto.TryIndex(catalog.Uplink, out var uplink) ||
            !uplink.TryComp<StoreComponent>(out var store, _factory))
            return agent;

        var agentTags = catalog.AgentTags.ToHashSet();
        var operativeTags = catalog.OperativeTags.ToHashSet();

        foreach (var listing in _proto.EnumeratePrototypes<ListingPrototype>())
        {
            if (listing.ProductEntity is not { } product ||
                !listing.Cost.TryGetValue(catalog.Currency, out var cost) ||
                cost <= 0 ||
                !listing.Categories.Any(store.Categories.Contains) ||
                !IsUplinkProduct(product))
                continue;

            if (IsAvailable(listing, agentTags))
                KeepCheapest(agent, product, (int) Math.Round((double) cost * catalog.AgentRate));
            else if (IsAvailable(listing, operativeTags))
                KeepCheapest(operative, product, (int) Math.Round((double) cost * catalog.OperativeRate));
        }

        foreach (var (product, price) in operative)
        {
            agent.TryAdd(product, price);
        }

        return agent;
    }

    private static void KeepCheapest(Dictionary<EntProtoId, int> prices, EntProtoId product, int price)
    {
        if (!prices.TryGetValue(product, out var existing) || price < existing)
            prices[product] = price;
    }

    private bool IsUplinkProduct(EntProtoId product)
    {
        return _proto.TryIndex(product, out var proto) && GetFillContents(proto).Count == 0;
    }

    private static bool IsAvailable(ListingPrototype listing, HashSet<ProtoId<TagPrototype>> tags)
    {
        if (listing.Conditions == null)
            return true;

        foreach (var condition in listing.Conditions)
        {
            switch (condition)
            {
                case StoreWhitelistCondition whitelist:
                    if (whitelist.Whitelist != null && !Matches(whitelist.Whitelist, tags))
                        return false;
                    if (whitelist.Blacklist != null && Matches(whitelist.Blacklist, tags))
                        return false;
                    break;
                case StoreBlacklistCondition blacklist:
                    if (Matches(blacklist.Blacklist, tags))
                        return false;
                    break;
            }
        }

        return true;
    }

    private static bool Matches(EntityWhitelist list, HashSet<ProtoId<TagPrototype>> tags)
    {
        if (list.Tags is not { Count: > 0 } listTags)
            return false;

        return list.RequireAll ? listTags.All(tags.Contains) : listTags.Any(tags.Contains);
    }

    private HashSet<EntProtoId> CollectObtainable()
    {
        var roots = new List<EntProtoId>();

        foreach (var recipe in _proto.EnumeratePrototypes<LatheRecipePrototype>())
        {
            if (recipe.Result is { } result)
                roots.Add(result);
        }

        foreach (var product in _proto.EnumeratePrototypes<CargoProductPrototype>())
        {
            roots.Add(product.Product);
        }

        foreach (var inventory in _proto.EnumeratePrototypes<VendingMachineInventoryPrototype>())
        {
            roots.AddRange(inventory.StartingInventory.Keys);
            if (inventory.EmaggedInventory != null)
                roots.AddRange(inventory.EmaggedInventory.Keys);
            if (inventory.ContrabandInventory != null)
                roots.AddRange(inventory.ContrabandInventory.Keys);
        }

        foreach (var category in _proto.EnumeratePrototypes<WardrobeCategoryPrototype>())
        {
            foreach (var set in category.Sets)
            {
                roots.AddRange(set.Items);
            }
        }

        var obtainable = new HashSet<EntProtoId>();
        foreach (var root in roots)
        {
            AddWithContents(root, obtainable);
        }

        return obtainable;
    }

    private void AddWithContents(EntProtoId id, HashSet<EntProtoId> obtainable)
    {
        if (!obtainable.Add(id) || !_proto.TryIndex(id, out var proto))
            return;

        foreach (var child in GetFillContents(proto))
        {
            AddWithContents(child, obtainable);
        }
    }

    private List<EntProtoId> GetFillContents(EntityPrototype proto)
    {
        var contents = new List<EntProtoId>();

#pragma warning disable CS0618
        if (proto.TryComp<StorageFillComponent>(out var storageFill, _factory))
#pragma warning restore CS0618
        {
            foreach (var entry in storageFill.Contents)
            {
                if (entry.PrototypeId is { } entryId)
                    contents.Add(entryId);
            }
        }

        if (proto.TryComp<ContainerFillComponent>(out var containerFill, _factory))
        {
            foreach (var items in containerFill.Containers.Values)
            {
                contents.AddRange(items);
            }
        }

        if (proto.TryComp<EntityTableContainerFillComponent>(out var tableFill, _factory))
        {
            foreach (var table in tableFill.Containers.Values)
            {
                contents.AddRange(_entityTable.ListSpawns(table).Select(s => s.spawn));
            }
        }

        return contents;
    }
}

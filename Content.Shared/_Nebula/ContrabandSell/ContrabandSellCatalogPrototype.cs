// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Store;
using Content.Shared.Tag;
using Robust.Shared.Prototypes;

namespace Content.Shared._Nebula.ContrabandSell;

[Prototype]
public sealed partial class ContrabandSellCatalogPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField]
    public ProtoId<CurrencyPrototype> Currency = "Telecrystal";

    [DataField]
    public EntProtoId Uplink = "BaseUplinkRadio";

    [DataField]
    public int AgentRate = 1000;

    [DataField]
    public int OperativeRate = 750;

    [DataField]
    public List<ProtoId<TagPrototype>> AgentTags = [];

    [DataField]
    public List<ProtoId<TagPrototype>> OperativeTags = new() { "NukeOpsUplink" };

    [DataField]
    public bool ExcludeObtainable = true;

    [DataField]
    public List<EntProtoId> Blacklist = [];

    [DataField]
    public List<ContrabandSellGroup> Groups = [];
}

[DataDefinition]
public sealed partial class ContrabandSellGroup
{
    [DataField(required: true)]
    public int Price;

    [DataField]
    public List<EntProtoId> Entities = [];

    [DataField]
    public List<EntProtoId> Parents = [];

    [DataField]
    public List<ProtoId<CurrencyPrototype>> StoreCurrencies = [];
}

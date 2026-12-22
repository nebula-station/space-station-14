// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared._Nebula.ContrabandSell;
using Content.Shared.Cargo.Prototypes;
using Robust.Shared.Audio;
using Robust.Shared.Prototypes;

namespace Content.Server._Nebula.ContrabandSell;

[RegisterComponent, Access(typeof(ContrabandSellSystem))]
public sealed partial class ContrabandSellConsoleComponent : Component
{
    [DataField]
    public ProtoId<ContrabandSellCatalogPrototype> Catalog = "Security";

    [DataField]
    public ProtoId<CargoAccountPrototype> Account = "Security";

    [DataField]
    public float PadRange = 2f;

    [DataField]
    public SoundSpecifier SellSound = new SoundPathSpecifier("/Audio/Effects/Cargo/ping.ogg");

    [DataField]
    public SoundSpecifier DenySound = new SoundPathSpecifier("/Audio/Effects/Cargo/buzz_two.ogg");
}

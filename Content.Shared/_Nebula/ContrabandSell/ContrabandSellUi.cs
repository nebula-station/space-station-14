// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared.Cargo.Prototypes;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._Nebula.ContrabandSell;

[Serializable, NetSerializable]
public enum ContrabandSellConsoleUiKey : byte
{
    Key,
}

[Serializable, NetSerializable]
public sealed class ContrabandSellConsoleState(
    int appraisal,
    int count,
    int balance,
    ProtoId<CargoAccountPrototype> account,
    bool enabled) : BoundUserInterfaceState
{
    public readonly int Appraisal = appraisal;
    public readonly int Count = count;
    public readonly int Balance = balance;
    public readonly ProtoId<CargoAccountPrototype> Account = account;
    public readonly bool Enabled = enabled;
}

[Serializable, NetSerializable]
public sealed class ContrabandSellAppraiseMessage : BoundUserInterfaceMessage;

[Serializable, NetSerializable]
public sealed class ContrabandSellSellMessage : BoundUserInterfaceMessage;

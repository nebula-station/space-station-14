// SPDX-FileCopyrightText: 2026 DefinitelyNotMori
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Shared._Nebula.Roles;
using Content.Shared.Roles;
using NUnit.Framework;

namespace Content.Tests.Server._Nebula;

[TestFixture]
public sealed class PlaytimeAccessTest
{
    [TestCase(PlaytimeAccess.Normal, false)]
    [TestCase(PlaytimeAccess.NonCommand, true)]
    [TestCase(PlaytimeAccess.All, true)]
    public void OnlyPlaytimeRequirementsCanBeBypassed(PlaytimeAccess access, bool bypasses)
    {
        Assert.That(access.Bypasses(new OverallPlaytimeRequirement()), Is.EqualTo(bypasses));
        Assert.That(access.Bypasses(new DepartmentTimeRequirement()), Is.EqualTo(bypasses));
        Assert.That(access.Bypasses(new RoleTimeRequirement()), Is.EqualTo(bypasses));
        Assert.That(access.Bypasses(new AgeRequirement()), Is.False);
    }
}

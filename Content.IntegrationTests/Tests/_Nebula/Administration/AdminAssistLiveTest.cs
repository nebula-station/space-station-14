// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

#nullable enable
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Content.Client._Nebula.Administration;
using Content.IntegrationTests.Fixtures;
using Content.IntegrationTests.Fixtures.Attributes;
using Content.Server._Nebula.Administration.Systems;
using Content.Server.Administration;
using Content.Shared._Nebula.Administration;
using Content.Shared.Hands.EntitySystems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using ServerBriefingSystem = Content.Server._Nebula.Administration.Systems.AdminAssistBriefingSystem;

namespace Content.IntegrationTests.Tests._Nebula.Administration;

[TestFixture]
public sealed class AdminAssistLiveTest : GameTest
{
    public override PoolSettings PoolSettings => new()
    {
        DummyTicker = false,
        Connected = true,
        Dirty = true,
    };

    [Test]
    public async Task LiveEndpointsDescribeThePlayer()
    {
        var api = Server.ResolveDependency<ServerApi>();
        var facts = Server.System<AdminAssistFactsSystem>();
        var hands = Server.System<SharedHandsSystem>();
        var build = typeof(ServerApi).GetMethod("BuildLive", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var user = ServerSession!.UserId.UserId;

        object? Get(string path) => build.Invoke(api, [new Uri($"http://localhost/admin_assist/live/{path}")]);

        await Server.WaitAssertion(() =>
        {
            var body = ServerSession.AttachedEntity!.Value;
            var crowbar = SEntMan.SpawnEntity("Crowbar", SEntMan.GetComponent<TransformComponent>(body).Coordinates);
            Assert.That(hands.TryPickupAnyHand(body, crowbar), Is.True);

            var inventory = (AdminAssistFactsSystem.Inventory) Get($"inventory?user={user}")!;
            var held = inventory.Items.Single(i => i.Prototype == "Crowbar");
            var inspected = (AdminAssistFactsSystem.Inspected) Get($"entity?entity={held.Entity}")!;
            var health = (AdminAssistFactsSystem.Health) Get($"health?user={user}")!;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(held.Slot, Is.EqualTo("hand"));
                Assert.That(inspected.Prototype, Is.EqualTo("Crowbar"));
                Assert.That(health.State, Is.EqualTo("alive"));
                Assert.That(Get($"nearby?user={user}&radius=1e9"), Is.Not.Null);
                Assert.That(facts.GetFacts(ServerSession).State, Is.EqualTo("alive"));

                foreach (var bad in new[]
                         {
                             "inventory",
                             "inventory?user=x",
                             $"inventory?user={Guid.NewGuid()}",
                             "health?user=",
                             $"nearby?user={user}",
                             $"nearby?user={user}&radius=NaN",
                             "entity?entity=-1",
                             "entity?entity=999999999",
                             "entity?entity=x",
                             "players",
                             string.Empty,
                         })
                {
                    Assert.That(Get(bad), Is.Null, bad);
                }

                foreach (var answer in new[] { (object) inventory, inspected, health, Get($"nearby?user={user}&radius=7")! })
                {
                    Assert.That(() => JsonSerializer.Serialize(answer, answer.GetType()), Throws.Nothing);
                }
            }
        });
    }

    [Test]
    public async Task FactsAndTimersAreReadable()
    {
        await Client.WaitAssertion(() =>
        {
            var facts = new AdminAssistFactsEvent(
                new NetUserId(Guid.NewGuid()), "инженер", ["Агент"], ["Украсть диск (0%)"], "alive", false, "мостик", TimeSpan.FromMinutes(65));
            var text = AdminAssistFactsStrip.Text(facts, null);
            using (Assert.EnterMultipleScope())
            {
                foreach (var part in new[] { "инженер", "Агент", "мостик", "1:05:00" })
                {
                    Assert.That(text, Does.Contain(part));
                }

                foreach (var state in new[] { "lobby", "alive", "crit", "dead", "ghost" })
                {
                    Assert.That(Loc.TryGetString($"admin-assist-facts-{state}", out _), Is.True, state);
                }

                Assert.That(AdminAssistWaitLabel.Format(TimeSpan.FromSeconds(192)), Is.EqualTo("3:12"));
                Assert.That(AdminAssistPriority.KindText("known_bug"), Is.Not.Empty);
            }
        });
    }

    [Test]
    public void QuickRepliesAreRead()
    {
        var replies = ServerBriefingSystem.ReadQuickReplies(
            ["Где вы = Уточните = где вы", "без текста =", "мусор", "", " = нет имени"]);
        Assert.That(replies, Is.EqualTo(new[] { ("Где вы", "Уточните = где вы") }));
    }

    [Test]
    public void OnlyCuratorsDecideOnTestCasesEntriesAndReports()
    {
        AdminAssistQueueAction[] everyone =
        [
            AdminAssistQueueAction.ProposalSave,
            AdminAssistQueueAction.ProposalSkip,
            AdminAssistQueueAction.ProposalDrop,
        ];
        foreach (var action in Enum.GetValues<AdminAssistQueueAction>())
        {
            Assert.That(ServerBriefingSystem.IsCuratorOnly(action), Is.EqualTo(!everyone.Contains(action)), action.ToString());
        }

        var kinds = Enum.GetValues<AdminAssistQueueAction>().Select(ServerBriefingSystem.RequestKind).ToList();
        Assert.That(kinds, Has.None.Null);
        Assert.That(kinds, Is.Unique);
        Assert.That(ServerBriefingSystem.IsCuratorOnly((AdminAssistQueueAction) 200), Is.True);
        Assert.That(ServerBriefingSystem.RequestKind((AdminAssistQueueAction) 200), Is.Null);
    }
}

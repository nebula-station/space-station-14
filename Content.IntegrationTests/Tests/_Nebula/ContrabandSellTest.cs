// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Linq;
using Content.Server._Nebula.ContrabandSell;
using Content.Shared._Nebula.ContrabandSell;
using Content.Shared.PDA;
using Content.Shared.Storage.EntitySystems;

namespace Content.IntegrationTests.Tests._Nebula;

[TestFixture]
[TestOf(typeof(ContrabandSellSystem))]
public sealed class ContrabandSellTest
{
    private static readonly ProtoId<ContrabandSellCatalogPrototype> Catalog = "Security";

    [TestPrototypes]
    private const string ObtainablePrototypes = """
        - type: entity
          id: ContrabandSellTestContainer
          components:
          - type: ContainerFill
            containers:
              contents:
              - ContrabandSellTestContents

        - type: entity
          id: ContrabandSellTestContents

        - type: vendingMachineInventory
          id: ContrabandSellTestInventory
          startingInventory:
            ContrabandSellTestContainer: 1

        - type: contrabandSellCatalog
          id: ContrabandSellTestCatalog
          blacklist:
          - ContrabandSellTestContainer
          groups:
          - price: 100
            entities:
            - ContrabandSellTestContents
        """;

    [Test]
    public async Task CatalogPrices()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var sell = server.System<ContrabandSellSystem>();

        await server.WaitAssertion(() =>
        {
            var prices = sell.GetPrices(Catalog);

            foreach (var (id, price) in prices.OrderBy(p => p.Value).ThenBy(p => p.Key.Id))
            {
                TestContext.Out.WriteLine($"{price,7} {id}");
            }

            Assert.Multiple(() =>
            {
                Assert.That(prices["Emag"], Is.EqualTo(15000));
                Assert.That(prices["SingularityBeacon"], Is.EqualTo(45000));
                Assert.That(prices["BloodOrb"], Is.EqualTo(5000));
                Assert.That(prices["WeaponStaffChaos"], Is.EqualTo(20000));
                Assert.That(prices["EnergyKatana"], Is.EqualTo(50000));
                Assert.That(prices.ContainsKey("ThrowingStarNinja"), Is.False);
                Assert.That(prices.ContainsKey("MagazinePistol"), Is.False);
                Assert.That(prices.ContainsKey("GrenadeBlast"), Is.False);
                Assert.That(prices.ContainsKey("ClothingMaskNinja"), Is.False);
                Assert.That(prices.ContainsKey("ClothingUniformJumpsuitNinja"), Is.False);
            });
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BlacklistedObtainableContainerExcludesContents()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var sell = server.System<ContrabandSellSystem>();

        await server.WaitAssertion(() =>
        {
            var prices = sell.GetPrices("ContrabandSellTestCatalog");
            Assert.That(prices.ContainsKey("ContrabandSellTestContents"), Is.False);
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PadGoods()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true });
        var server = pair.Server;
        var entMan = server.EntMan;
        var sell = server.System<ContrabandSellSystem>();
        var storage = server.System<SharedStorageSystem>();

        var map = await pair.CreateTestMap();

        await server.WaitAssertion(() =>
        {
            var console = entMan.SpawnAtPosition("ComputerContrabandSell", map.GridCoords);
            entMan.SpawnAtPosition("ContrabandSellPad", map.GridCoords);

            var emag = entMan.SpawnAtPosition("Emag", map.GridCoords);
            entMan.SpawnAtPosition("MagazinePistol", map.GridCoords);
            var bag = entMan.SpawnAtPosition("ClothingBackpack", map.GridCoords);
            var card = entMan.Spawn("NinjaIDCard");
            Assert.That(storage.Insert(bag, card, out _, playSound: false), "The card did not fit in the bag.");
            var pda = entMan.SpawnAtPosition("NinjaPDA", map.GridCoords);
            var pdaCard = entMan.GetComponent<PdaComponent>(pda).IdSlot.Item;
            Assert.That(pdaCard, Is.Not.Null);
            entMan.SpawnAtPosition("MobHuman", map.GridCoords);

            Entity<ContrabandSellConsoleComponent> saleConsole = (console, entMan.GetComponent<ContrabandSellConsoleComponent>(console));
            var goods = sell.GetGoods(saleConsole);
            var sold = goods.Select(g => g.Uid).ToHashSet();

            Assert.Multiple(() =>
            {
                Assert.That(sold, Is.EquivalentTo(new[] { emag, card, pda, pdaCard!.Value }));
                Assert.That(goods.Sum(g => g.Price), Is.EqualTo(165000));
            });

            entMan.QueueDeleteEntity(emag);
            entMan.QueueDeleteEntity(card);
            entMan.QueueDeleteEntity(pda);
            Assert.That(sell.GetGoods(saleConsole), Is.Empty);
        });

        await pair.CleanReturnAsync();
    }
}

using Content.IntegrationTests.Fixtures;
using Content.Shared.Body;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Preferences;
using Robust.Client.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._Nebula;

public sealed class MarkingLayerOrderTest : GameTest
{
    [TestPrototypes]
    private const string Prototypes = @"
- type: marking
  id: ChestLayerOrderTestMarking
  bodyPart: Chest
  sprites: [{ sprite: Mobs/Customization/human_hair.rsi, state: afro }]

- type: marking
  id: HeadLayerOrderTestMarking
  bodyPart: Head
  sprites: [{ sprite: Mobs/Customization/human_hair.rsi, state: afro }]

- type: marking
  id: HairLayerOrderTestMarking
  bodyPart: Hair
  sprites: [{ sprite: Mobs/Customization/human_hair.rsi, state: afro }]
";

    [Test]
    public async Task ProfileOrderSwapsMarkingLayersAndCanRestoreDefaults()
    {
        await Client.WaitAssertion(() =>
        {
            var profile = CreateProfile();
            var doll = CProtoMan.Index<SpeciesPrototype>(profile.Species).DollPrototype;
            var body = CEntMan.SpawnEntity(doll, MapCoordinates.Nullspace);
            var visualBody = CEntMan.System<SharedVisualBodySystem>();
            var sprite = CEntMan.System<SpriteSystem>();

            try
            {
                int Chest() => sprite.LayerMapGet(body, "ChestLayerOrderTestMarking-afro");
                int Head() => sprite.LayerMapGet(body, "HeadLayerOrderTestMarking-afro");

                visualBody.ApplyProfileTo(body, profile);
                Assert.That(Chest(), Is.LessThan(Head()));

                var reordered = profile.Appearance.WithMarkingLayerOrder([HumanoidVisualLayers.Head, HumanoidVisualLayers.Chest]);
                visualBody.ApplyProfileTo(body, profile.WithCharacterAppearance(reordered));
                Assert.That(Chest(), Is.GreaterThan(Head()));

                visualBody.ApplyProfileTo(body, profile);
                Assert.That(Chest(), Is.LessThan(Head()));
            }
            finally
            {
                CEntMan.DeleteEntity(body);
            }
        });
    }

    [Test]
    public async Task ServerOrderReachesClientWithoutCrossingEquipmentLayers()
    {
        var map = await Pair.CreateTestMap();
        HumanoidCharacterProfile profile = default!;
        var body = EntityUid.Invalid;

        await Server.WaitAssertion(() =>
        {
            profile = CreateProfile();
            body = SEntMan.SpawnAtPosition("MobHuman", map.GridCoords);
            Server.PlayerMan.SetAttachedEntity(Pair.Player!, body);
            SEntMan.System<SharedVisualBodySystem>().ApplyProfileTo(body, profile);
        });
        await Pair.RunTicksSync(10);

        var clientBody = Pair.ToClientUid(body);
        var sprite = CEntMan.System<SpriteSystem>();
        int Chest() => sprite.LayerMapGet(clientBody, "ChestLayerOrderTestMarking-afro");
        int Head() => sprite.LayerMapGet(clientBody, "HeadLayerOrderTestMarking-afro");

        await Client.WaitAssertion(() => Assert.That(Chest(), Is.LessThan(Head())));
        await Server.WaitAssertion(() =>
        {
            var reordered = profile.Appearance.WithMarkingLayerOrder(
                [HumanoidVisualLayers.Hair, HumanoidVisualLayers.Head, HumanoidVisualLayers.Chest]);
            SEntMan.System<SharedVisualBodySystem>().ApplyProfileTo(body, profile.WithCharacterAppearance(reordered));
        });
        await Pair.RunTicksSync(10);

        await Client.WaitAssertion(() =>
        {
            var uniform = sprite.LayerMapGet(clientBody, "jumpsuit");
            var hair = sprite.LayerMapGet(clientBody, "HairLayerOrderTestMarking-afro");
            Assert.That(Chest(), Is.GreaterThan(Head()));
            Assert.That(Chest(), Is.LessThan(uniform));
            Assert.That(hair, Is.GreaterThan(uniform));
        });
    }

    private static HumanoidCharacterProfile CreateProfile()
    {
        var profile = HumanoidCharacterProfile.DefaultWithSpecies();
        return profile.WithCharacterAppearance(profile.Appearance.WithMarkings(new()
        {
            ["Torso"] = new() { [HumanoidVisualLayers.Chest] = [new("ChestLayerOrderTestMarking", 1)] },
            ["Head"] = new()
            {
                [HumanoidVisualLayers.Head] = [new("HeadLayerOrderTestMarking", 1)],
                [HumanoidVisualLayers.Hair] = [new("HairLayerOrderTestMarking", 1)],
            },
        }));
    }
}

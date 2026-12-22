using Content.Server.Preferences.Managers;
using Content.Shared.Humanoid;

namespace Content.IntegrationTests.Tests.Preferences;

public sealed partial class ServerDbSqliteTests
{
    [Test]
    public async Task CustomMarkingLayerOrderSurvivesSave()
    {
        var server = Pair.Server;
        var db = GetDb(server);
        var preferences = (ServerPreferencesManager)server.ResolveDependency<IServerPreferencesManager>();
        var user = NewUserId();
        var profile = CharlieCharlieson();
        profile.Appearance.MarkingLayerOrder = [HumanoidVisualLayers.Head, HumanoidVisualLayers.Chest];

        await db.InitPrefsAsync(user, profile);

        var stored = await db.GetPlayerPreferencesAsync(user);
        var row = stored!.Profiles.Find(p => p.Slot == 0)!;
        Assert.That(row.OrganMarkings!.RootElement.TryGetProperty("$markingLayerOrder", out _), Is.False);
        var restored = preferences.ConvertProfiles(row);
        Assert.That(restored.MemberwiseEquals(profile));
    }
}

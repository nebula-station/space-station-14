
using Content.Shared.Preferences;

namespace Content.Client.Lobby.UI;

public sealed partial class HumanoidProfileEditor
{
    private void SetName(string newName)
    {
        Profile = Profile?.WithName(newName);
        SetDirty();

        if (!IsDirty)
            return;

        SpriteView.SetName(newName);
    }

    private void UpdateNameEdit()
    {
        NameEdit.Text = Profile?.Name ?? "";
    }

    /// <summary>
    /// Randomize values selectively while respecting locked values.
    /// </summary>
    private void RandomizeProfile()
    {
        // LuaM Start
        var previous = Profile;
        var random = previous == null
            ? HumanoidCharacterProfile.Random()
            : HumanoidCharacterProfile.Random(RandomizeLockButton.RandomizeCfg, previous);
        Profile = previous == null || random.Sex != previous.Sex
            ? random.WithDefaultOrganMarkings()
            : random.WithCharacterAppearance(PreserveOrganMarkings(random.Appearance, previous.Appearance));
        // LuaM End
        SetProfile(Profile, CharacterSlot);
        SetDirty();
    }
}

using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Robust.Shared.Prototypes;

namespace Content.Shared.Preferences;

public sealed partial class HumanoidCharacterProfile
{
    // LuaM Start
    /// <summary>
    /// Called only for new player slots and explicit sex changes. A saved empty layer
    /// is a valid player choice, so validation and loading must never infer defaults.
    /// </summary>
    public HumanoidCharacterProfile WithDefaultOrganMarkings()
    {
        var manager = IoCManager.Resolve<MarkingManager>();
        if (!manager.GetMarkingData(Species).TryGetValue("Torso", out var data))
            return this;

        var prototypes = IoCManager.Resolve<IPrototypeManager>();
        var next = new HumanoidCharacterProfile(this);
        // The appearance copy shares the nested dictionaries with the previous profile.
        var torso = Appearance.Markings.TryGetValue("Torso", out var previous)
            ? new Dictionary<HumanoidVisualLayers, List<Marking>>(previous)
            : [];
        next.Appearance.Markings["Torso"] = torso;
        torso.Remove(HumanoidVisualLayers.Breasts);
        torso.Remove(HumanoidVisualLayers.Vagina);
        torso.Remove(HumanoidVisualLayers.Penis);

        if (Sex is Sex.Female or Sex.Futanari)
        {
            Add("GenitalBreastsPair");
            Add("GenitalVaginaHuman");
        }

        if (Sex is Sex.Male or Sex.Futanari)
            Add("GenitalPenisHuman");

        return next;

        void Add(ProtoId<MarkingPrototype> id)
        {
            var marking = prototypes.Index(id);
            if (!data.Layers.Contains(marking.BodyPart) || !manager.CanBeApplied(data.Group, Sex, marking))
                return;

            var colors = MarkingColoring.GetMarkingLayerColors(marking, Appearance.SkinColor, Appearance.EyeColor, []);
            torso[marking.BodyPart] = new List<Marking> { new(id, colors) };
        }
    }
    // LuaM End
}

using Content.Shared._Nebula.Roles; // Nebula edit
using Lidgren.Network;
using Robust.Shared.Network;
using Robust.Shared.Serialization;

namespace Content.Shared.Players.PlayTimeTracking;

/// <summary>
/// Sent server -> client to inform the client of their play times.
/// </summary>
public sealed class MsgPlayTime : NetMessage
{
    public override MsgGroups MsgGroup => MsgGroups.EntityEvent;

    public Dictionary<string, TimeSpan> Trackers = new();
    public PlaytimeAccess Access; // Nebula edit

    public override void ReadFromBuffer(NetIncomingMessage buffer, IRobustSerializer serializer)
    {
        Access = (PlaytimeAccess) buffer.ReadByte(); // Nebula edit
        var count = buffer.ReadVariableInt32();
        buffer.AssertAtLeastSize(count * (NetMessageExt.MinSizeOfString + NetMessageExt.SizeOfTimeSpan));
        Trackers.EnsureCapacity(count);

        for (var i = 0; i < count; i++)
        {
            Trackers.Add(buffer.ReadString(), buffer.ReadTimeSpan());
        }

        // Nebula edit
        Access = buffer.LengthBits - buffer.Position >= 8 ? (PlaytimeAccess) buffer.ReadByte() : PlaytimeAccess.Normal;
    }

    public override void WriteToBuffer(NetOutgoingMessage buffer, IRobustSerializer serializer)
    {
        buffer.Write((byte) Access); // Nebula edit
        buffer.WriteVariableInt32(Trackers.Count);

        foreach (var (role, time) in Trackers)
        {
            buffer.Write(role);
            buffer.Write(time);
        }

        buffer.Write((byte) Access); // Nebula edit
    }
}

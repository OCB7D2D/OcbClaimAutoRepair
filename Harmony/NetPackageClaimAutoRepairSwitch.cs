using System;
using HarmonyLib;
using UnityEngine.Scripting;

[Preserve]
public class NetPackageClaimAutoRepairSwitch : NetPackage
{
    private Vector3i blockPosition;
    private int blockType;
    private bool isOn;

    public override NetPackageDirection PackageDirection => NetPackageDirection.ToServer;

    public NetPackageClaimAutoRepairSwitch Setup(Vector3i position, int type, bool requestedIsOn)
    {
        blockPosition = position;
        blockType = type;
        isOn = requestedIsOn;
        return this;
    }

    public override void read(PooledBinaryReader reader)
    {
        blockPosition = new Vector3i(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        blockType = reader.ReadInt32();
        isOn = reader.ReadBoolean();
    }

    public override void write(PooledBinaryWriter writer)
    {
        base.write(writer);
        ((System.IO.BinaryWriter)writer).Write(blockPosition.x);
        ((System.IO.BinaryWriter)writer).Write(blockPosition.y);
        ((System.IO.BinaryWriter)writer).Write(blockPosition.z);
        ((System.IO.BinaryWriter)writer).Write(blockType);
        ((System.IO.BinaryWriter)writer).Write(isOn);
    }

    public override void ProcessPackage(World world, GameManager callbacks)
    {
        if (!SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer || Sender == null || world == null)
            return;
        if (!(world.GetEntity(Sender.entityId) is EntityPlayer))
        {
            Log.Warning("[OcbClaimAutoRepair] NetPackageClaimAutoRepairSwitch: Sender has no player entity: " + Sender);
            return;
        }
        if (world.GetBlock(blockPosition).type != blockType ||
            !(world.GetTileEntity(blockPosition) is TileEntityComposite tileEntity) ||
            !tileEntity.TryGetSelfOrFeature<TEFeatureClaimAutoRepair>(out var feature))
        {
            Log.Warning("[OcbClaimAutoRepair] NetPackageClaimAutoRepairSwitch: Invalid repair block at " + blockPosition);
            return;
        }
        if (tileEntity.Owner == null || !ValidUserIdForSender(tileEntity.Owner))
        {
            Log.Warning("[OcbClaimAutoRepair] NetPackageClaimAutoRepairSwitch: Sender is not the repair block owner: " + Sender);
            return;
        }

        // A stale client still needs the authoritative state when the request is a no-op.
        if (feature.IsOn == isOn)
            feature.SynchronizeSwitchState();
        else
            feature.IsOn = isOn;
    }
}

// Vanilla composite updates also carry an owner, which must not authorize switch requests.
[HarmonyPatch(typeof(TileEntityComposite), nameof(TileEntityComposite.read),
    new Type[] { typeof(PooledBinaryReader), typeof(StreamModeRead) })]
public static class ClaimAutoRepairCompositeOwnerPatch
{
    private struct OwnerState
    {
        public bool Preserve;
        public PlatformUserIdentifierAbs Owner;
    }

    private static void Prefix(TileEntityComposite __instance, StreamModeRead _eStreamMode, out OwnerState __state)
    {
        __state = default;
        if (_eStreamMode != StreamModeRead.FromClient || __instance.TeData == null ||
            !__instance.TryGetSelfOrFeature<TEFeatureClaimAutoRepair>(out _)) return;
        __state.Preserve = true;
        __state.Owner = __instance.Owner;
    }

    private static void Postfix(TileEntityComposite __instance, OwnerState __state)
    {
        if (__state.Preserve) __instance.Owner = __state.Owner;
    }
}

using UnityEngine;

public class TEFeatureClaimAutoRepair : TEFeatureAbs
{
    public float RepairSpeed = 2000f;
    private bool isOn;

    public bool IsOn
    {
        get => isOn;
        set
        {
            if (isOn == value) return;
            isOn = value;
            SetModified();
        }
    }

    public override void Init(TileEntityComposite parent, TileEntityFeatureData featureData)
    {
        base.Init(parent, featureData);
        featureData.Props.ParseFloat("ClaimAutoRepairSpeedFactor", ref RepairSpeed);
    }

    public override void CopyFromInternal(TileEntityComposite other)
    {
        if (other.TryGetSelfOrFeature<TEFeatureClaimAutoRepair>(out var feature))
            isOn = feature.isOn;
    }

    public override void Read(PooledBinaryReader br, StreamModeRead streamMode)
    {
        base.Read(br, streamMode);
        isOn = br.ReadBoolean();
    }

    public override void Write(PooledBinaryWriter bw, StreamModeWrite streamMode)
    {
        base.Write(bw, streamMode);
        bw.Write(isOn);
    }

    public override void UpdateTick(World world)
    {
        base.UpdateTick(world);
        if (!isOn || IsUserAccessing()) return;
    }
}

using System;
using System.Collections.Generic;
using UnityEngine;

public class TEFeatureClaimAutoRepair : TEFeatureAbs
{
    private const float GameTicksPerSecond = 20f;
    private const float RepairSpeedScale = 60f;
    public float RepairSpeed = 2000f;
    private bool isOn;
    private BlockValue repairBlock = BlockValue.Air;
    private Vector3i repairPosition;
    private float repairDamage;
    private ulong? lastRepairTick;
    private float damagePerc;
    private bool hadDamagedBlock;
    private bool hadBlockOutside;
    private static readonly Color Orange = new Color(1f, 0.6f, 0f);
    private Transform boundsHelper;
    private bool boundsHelperReady;
    private Color lastColor = Color.clear;
    private readonly Dictionary<string, ItemValue> repairItemValues = new Dictionary<string, ItemValue>();

    public bool IsOn
    {
        get => isOn;
        set
        {
            if (isOn == value) return;
            isOn = value;
            ResetAcquiredBlock(notify: false);
            SetModified();
        }
    }

    public override void Init(TileEntityComposite parent, TileEntityFeatureData featureData)
    {
        base.Init(parent, featureData);
        featureData.Props.ParseFloat("ClaimAutoRepairSpeedFactor", ref RepairSpeed);
        repairPosition = ToWorldPos();
    }

    public override void CopyFromInternal(TileEntityComposite other)
    {
        if (other.TryGetSelfOrFeature<TEFeatureClaimAutoRepair>(out var feature))
        {
            isOn = feature.isOn;
            repairBlock = feature.repairBlock;
            repairPosition = feature.repairPosition;
            repairDamage = feature.repairDamage;
            lastRepairTick = feature.lastRepairTick;
            damagePerc = feature.damagePerc;
            hadDamagedBlock = feature.hadDamagedBlock;
            hadBlockOutside = feature.hadBlockOutside;
        }
    }

    public override void InitBlockActivationCommands(Action<BlockActivationCommand, TileEntityComposite.EBlockCommandOrder, TileEntityFeatureData> addCallback)
    {
        base.InitBlockActivationCommands(addCallback);
        addCallback(new BlockActivationCommand("turn_claimautorep_on", "electric_switch", false), TileEntityComposite.EBlockCommandOrder.Normal, FeatureData);
        addCallback(new BlockActivationCommand("turn_claimautorep_off", "electric_switch", false), TileEntityComposite.EBlockCommandOrder.Normal, FeatureData);
    }

    public override bool AllowBlockActivationCommand(ITileEntityFeature module, ReadOnlySpan<char> commandName, WorldBase world, Vector3i blockPos, BlockValue blockValue, EntityAlive entityFocusing)
    {
        if (!base.AllowBlockActivationCommand(module, commandName, world, blockPos, blockValue, entityFocusing)) return false;
        if (!Equals(module)) return true;
        if (!Parent.LocalPlayerIsOwner) return false;
        if (CommandIs(commandName, "turn_claimautorep_on")) return !isOn;
        if (CommandIs(commandName, "turn_claimautorep_off")) return isOn;
        return false;
    }

    public override bool OnBlockActivated(ReadOnlySpan<char> commandName, WorldBase world, Vector3i blockPos, BlockValue blockValue, EntityPlayerLocal player)
    {
        base.OnBlockActivated(commandName, world, blockPos, blockValue, player);
        if (!Parent.LocalPlayerIsOwner) return false;
        bool requestedIsOn;
        if (CommandIs(commandName, "turn_claimautorep_on")) requestedIsOn = true;
        else if (CommandIs(commandName, "turn_claimautorep_off")) requestedIsOn = false;
        else return false;

        if (SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer)
            IsOn = requestedIsOn;
        else
            SingletonMonoBehaviour<ConnectionManager>.Instance.SendToServer(
                NetPackageManager.GetPackage<NetPackageClaimAutoRepairSwitch>()
                    .Setup(ToWorldPos(), blockValue.type, requestedIsOn));
        return true;
    }

    private TEFeatureStorage GetStorage() => Parent.GetFeature<TEFeatureStorage>();

    private ItemValue GetRepairItemValue(string itemName)
    {
        if (repairItemValues.TryGetValue(itemName, out ItemValue itemValue)) return itemValue;
        itemValue = ItemClass.GetItem(itemName);
        if (itemValue != null) repairItemValues[itemName] = itemValue;
        return itemValue;
    }

    private int GetItemCount(string itemName)
    {
        int count = 0;
        ItemValue itemValue = GetRepairItemValue(itemName);
        if (itemValue == null) return 0;
        TEFeatureStorage storage = GetStorage();
        if (storage == null) return 0;
        for (int i = 0; i < storage.ItemGrid.Length; i++)
        {
            ItemStack stack = storage.ItemGrid[i];
            if (!stack.IsEmpty() && stack.itemValue.type == itemValue.type) count += stack.count;
        }
        return count;
    }

    private void ReduceItemCount(string itemName, int count)
    {
        ItemValue itemValue = GetRepairItemValue(itemName);
        TEFeatureStorage storage = GetStorage();
        if (itemValue == null || storage == null) return;
        for (int i = 0; i < storage.ItemGrid.Length && count > 0; i++)
        {
            ItemStack stack = storage.ItemGrid[i];
            if (stack.IsEmpty() || stack.itemValue.type != itemValue.type) continue;
            int take = Math.Min(count, stack.count);
            stack.count -= take;
            count -= take;
            if (stack.count == 0) stack = ItemStack.Empty;
            storage.UpdateSlot(i, stack);
        }
    }

    private bool CanRepairBlock(Block block)
    {
        if (block?.RepairItems == null || block.RepairItems.Count == 0) return false;
        for (int i = 0; i < block.RepairItems.Count; i++)
        {
            Block.SItemNameCount repairItem = block.RepairItems[i];
            int needed = (int)Mathf.Ceil(damagePerc * repairItem.Count);
            int available = GetItemCount(repairItem.ItemName);
            if (available < needed) return false;
        }
        return true;
    }

    private void TakeRepairMaterials(Block block)
    {
        if (block?.RepairItems == null) return;
        for (int i = 0; i < block.RepairItems.Count; i++)
        {
            Block.SItemNameCount repairItem = block.RepairItems[i];
            int needed = (int)Mathf.Ceil(damagePerc * repairItem.Count);
            ReduceItemCount(repairItem.ItemName, needed);
        }
    }

    private bool IsRepairAllowed(World world, Vector3i position, PersistentPlayerData owner)
    {
        if (world.IsMyLandProtectedBlock(position, owner)) return true;
        foreach (var entry in world.GetGameManager().GetPersistentPlayerList().Players)
        {
            PersistentPlayerData ally = entry.Value;
            if (ally != owner && ally.IsAlly(owner) && world.IsMyLandProtectedBlock(position, ally))
                return true;
        }
        return false;
    }

    private Vector3i GetRandomPos(Vector3 pos, int size)
    {
        int x = 0, y = 0, z = 0;
        while (x == 0 && y == 0 && z == 0 && size != 0)
        {
            x = UnityEngine.Random.Range(-size, size + 1);
            y = UnityEngine.Random.Range(-size, size + 1);
            z = UnityEngine.Random.Range(-size, size + 1);
        }
        return new Vector3i(pos.x + x, pos.y + y, pos.z + z);
    }

    private void ResetAcquiredBlock(string playSound = "", bool notify = true)
    {
        lastRepairTick = null;
        if (repairBlock.type == BlockValue.Air.type)
        {
            bool statusChanged = hadDamagedBlock || hadBlockOutside;
            hadDamagedBlock = false;
            hadBlockOutside = false;
            ResetBoundHelper(Color.gray);
            if (notify && statusChanged) SetModified();
            return;
        }
        if (playSound != "" && SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer)
            GameManager.Instance.PlaySoundAtPositionServer(ToWorldPos().ToVector3(), playSound, AudioRolloffMode.Logarithmic, 100);
        repairBlock = BlockValue.Air;
        repairPosition = ToWorldPos();
        repairDamage = 0f;
        damagePerc = 0f;
        hadDamagedBlock = false;
        hadBlockOutside = false;
        ResetBoundHelper(Color.gray);
        if (notify) SetModified();
    }

    public override void UpdateTick(World world)
    {
        base.UpdateTick(world);
        TEFeatureStorage storage = GetStorage();
        if (!isOn || IsUserAccessing() || (storage != null && LockManager.Instance.IsLockedServer(storage)))
        {
            ResetAcquiredBlock("weapon_jam");
            return;
        }

        Vector3i worldPosI = ToWorldPos();
        Vector3 worldPos = worldPosI.ToVector3();

        if (repairBlock.type != BlockValue.Air.type)
        {
            BlockValue currentValue = world.GetBlock(repairPosition);
            if (currentValue.type != repairBlock.type || currentValue.damage != repairBlock.damage)
            {
                ResetAcquiredBlock(currentValue.type != repairBlock.type ? "weapon_jam" : "ItemNeedsRepair");
                return;
            }
            ulong currentTick = GameTimer.Instance.ticks;
            if (lastRepairTick.HasValue && currentTick >= lastRepairTick.Value)
                repairDamage += (currentTick - lastRepairTick.Value) * RepairSpeed / (GameTicksPerSecond * RepairSpeedScale);
            lastRepairTick = currentTick;
            float progress = repairBlock.damage > 0
                ? Mathf.Clamp01(repairDamage / repairBlock.damage)
                : 1f;
            EnableBoundHelper(progress);
            if (repairBlock.damage <= repairDamage)
            {
                var owner = world.GetGameManager().GetPersistentPlayerList().GetPlayerData(Parent.Owner);
                if (owner == null || !IsRepairAllowed(world, repairPosition, owner) || !CanRepairBlock(repairBlock.Block))
                {
                    ResetAcquiredBlock("weapon_jam");
                    return;
                }
                if (world.GetChunkFromWorldPos(repairPosition) is Chunk chunk)
                {
                    repairBlock = currentValue;
                    repairBlock.damage = 0;
                    world.SetBlock(repairPosition, repairBlock, false, false);
                    TakeRepairMaterials(repairBlock.Block);
                    world.SetBlockRPC((BlockValueRef)repairPosition, repairBlock, repairBlock.Block.Density);
                    var material = repairBlock.Block.blockMaterial.SurfaceCategory;
                    world.GetGameManager().PlaySoundAtPositionServer(repairPosition.ToVector3(), string.Format("ImpactSurface/metalhit{0}", material), AudioRolloffMode.Logarithmic, 100);
                    SetModified();
                }
                ResetAcquiredBlock();
            }
            else
            {
                world.GetGameManager().PlaySoundAtPositionServer(worldPos, "repair_block", AudioRolloffMode.Logarithmic, 100);
                SetModified();
            }
            return;
        }

        int claimSize = (GameStats.GetInt(EnumGameStats.LandClaimSize) - 1) / 2;
        var player = world.GetGameManager().GetPersistentPlayerList().GetPlayerData(Parent.Owner);
        if (player == null) return;
        bool previouslyHadDamagedBlock = hadDamagedBlock;
        bool previouslyHadBlockOutside = hadBlockOutside;
        hadDamagedBlock = false;
        hadBlockOutside = false;
        for (int i = 1; i <= claimSize + 5; i++)
        {
            Vector3i randomPos = GetRandomPos(worldPos, i);
            BlockValue blockValue = world.GetBlock(randomPos);
            damagePerc = blockValue.Block == null || blockValue.Block.MaxDamage == 0 ? 0f : (float)blockValue.damage / blockValue.Block.MaxDamage;
            if (blockValue.damage > 0 && CanRepairBlock(blockValue.Block))
            {
                if (!IsRepairAllowed(world, randomPos, player))
                {
                    if (Mathf.Abs(randomPos.x - worldPos.x) < claimSize / 2 && Mathf.Abs(randomPos.y - worldPos.y) < claimSize / 2 && Mathf.Abs(randomPos.z - worldPos.z) < claimSize / 2)
                        hadBlockOutside = true;
                    continue;
                }
                world.GetGameManager().PlaySoundAtPositionServer(worldPos, "timer_stop", AudioRolloffMode.Logarithmic, 100);
                repairPosition = randomPos;
                repairBlock = blockValue;
                repairDamage = 0f;
                lastRepairTick = GameTimer.Instance.ticks;
                EnableBoundHelper(0f);
                SetModified();
                return;
            }
            else if (blockValue.damage > 0 && blockValue.Block?.RepairItems?.Count > 0) hadDamagedBlock = true;
        }

        if (hadBlockOutside)
        {
            ResetBoundHelper(Color.red);
        }
        else if (hadDamagedBlock)
        {
            ResetBoundHelper(Orange);
        }
        else
        {
            ResetBoundHelper(Color.gray);
        }
        if (hadDamagedBlock != previouslyHadDamagedBlock || hadBlockOutside != previouslyHadBlockOutside)
            SetModified();
    }

    public override void Read(PooledBinaryReader br, StreamModeRead streamMode)
    {
        base.Read(br, streamMode);
        if (streamMode == StreamModeRead.Persistency)
        {
            isOn = br.ReadBoolean();
            repairPosition = new Vector3i(br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
            repairBlock = BlockValue.Read(br);
            repairDamage = br.ReadSingle();
            damagePerc = br.ReadSingle();
            hadDamagedBlock = br.ReadBoolean();
            hadBlockOutside = br.ReadBoolean();
            if (repairBlock.type != BlockValue.Air.type)
                EnableBoundHelper(repairBlock.damage <= 0 ? 0f : Mathf.Clamp01(repairDamage / repairBlock.damage));
            else
                ResetBoundHelper(hadBlockOutside ? Color.red : hadDamagedBlock ? Orange : Color.gray);
            return;
        }

        bool receivedIsOn = br.ReadBoolean();
        Vector3i receivedPosition = new Vector3i(br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
        if (streamMode == StreamModeRead.FromClient) return;
        isOn = receivedIsOn;
        repairPosition = receivedPosition;
        if (streamMode == StreamModeRead.FromServer)
        {
            hadDamagedBlock = br.ReadBoolean();
            hadBlockOutside = br.ReadBoolean();
            if (br.ReadBoolean())
            {
                repairBlock = BlockValue.Read(br);
                repairDamage = br.ReadSingle();
                EnableBoundHelper(repairBlock.damage <= 0
                    ? 0f
                    : Mathf.Clamp01(repairDamage / repairBlock.damage));
            }
            else
            {
                repairBlock = BlockValue.Air;
                damagePerc = 0f;
                ResetBoundHelper(hadBlockOutside ? Color.red : hadDamagedBlock ? Orange : Color.gray);
            }
        }
    }

    public override void Write(PooledBinaryWriter bw, StreamModeWrite streamMode)
    {
        base.Write(bw, streamMode);
        bw.Write(isOn);
        bw.Write(repairPosition.x);
        bw.Write(repairPosition.y);
        bw.Write(repairPosition.z);
        if (streamMode == StreamModeWrite.Persistency)
        {
            repairBlock.Write(bw);
            bw.Write(repairDamage);
            bw.Write(damagePerc);
            bw.Write(hadDamagedBlock);
            bw.Write(hadBlockOutside);
        }
        else if (streamMode == StreamModeWrite.ToClient)
        {
            bw.Write(hadDamagedBlock);
            bw.Write(hadBlockOutside);
            bw.Write(repairBlock.type != BlockValue.Air.type);
            if (repairBlock.type != BlockValue.Air.type)
            {
                repairBlock.Write(bw);
                bw.Write(repairDamage);
            }
        }
    }

    public override void OnAdded(Vector3i blockPos, BlockValue blockValue)
    {
        base.OnAdded(blockPos, blockValue);
        lastRepairTick = GameTimer.Instance.ticks;
        boundsHelperReady = true;
        RefreshBoundsHelper();
    }

    public override void OnLoad()
    {
        base.OnLoad();
        lastRepairTick = GameTimer.Instance.ticks;
        boundsHelperReady = true;
        RefreshBoundsHelper();
    }

    private void RefreshBoundsHelper()
    {
        if (repairBlock.type != BlockValue.Air.type)
            EnableBoundHelper(repairBlock.damage <= 0 ? 0f : Mathf.Clamp01(repairDamage / repairBlock.damage));
        else
            ResetBoundHelper(hadBlockOutside ? Color.red : hadDamagedBlock ? Orange : Color.gray);
    }

    public override void OnRemove(World world)
    {
        ReleaseBoundsHelper();
        base.OnRemove(world);
    }

    public override void OnUnload(World world)
    {
        lastRepairTick = null;
        ReleaseBoundsHelper();
        base.OnUnload(world);
    }

    private void ReleaseBoundsHelper()
    {
        boundsHelperReady = false;
        if (boundsHelper != null)
            LandClaimBoundsHelper.RemoveBoundsHelper(ToWorldPos().ToVector3());
        boundsHelper = null;
    }

    private bool EnsureBoundsHelper()
    {
        if (!boundsHelperReady || GameManager.IsDedicatedServer) return false;
        if (boundsHelper != null) return true;
        boundsHelper = LandClaimBoundsHelper.GetBoundsHelper(ToWorldPos().ToVector3());
        if (boundsHelper == null) return false;
        boundsHelper.localScale = Vector3.one * 1.035f;
        lastColor = Color.clear;
        return true;
    }

    private void EnableBoundHelper(float progress)
    {
        if (!EnsureBoundsHelper()) return;
        boundsHelper.localPosition = repairPosition.ToVector3() - Origin.position + new Vector3(0.5f, 0.5f, 0.5f);
        boundsHelper.gameObject.SetActive(isOn);
        Color color = Color.Lerp(Color.yellow, Color.green, progress);
        if (lastColor == color) return;
        foreach (Renderer renderer in boundsHelper.GetComponentsInChildren<Renderer>())
            renderer.material.SetColor("_Color", color * 0.5f);
        lastColor = color;
    }

    private void ResetBoundHelper(Color color)
    {
        if (!EnsureBoundsHelper()) return;
        boundsHelper.localPosition = ToWorldPos().ToVector3() - Origin.position + new Vector3(0.5f, 0.5f, 0.5f);
        boundsHelper.gameObject.SetActive(isOn);
        if (lastColor == color) return;
        foreach (Renderer renderer in boundsHelper.GetComponentsInChildren<Renderer>()) renderer.material.SetColor("_Color", color * 0.5f);
        lastColor = color;
    }
}

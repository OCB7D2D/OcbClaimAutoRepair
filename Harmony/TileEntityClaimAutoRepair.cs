using System;
using System.Collections.Generic;
using UnityEngine;

public class TEFeatureClaimAutoRepair : TEFeatureAbs
{
    private const float DefaultRepairSpeed = 2000f;
    private const float MaxRepairSpeed = 20000f;
    private const float GameTicksPerSecond = 20f;
    private const float RepairSpeedScale = 60f;
    private const ulong RepairProgressUpdateIntervalTicks = 80;
    private const ulong SwitchStateSyncIntervalTicks = 80;
    private const int BoundProgressSteps = 20;
    private static readonly int BaseColorProperty = Shader.PropertyToID("_BaseColor");
    private static readonly int BoundaryColorProperty = Shader.PropertyToID("_BoundaryColor");
    public float RepairSpeed = DefaultRepairSpeed;
    private bool isOn;
    private BlockValue repairBlock = BlockValue.Air;
    private Vector3i repairPosition;
    private float repairDamage;
    private ulong? lastRepairTick;
    private ulong lastProgressUpdateTick;
    private ulong lastSwitchStateSyncTick;
    private bool hasLastSwitchStateSyncTick;
    private float damagePerc;
    private bool hadDamagedBlock;
    private bool hadBlockOutside;
    private static readonly Color Orange = new Color(1f, 0.6f, 0f);
    private Transform boundsHelper;
    private Renderer[] boundsRenderers;
    private MaterialPropertyBlock boundsPropertyBlock;
    private bool boundsHelperReady;
    private Color lastColor = Color.clear;
    private readonly Dictionary<string, ItemValue> repairItemValues = new Dictionary<string, ItemValue>();
    private readonly Dictionary<int, int> repairItemCounts = new Dictionary<int, int>();
    private readonly Dictionary<int, int> repairItemRequirements = new Dictionary<int, int>();
    private readonly List<Vector3i> repairClaimPositions = new List<Vector3i>();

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

    public void SynchronizeSwitchState()
    {
        ulong currentTick = GameTimer.Instance.ticks;
        if (hasLastSwitchStateSyncTick && currentTick >= lastSwitchStateSyncTick &&
            currentTick - lastSwitchStateSyncTick < SwitchStateSyncIntervalTicks) return;
        MarkSwitchStateSync(currentTick);
        SetModified();
    }

    private void MarkSwitchStateSync(ulong currentTick)
    {
        lastSwitchStateSyncTick = currentTick;
        hasLastSwitchStateSyncTick = true;
    }

    public override void Init(TileEntityComposite parent, TileEntityFeatureData featureData)
    {
        base.Init(parent, featureData);
        featureData.Props.ParseFloat("ClaimAutoRepairSpeedFactor", ref RepairSpeed);
        if (float.IsNaN(RepairSpeed) || float.IsInfinity(RepairSpeed) ||
            RepairSpeed <= 0f || RepairSpeed > MaxRepairSpeed)
        {
            Log.Warning("[OcbClaimAutoRepair] Invalid ClaimAutoRepairSpeedFactor '{0}'; expected a finite value greater than 0 and no more than {1}. Using default {2}.",
                RepairSpeed, MaxRepairSpeed, DefaultRepairSpeed);
            RepairSpeed = DefaultRepairSpeed;
        }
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
            lastProgressUpdateTick = feature.lastProgressUpdateTick;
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
        repairItemValues[itemName] = itemValue;
        if (itemValue == null)
            Log.Warning("[OcbClaimAutoRepair] Unknown repair item '{0}' in repair configuration.", itemName);
        return itemValue;
    }

    private void RefreshRepairItemCounts()
    {
        repairItemCounts.Clear();
        TEFeatureStorage storage = GetStorage();
        if (storage == null) return;
        for (int i = 0; i < storage.ItemGrid.Length; i++)
        {
            ItemStack stack = storage.ItemGrid[i];
            if (stack.IsEmpty()) continue;
            int itemType = stack.itemValue.type;
            repairItemCounts.TryGetValue(itemType, out int count);
            repairItemCounts[itemType] = count + stack.count;
        }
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
        repairItemRequirements.Clear();
        for (int i = 0; i < block.RepairItems.Count; i++)
        {
            Block.SItemNameCount repairItem = block.RepairItems[i];
            int needed = (int)Mathf.Ceil(damagePerc * repairItem.Count);
            if (needed <= 0) continue;
            ItemValue itemValue = GetRepairItemValue(repairItem.ItemName);
            if (itemValue == null) return false;
            repairItemRequirements.TryGetValue(itemValue.type, out int required);
            repairItemRequirements[itemValue.type] = required + needed;
        }
        foreach (KeyValuePair<int, int> requirement in repairItemRequirements)
        {
            if (!repairItemCounts.TryGetValue(requirement.Key, out int available) ||
                available < requirement.Value) return false;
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

    private static bool IsRepairAllowed(World world, Vector3i position,
        PersistentPlayerData owner)
    {
        EnumLandClaimOwner claimOwner = world.GetLandClaimOwner(position, owner);
        return claimOwner == EnumLandClaimOwner.Self || claimOwner == EnumLandClaimOwner.Ally;
    }

    private void RefreshRepairClaims(World world, PersistentPlayerData owner,
        Vector3i center, int claimSize, int candidateRadius, bool landClaimsRequired)
    {
        repairClaimPositions.Clear();
        if (!landClaimsRequired) return;

        PersistentPlayerList playerList = world.GetGameManager().GetPersistentPlayerList();
        int maxClaimDistance = claimSize + candidateRadius;
        AddRepairClaims(world, playerList, owner, center, maxClaimDistance);
        foreach (var entry in playerList.Players)
        {
            PersistentPlayerData ally = entry.Value;
            if (ally != owner && ally.IsAlly(owner))
                AddRepairClaims(world, playerList, ally, center, maxClaimDistance);
        }
    }

    private void AddRepairClaims(World world, PersistentPlayerList playerList,
        PersistentPlayerData player, Vector3i center, int maxClaimDistance)
    {
        if (!world.IsLandProtectionValidForPlayer(player) || player.LPBlocks == null) return;
        foreach (Vector3i claimPosition in player.LPBlocks)
        {
            if (Math.Abs(claimPosition.x - center.x) > maxClaimDistance ||
                Math.Abs(claimPosition.z - center.z) > maxClaimDistance) continue;
            if (!(world.GetChunkFromWorldPos(claimPosition) is Chunk)) continue;
            if (playerList.GetLandProtectionBlockOwner(claimPosition) == player)
                repairClaimPositions.Add(claimPosition);
        }
    }

    private bool IsRepairAllowedByCachedClaims(World world, Vector3i position,
        int claimSize, bool landClaimsRequired)
    {
        if (!landClaimsRequired) return true;
        if (world.IsWithinTraderArea(position)) return false;
        foreach (Vector3i claimPosition in repairClaimPositions)
        {
            if (Math.Abs(claimPosition.x - position.x) <= claimSize &&
                Math.Abs(claimPosition.z - position.z) <= claimSize) return true;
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
        lastProgressUpdateTick = 0;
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

    private void NotifyRepairProgress(World world, Vector3 position, ulong currentTick)
    {
        if (currentTick < lastProgressUpdateTick)
            lastProgressUpdateTick = currentTick;
        if (currentTick - lastProgressUpdateTick < RepairProgressUpdateIntervalTicks) return;
        lastProgressUpdateTick = currentTick;
        world.GetGameManager().PlaySoundAtPositionServer(position, "repair_block", AudioRolloffMode.Logarithmic, 100);
        SetModified();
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
            bool targetChunkLoaded = world.GetChunkFromWorldPos(repairPosition) is Chunk;
            BlockValue currentValue = BlockValue.Air;
            if (targetChunkLoaded)
            {
                currentValue = world.GetBlock(repairPosition);
                if (currentValue.type != repairBlock.type || currentValue.damage != repairBlock.damage)
                {
                    ResetAcquiredBlock(currentValue.type != repairBlock.type ? "weapon_jam" : "ItemNeedsRepair");
                    return;
                }
            }
            ulong currentTick = GameTimer.Instance.ticks;
            float previousRepairDamage = repairDamage;
            if (lastRepairTick.HasValue && currentTick >= lastRepairTick.Value && repairDamage < repairBlock.damage)
                repairDamage = Mathf.Min(repairBlock.damage, repairDamage +
                    (currentTick - lastRepairTick.Value) * RepairSpeed / (GameTicksPerSecond * RepairSpeedScale));
            lastRepairTick = currentTick;
            float progress = repairBlock.damage > 0
                ? Mathf.Clamp01(repairDamage / repairBlock.damage)
                : 1f;
            EnableBoundHelper(progress);
            if (repairBlock.damage <= repairDamage)
            {
                if (!targetChunkLoaded || !(world.GetChunkFromWorldPos(repairPosition) is Chunk))
                {
                    if (repairDamage > previousRepairDamage)
                    {
                        lastProgressUpdateTick = currentTick;
                        SetModified();
                    }
                    return;
                }
                var owner = world.GetGameManager().GetPersistentPlayerList().GetPlayerData(Parent.Owner);
                if (owner == null || !IsRepairAllowed(world, repairPosition, owner))
                {
                    ResetAcquiredBlock("weapon_jam");
                    return;
                }
                RefreshRepairItemCounts();
                if (!CanRepairBlock(repairBlock.Block))
                {
                    ResetAcquiredBlock("weapon_jam");
                    return;
                }
                repairBlock = currentValue;
                repairBlock.damage = 0;
                world.SetBlock(repairPosition, repairBlock, false, false);
                TakeRepairMaterials(repairBlock.Block);
                world.SetBlockRPC((BlockValueRef)repairPosition, repairBlock, repairBlock.Block.Density);
                var material = repairBlock.Block.blockMaterial.SurfaceCategory;
                world.GetGameManager().PlaySoundAtPositionServer(repairPosition.ToVector3(), string.Format("ImpactSurface/metalhit{0}", material), AudioRolloffMode.Logarithmic, 100);
                ResetAcquiredBlock();
            }
            else
            {
                NotifyRepairProgress(world, worldPos, currentTick);
            }
            return;
        }

        int claimSize = (GameStats.GetInt(EnumGameStats.LandClaimSize) - 1) / 2;
        var player = world.GetGameManager().GetPersistentPlayerList().GetPlayerData(Parent.Owner);
        if (player == null) return;
        bool previouslyHadDamagedBlock = hadDamagedBlock;
        bool previouslyHadBlockOutside = hadBlockOutside;
        bool inventoryCountsRefreshed = false;
        bool repairClaimsLoaded = false;
        bool landClaimsRequired = GameStats.GetInt(EnumGameStats.GameModeId) == 1;
        hadDamagedBlock = false;
        hadBlockOutside = false;
        for (int i = 1; i <= claimSize + 5; i++)
        {
            Vector3i randomPos = GetRandomPos(worldPos, i);
            BlockValue blockValue = world.GetBlock(randomPos);
            damagePerc = blockValue.Block == null || blockValue.Block.MaxDamage == 0 ? 0f : (float)blockValue.damage / blockValue.Block.MaxDamage;
            if (blockValue.damage > 0 && blockValue.Block?.RepairItems?.Count > 0)
            {
                if (!inventoryCountsRefreshed)
                {
                    RefreshRepairItemCounts();
                    inventoryCountsRefreshed = true;
                }
                if (CanRepairBlock(blockValue.Block))
                {
                    if (!repairClaimsLoaded)
                    {
                        RefreshRepairClaims(world, player, worldPosI, claimSize,
                            claimSize + 5, landClaimsRequired);
                        repairClaimsLoaded = true;
                    }
                    if (!IsRepairAllowedByCachedClaims(world, randomPos, claimSize,
                        landClaimsRequired))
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
                    lastProgressUpdateTick = lastRepairTick.Value;
                    EnableBoundHelper(0f);
                    SetModified();
                    return;
                }
                hadDamagedBlock = true;
            }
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
        lastProgressUpdateTick = lastRepairTick.Value;
        boundsHelperReady = true;
        RefreshBoundsHelper();
    }

    public override void OnLoad()
    {
        base.OnLoad();
        lastRepairTick = GameTimer.Instance.ticks;
        lastProgressUpdateTick = lastRepairTick.Value;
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
        lastProgressUpdateTick = 0;
        ReleaseBoundsHelper();
        base.OnUnload(world);
    }

    private void ReleaseBoundsHelper()
    {
        boundsHelperReady = false;
        if (boundsHelper != null)
            LandClaimBoundsHelper.RemoveBoundsHelper(ToWorldPos().ToVector3());
        boundsHelper = null;
        boundsRenderers = null;
        boundsPropertyBlock = null;
    }

    private bool EnsureBoundsHelper()
    {
        if (!boundsHelperReady || GameManager.IsDedicatedServer) return false;
        if (boundsHelper != null) return true;
        boundsHelper = LandClaimBoundsHelper.GetBoundsHelper(ToWorldPos().ToVector3());
        if (boundsHelper == null) return false;
        boundsHelper.localScale = Vector3.one * 1.035f;
        boundsRenderers = boundsHelper.GetComponentsInChildren<Renderer>();
        boundsPropertyBlock = new MaterialPropertyBlock();
        lastColor = Color.clear;
        return true;
    }

    private void UpdateBoundHelper(Vector3 position, Color color)
    {
        if (!EnsureBoundsHelper()) return;
        if (boundsHelper.localPosition != position) boundsHelper.localPosition = position;
        if (boundsHelper.gameObject.activeSelf != isOn)
            boundsHelper.gameObject.SetActive(isOn);
        SetBoundsColor(color);
    }

    private void EnableBoundHelper(float progress)
    {
        progress = Mathf.Floor(progress * BoundProgressSteps) / BoundProgressSteps;
        UpdateBoundHelper(repairPosition.ToVector3() - Origin.position + new Vector3(0.5f, 0.5f, 0.5f),
            Color.Lerp(Color.yellow, Color.green, progress));
    }

    private void ResetBoundHelper(Color color)
    {
        UpdateBoundHelper(ToWorldPos().ToVector3() - Origin.position + new Vector3(0.5f, 0.5f, 0.5f), color);
    }

    private void SetBoundsColor(Color color)
    {
        if (lastColor == color) return;
        foreach (Renderer renderer in boundsRenderers)
        {
            if (renderer == null) continue;
            renderer.GetPropertyBlock(boundsPropertyBlock);
            boundsPropertyBlock.SetColor(BaseColorProperty, color);
            boundsPropertyBlock.SetColor(BoundaryColorProperty, color);
            renderer.SetPropertyBlock(boundsPropertyBlock);
        }
        lastColor = color;
    }
}

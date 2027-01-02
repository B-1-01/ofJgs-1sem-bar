using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

[Serializable]
public struct CocktailPourOverride
{
    public IngredientType Ingredient;
    public bool ContinuousPour;
    [Min(0.01f)] public float Amount;
}

public class CocktailPrepStation : Station, IPlacementTarget
{
    private const float Epsilon = 0.0001f;

    [Header("Cocktail Station Setup")]
    [SerializeField] private bool requireEmptyHands = false;
    [SerializeField] private LayerMask ingredientLayer = ~0;

    [Header("Ingredient Racks & Slots")]
    [SerializeField] private List<CocktailIngredientRack> ingredientRacks = new();
    [SerializeField] private List<StationIngredientSlot> ingredientSlots = new();

    [Header("Rack Pour Defaults")]
    [Min(0.01f)]
    [SerializeField] private float defaultPourRateMlPerSecond = 5f;
    [Min(0.01f)]
    [SerializeField] private float defaultUnitsPerClick = 1f;
    [SerializeField] private List<CocktailPourOverride> pourOverrides = new();

    [Header("Mixing Settings")]
    [SerializeField] private float mixDurationSeconds = 1.5f;

    private readonly NetworkVariable<NetworkObjectReference> currentGlassRef = new(
        default,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly List<CocktailIngredientSource> ingredientSources = new();
    private readonly List<PickupItem> serverLockedItems = new();

    private DrinkContainer currentGlass;
    private CocktailIngredientSource hoveredSource;
    private IngredientContainer hoveredRackContainer;
    private float mixProgress;

    private float pourTimer = 1f;

    public Transform GlassRestPoint => glassRestPoint;
    public bool HasGlass => currentGlass != null;
    public float MixProgress => mixProgress;
    public bool IsMixed => currentGlass != null && currentGlass.IsMixed;
    public DrinkContainer CurrentGlass => currentGlass;
    public IReadOnlyList<CocktailIngredientRack> IngredientRacks => ingredientRacks;
    public IReadOnlyList<StationIngredientSlot> IngredientSlots => ingredientSlots;
    public IReadOnlyList<CocktailIngredientSource> IngredientSources => ingredientSources;

    // Lifecycle

    protected override void Awake()
    {
        base.Awake();

        if (ingredientRacks.Count == 0)
            GetComponentsInChildren(true, ingredientRacks);

        if (ingredientSlots.Count == 0)
            GetComponentsInChildren(true, ingredientSlots);

        CacheIngredientSources();
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        CacheIngredientSources();

        for (int i = 0; i < ingredientSlots.Count; i++)
        {
            if (ingredientSlots[i] != null)
                ingredientSlots[i].InstalledContainerChanged += HandleIngredientSlotChanged;
        }
    }

    public override void OnNetworkDespawn()
    {
        for (int i = 0; i < ingredientSlots.Count; i++)
        {
            if (ingredientSlots[i] != null)
                ingredientSlots[i].InstalledContainerChanged -= HandleIngredientSlotChanged;
        }

        base.OnNetworkDespawn();
    }

    private void CacheIngredientSources()
    {
        ingredientSources.Clear();
        GetComponentsInChildren(true, ingredientSources);

        for (int i = 0; i < ingredientSources.Count; i++)
        {
            CocktailIngredientSource source = ingredientSources[i];
            if (source == null)
                continue;

            source.ResolveSlot();

            if (source.IngredientSlot == null && source.Ingredient != IngredientType.None)
                source.ResolveSlot(GetSlotForIngredient(source.Ingredient));
        }
    }

    // Restock Queries (supports both unified CocktailIngredientRack and individual StationIngredientSlots)

    public StationIngredientSlot GetSlotForIngredient(IngredientType ingredient)
    {
        for (int i = 0; i < ingredientSlots.Count; i++)
        {
            StationIngredientSlot slot = ingredientSlots[i];
            if (slot != null && slot.RequiredIngredient == ingredient)
                return slot;
        }

        return null;
    }

    public CocktailIngredientSource GetSourceForSlot(StationIngredientSlot slot)
    {
        if (slot == null)
            return null;

        for (int i = 0; i < ingredientSources.Count; i++)
        {
            CocktailIngredientSource source = ingredientSources[i];
            if (source != null && source.IngredientSlot == slot)
                return source;
        }

        return null;
    }

    public IngredientContainer GetInstalledContainer(IngredientType ingredient)
    {
        for (int i = 0; i < ingredientRacks.Count; i++)
        {
            if (ingredientRacks[i] == null)
                continue;

            IngredientContainer container = ingredientRacks[i].GetContainerForIngredient(ingredient);
            if (container != null)
                return container;
        }

        StationIngredientSlot slot = GetSlotForIngredient(ingredient);
        return slot != null ? slot.InstalledContainer : null;
    }

    public bool HasInstalledIngredient(IngredientType ingredient)
    {
        return GetInstalledContainer(ingredient) != null;
    }

    public bool HasAvailableIngredient(IngredientType ingredient)
    {
        IngredientContainer container = GetInstalledContainer(ingredient);
        return container != null && !container.IsEmpty;
    }

    public bool NeedsReplacement(IngredientType ingredient)
    {
        IngredientContainer container = GetInstalledContainer(ingredient);
        return container != null && container.IsEmpty;
    }

    private bool IsContainerInStationRacks(IngredientContainer container)
    {
        if (container == null || !container.IsSpawned)
            return false;

        for (int i = 0; i < ingredientRacks.Count; i++)
        {
            if (ingredientRacks[i] != null && ingredientRacks[i].Contains(container))
                return true;
        }

        return false;
    }

    private void HandleIngredientSlotChanged(StationIngredientSlot slot, IngredientContainer container)
    {
        if (hoveredSource != null && hoveredSource.IngredientSlot == slot)
        {
            hoveredSource.SetHighlighted(container != null && hoveredSource.CanPourNow());
        }

        if (container != null)
        {
            Debug.Log(
                $"[CocktailPrepStation] Recognized installed '{container.ObjectName}' in '{slot.RequiredIngredient}' slot " +
                $"({container.RemainingAmount:0.##}/{container.MaxAmount:0.##})",
                this);
        }
        else
        {
            Debug.Log($"[CocktailPrepStation] '{slot.RequiredIngredient}' container removed. Slot ready for replacement.", this);
        }
    }

    // Glass Placement (IPlacementTarget)

    public bool CanAcceptHeldItem(PickupItem item) => CanAcceptGlass(item);

    public bool TryGetPreview(PickupItem item, out GameObject previewSource, out Vector3 worldPos, out Quaternion worldRot)
    {
        previewSource = item != null ? item.gameObject : null;
        return TryGetGlassPlacementPose(item, out worldPos, out worldRot);
    }

    public void RequestPlaceHeldItem(FPSPlayerController player) => RequestPlaceGlass(player);

    public bool CanAcceptGlass(PickupItem item)
    {
        if (!IsSpawned || IsInUse || glassRestPoint == null)
            return false;

        if (item is not DrinkContainer container ||
            container.GlassType == GlassType.Bowl ||
            !container.IsSpawned ||
            !container.CanPrepare)
        {
            return false;
        }

        return FindGlassOnRestPoint() == null;
    }

    public bool TryGetGlassPlacementPose(PickupItem item, out Vector3 worldPos, out Quaternion worldRot)
    {
        worldPos = Vector3.zero;
        worldRot = Quaternion.identity;

        if (!CanAcceptGlass(item))
            return false;

        float bottomOffset = PlacementUtility.GetBottomOffset(item);
        worldPos = glassRestPoint.position + glassRestPoint.up * bottomOffset;
        worldRot = glassRestPoint.rotation;
        return true;
    }

    public void RequestPlaceGlass(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.HasHeldItem)
            return;

        if (!CanAcceptGlass(player.CurrentlyHeldItem))
            return;

        RequestPlaceGlassRpc(player.NetworkObjectId, player.CurrentlyHeldItem.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestPlaceGlassRpc(ulong playerNetworkObjectId, ulong glassNetworkObjectId, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerNetworkObjectId, out NetworkObject playerNetObj))
            return;

        FPSPlayerController player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || player.OwnerClientId != senderId)
            return;

        float maxRange = player.InteractRange;
        float sqrDist = (player.transform.position - transform.position).sqrMagnitude;
        if (sqrDist > (maxRange * maxRange) + 2f)
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(glassNetworkObjectId, out NetworkObject glassNetObj))
            return;

        DrinkContainer glass = glassNetObj.GetComponent<DrinkContainer>();
        if (glass == null || !glass.IsHeldBy(senderId))
            return;

        if (!TryGetGlassPlacementPose(glass, out Vector3 placePos, out Quaternion placeRot))
            return;

        glass.ServerPlaceAt(placePos, placeRot, makeKinematic: false);
    }

    // Station Entry & Minigame

    protected override bool MeetsStationRequirements(FPSPlayerController player)
    {
        if (requireEmptyHands && player.HasHeldItem)
            return false;

        CheckForGlassOnRestPoint();

        return HasGlass && currentGlass.CanPrepare;
    }

    private DrinkContainer FindGlassOnRestPoint()
    {
        if (glassRestPoint == null)
            return null;

        Collider[] hits = Physics.OverlapSphere(glassRestPoint.position, detectionRadius);
        for (int i = 0; i < hits.Length; i++)
        {
            DrinkContainer glass = hits[i].GetComponentInParent<DrinkContainer>();
            if (glass != null &&
                glass.GlassType != GlassType.Bowl &&
                glass.IsSpawned &&
                !glass.IsHeld &&
                !glass.IsBeingConsumed)
            {
                return glass;
            }
        }

        return null;
    }

    private void CheckForGlassOnRestPoint()
    {
        DrinkContainer glass = FindGlassOnRestPoint();
        currentGlass = glass;

        if (IsServer)
        {
            currentGlassRef.Value = glass != null
                ? new NetworkObjectReference(glass.NetworkObject)
                : default;
        }
    }

    protected override void OnServerStationEntered(ulong userClientId)
    {
        base.OnServerStationEntered(userClientId);

        UnlockServerStationItems();

        LockServerStationItem(currentGlass);

        for (int i = 0; i < ingredientRacks.Count; i++)
        {
            CocktailIngredientRack rack = ingredientRacks[i];
            if (rack == null)
                continue;

            for (int slot = 0; slot < rack.MaxSlots; slot++)
                LockServerStationItem(rack.GetContainerAtSlot(slot));
        }

        for (int i = 0; i < ingredientSlots.Count; i++)
        {
            if (ingredientSlots[i] != null)
                LockServerStationItem(ingredientSlots[i].InstalledContainer);
        }
    }

    protected override void OnServerStationExited(ulong previousUserClientId)
    {
        UnlockServerStationItems();
        base.OnServerStationExited(previousUserClientId);
    }

    private void LockServerStationItem(PickupItem item)
    {
        if (item == null || !item.IsSpawned || serverLockedItems.Contains(item))
            return;

        item.ServerSetStationLocked(true);
        serverLockedItems.Add(item);
    }

    private void UnlockServerStationItems()
    {
        for (int i = 0; i < serverLockedItems.Count; i++)
        {
            if (serverLockedItems[i] != null && serverLockedItems[i].IsSpawned)
                serverLockedItems[i].ServerSetStationLocked(false);
        }

        serverLockedItems.Clear();
    }

    protected override void OnMinigameStarted()
    {
        base.OnMinigameStarted();

        GameInputManager.Instance.EnableCocktailInputs();

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
            currentGlass = netObj.GetComponent<DrinkContainer>();

        mixProgress = currentGlass != null && currentGlass.IsMixed ? 1f : 0f;
        if (currentGlass != null)
            currentGlass.SetLocalMixPreview(mixProgress);

        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    protected override void OnMinigameExited()
    {
        base.OnMinigameExited();

        ClearHoveredSelection();

        if (currentGlass != null)
            currentGlass.SetLocalMixPreview(currentGlass.IsMixed ? 1f : 0f);

        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
    }

    protected override void Update()
    {
        base.Update();

        if (!isUsingStationLocally)
            return;

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
        {
            currentGlass = netObj.GetComponent<DrinkContainer>();
        }

        if (currentGlass == null)
        {
            SetDirtyGlassFeedback(false);
            ClearHoveredSelection();
            return;
        }

        SetDirtyGlassFeedback(currentGlass.IsDirty);

        if (!currentGlass.CanPrepare || currentGlass.IsHeld)
        {
            ClearHoveredSelection();
            return;
        }

        // Discard the drink before processing other preparation inputs.
        if (GameInputManager.Instance != null && GameInputManager.Instance.Actions.Station.EmptyGlass.WasPressedThisFrame())
        {
            mixProgress = 0f;
            currentGlass.SetLocalMixPreview(0f);

            RequestEmptyGlassRpc();
            return;
        }

        HandleIngredientSelectionAndPouring();
        HandleMixing();
    }

    private void HandleIngredientSelectionAndPouring()
    {
        if (stationCamera == null || GameInputManager.Instance == null)
            return;

        Ray ray = stationCamera.ScreenPointToRay(GameInputManager.Instance.Actions.Cocktail.PointerPosition.ReadValue<Vector2>());
        IngredientContainer foundRackContainer = null;
        CocktailIngredientSource foundSource = null;
        float closestDist = float.MaxValue;

        RaycastHit[] hits = Physics.RaycastAll(ray, 5f, ingredientLayer, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < hits.Length; i++)
        {
            if (hits[i].distance >= closestDist)
                continue;

            IngredientContainer rackContainer = ResolveRackContainer(hits[i].collider);
            if (rackContainer != null)
            {
                closestDist = hits[i].distance;
                foundRackContainer = rackContainer;
                foundSource = null;
                continue;
            }

            CocktailIngredientSource source = ResolveIngredientSource(hits[i].collider);
            if (source != null)
            {
                closestDist = hits[i].distance;
                foundSource = source;
                foundRackContainer = null;
            }
        }

        if (foundRackContainer != null)
        {
            UpdateRackContainerHoverAndPour(foundRackContainer);
            return;
        }

        UpdateSourceHoverAndPour(foundSource);
    }

    private void UpdateRackContainerHoverAndPour(IngredientContainer container)
    {
        if (hoveredSource != null)
        {
            hoveredSource.SetHighlighted(false);
            hoveredSource = null;
        }

        bool canPour = CanPourFromRackContainer(container);

        if (hoveredRackContainer != container)
        {
            pourTimer = 1f;
            if (hoveredRackContainer != null)
                hoveredRackContainer.OnFocusExit();

            hoveredRackContainer = container;
            if (canPour)
                hoveredRackContainer.OnFocusEnter();
        }
        else if (!canPour && hoveredRackContainer != null)
        {
            hoveredRackContainer.OnFocusExit();
        }

        if (!canPour)
        {
            if (GameInputManager.Instance.Actions.Cocktail.AddIngredient.WasPressedThisFrame())
            {
                Debug.Log($"[CocktailPrepStation] Cannot add ingredient: '{container.ObjectName}' is empty.", this);
            }
            return;
        }

        GetPourConfigForContainer(container, out bool continuousPour, out _);

        if (continuousPour)
        {
            if (GameInputManager.Instance.Actions.Cocktail.AddIngredient.IsPressed())
            {
                pourTimer += Time.deltaTime;
                if (pourTimer >= 1f)
                {
                    pourTimer -= 1f;
                    mixProgress = 0f;
                    currentGlass.SetLocalMixPreview(0f);
                    RequestAddFromRackRpc(container.NetworkObjectId, container.IngredientType);
                }
            }
            else
            {
                pourTimer = 1f;
            }
        }
        else
        {
            if (GameInputManager.Instance.Actions.Cocktail.AddIngredient.WasPressedThisFrame())
            {
                mixProgress = 0f;
                currentGlass.SetLocalMixPreview(0f);
                RequestAddFromRackRpc(container.NetworkObjectId, container.IngredientType);
            }
        }
    }

    private void UpdateSourceHoverAndPour(CocktailIngredientSource foundSource)
    {
        if (hoveredRackContainer != null)
        {
            hoveredRackContainer.OnFocusExit();
            hoveredRackContainer = null;
        }

        if (hoveredSource != foundSource)
        {
            pourTimer = 1f;
            if (hoveredSource != null)
                hoveredSource.SetHighlighted(false);

            hoveredSource = foundSource;
            if (hoveredSource != null && hoveredSource.CanPourNow())
                hoveredSource.SetHighlighted(true);
        }
        else if (hoveredSource != null && !hoveredSource.CanPourNow())
        {
            hoveredSource.SetHighlighted(false);
        }

        if (hoveredSource == null || hoveredSource.Ingredient == IngredientType.None)
            return;

        int sourceIndex = ingredientSources.IndexOf(hoveredSource);
        if (sourceIndex < 0)
            return;

        if (!hoveredSource.CanPourNow())
        {
            if (GameInputManager.Instance.Actions.Cocktail.AddIngredient.WasPressedThisFrame())
            {
                string reason = hoveredSource.HasInstalledContainer
                    ? $"'{hoveredSource.Ingredient}' container is empty."
                    : $"No '{hoveredSource.Ingredient}' container installed.";
                Debug.Log($"[CocktailPrepStation] Cannot add ingredient: {reason}", this);
            }
            return;
        }

        if (hoveredSource.ContinuousPour)
        {
            if (GameInputManager.Instance.Actions.Cocktail.AddIngredient.IsPressed())
            {
                pourTimer += Time.deltaTime;
                if (pourTimer >= 1f)
                {
                    pourTimer -= 1f;
                    mixProgress = 0f;
                    currentGlass.SetLocalMixPreview(0f);
                    RequestAddIngredientRpc(sourceIndex, hoveredSource.Ingredient);
                }
            }
            else
            {
                pourTimer = 1f;
            }
        }
        else
        {
            if (GameInputManager.Instance.Actions.Cocktail.AddIngredient.WasPressedThisFrame())
            {
                mixProgress = 0f;
                currentGlass.SetLocalMixPreview(0f);
                RequestAddIngredientRpc(sourceIndex, hoveredSource.Ingredient);
            }
        }
    }

    private IngredientContainer ResolveRackContainer(Collider hitCollider)
    {
        if (hitCollider == null || ingredientRacks.Count == 0)
            return null;

        IngredientContainer container = hitCollider.GetComponentInParent<IngredientContainer>();
        if (container != null && IsContainerInStationRacks(container))
            return container;

        return null;
    }

    private CocktailIngredientSource ResolveIngredientSource(Collider hitCollider)
    {
        if (hitCollider == null)
            return null;

        CocktailIngredientSource direct = hitCollider.GetComponentInParent<CocktailIngredientSource>();
        if (direct != null && ingredientSources.Contains(direct))
            return direct;

        PickupItem hitItem = hitCollider.GetComponentInParent<PickupItem>();
        if (hitItem != null && hitItem.IsSpawned)
        {
            StationIngredientSlot slot = StationIngredientSlot.FindSlotContaining(hitItem);
            if (slot != null && ingredientSlots.Contains(slot))
                return GetSourceForSlot(slot);
        }

        return null;
    }

    private bool CanPourFromRackContainer(IngredientContainer container)
    {
        if (container == null || !container.IsSpawned || container.IsEmpty || container.IngredientType == IngredientType.None)
            return false;

        GetPourConfigForContainer(container, out bool continuousPour, out float amount);
        if (!continuousPour && container.ContentUnit == IngredientUnit.Units)
            return container.HasEnough(amount);

        return container.RemainingAmount > Epsilon;
    }

    private void GetPourConfigForContainer(IngredientContainer container, out bool continuousPour, out float amount)
    {
        if (container != null)
        {
            for (int i = 0; i < pourOverrides.Count; i++)
            {
                if (pourOverrides[i].Ingredient == container.IngredientType)
                {
                    continuousPour = pourOverrides[i].ContinuousPour;
                    amount = Mathf.Max(0.01f, pourOverrides[i].Amount);
                    return;
                }
            }

            if (container.ContentUnit == IngredientUnit.Units)
            {
                continuousPour = false;
                amount = Mathf.Max(0.01f, defaultUnitsPerClick);
                return;
            }
        }

        continuousPour = true;
        amount = Mathf.Max(0.01f, defaultPourRateMlPerSecond);
    }

    private void HandleMixing()
    {
        if (Keyboard.current == null)
            return;

        // Hold [SPACE] to mix the cocktail.
        if (GameInputManager.Instance.Actions.Cocktail.Mix.IsPressed() && !currentGlass.IsEmpty && !currentGlass.IsMixed)
        {
            mixProgress = Mathf.Clamp01(mixProgress + (Time.deltaTime / Mathf.Max(0.1f, mixDurationSeconds)));

            currentGlass.SetLocalMixPreview(mixProgress);

            if (mixProgress >= 1f)
            {
                RequestMixGlassRpc();

                Debug.Log("[CocktailStation] Cocktail mixed!");
            }
        }
    }

    // Server RPCs

    // Host validates the container is installed in this station's rack and consumes authoritatively
    [Rpc(SendTo.Server)]
    private void RequestAddFromRackRpc(ulong containerNetworkObjectId, IngredientType expectedIngredient, RpcParams rpcParams = default)
    {
        if (!IsUsedBy(rpcParams.Receive.SenderClientId))
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(containerNetworkObjectId, out NetworkObject containerNetObj))
            return;

        IngredientContainer container = containerNetObj.GetComponent<IngredientContainer>();
        if (container == null || !container.IsSpawned || container.IsEmpty)
            return;

        if (container.IngredientType == IngredientType.None || container.IngredientType != expectedIngredient)
            return;

        if (!IsContainerInStationRacks(container))
            return;

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject glassNetObj))
            currentGlass = glassNetObj.GetComponent<DrinkContainer>();

        if (currentGlass == null || currentGlass.IsFull || currentGlass.IsHeld || !currentGlass.CanPrepare)
            return;

        float remainingCapacity = Mathf.Max(0f, currentGlass.MaxCapacityMl - currentGlass.TotalVolume);
        if (remainingCapacity <= Epsilon)
            return;

        GetPourConfigForContainer(container, out bool continuousPour, out float desiredAmount);

        float consumedAmount;
        if (!continuousPour && container.ContentUnit == IngredientUnit.Units)
        {
            if (remainingCapacity + Epsilon < desiredAmount)
                return;

            if (!container.ServerTryConsumeExact(desiredAmount))
                return;

            consumedAmount = desiredAmount;
        }
        else
        {
            float requested = Mathf.Min(desiredAmount, remainingCapacity);
            consumedAmount = container.ServerConsume(requested);
        }

        if (consumedAmount > Epsilon)
            currentGlass.ServerAddIngredient(container.IngredientType, consumedAmount);
    }

    // Host validates the source, its installed container, and the authoritative consumption amount
    [Rpc(SendTo.Server)]
    private void RequestAddIngredientRpc(int sourceIndex, IngredientType expectedIngredient, RpcParams rpcParams = default)
    {
        if (!IsUsedBy(rpcParams.Receive.SenderClientId))
            return;

        if (sourceIndex < 0 || sourceIndex >= ingredientSources.Count)
            return;

        CocktailIngredientSource source = ingredientSources[sourceIndex];
        if (source == null || source.Ingredient == IngredientType.None || source.Ingredient != expectedIngredient)
            return;

        if (source.IngredientSlot == null || !ingredientSlots.Contains(source.IngredientSlot))
            return;

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
        {
            currentGlass = netObj.GetComponent<DrinkContainer>();
        }

        if (currentGlass == null || currentGlass.IsFull || currentGlass.IsHeld || !currentGlass.CanPrepare)
            return;

        float remainingCapacity = Mathf.Max(0f, currentGlass.MaxCapacityMl - currentGlass.TotalVolume);
        if (remainingCapacity <= Epsilon)
            return;

        if (!source.ServerTryConsumeForGlass(remainingCapacity, out float consumedAmount))
            return;

        currentGlass.ServerAddIngredient(source.Ingredient, consumedAmount);
    }

    [Rpc(SendTo.Server)]
    private void RequestMixGlassRpc(RpcParams rpcParams = default)
    {
        if (!IsUsedBy(rpcParams.Receive.SenderClientId))
            return;

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
        {
            currentGlass = netObj.GetComponent<DrinkContainer>();
        }

        if (currentGlass != null && !currentGlass.IsEmpty && !currentGlass.IsHeld && currentGlass.CanPrepare)
        {
            currentGlass.ServerSetMixed(true);
        }
    }

    [Rpc(SendTo.Server)]
    private void RequestEmptyGlassRpc(RpcParams rpcParams = default)
    {
        if (!IsUsedBy(rpcParams.Receive.SenderClientId))
            return;

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
        {
            currentGlass = netObj.GetComponent<DrinkContainer>();
        }

        if (currentGlass != null && !currentGlass.IsHeld)
            currentGlass.ServerDiscardContents();
    }

    private void ClearHoveredSelection()
    {
        if (hoveredSource != null)
        {
            hoveredSource.SetHighlighted(false);
            hoveredSource = null;
        }

        if (hoveredRackContainer != null)
        {
            hoveredRackContainer.OnFocusExit();
            hoveredRackContainer = null;
        }
    }

    private void OnDrawGizmosSelected()
    {
        if (glassRestPoint != null)
        {
            Gizmos.color = Color.cyan;
            Gizmos.DrawWireSphere(glassRestPoint.position, detectionRadius);
        }
    }
}
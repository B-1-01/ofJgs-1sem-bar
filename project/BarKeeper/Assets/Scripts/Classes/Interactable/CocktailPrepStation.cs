using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

public class CocktailPrepStation : Station
{
    [Header("Cocktail Station Setup")]
    [SerializeField] private bool requireEmptyHands = false;
    [SerializeField] private LayerMask ingredientLayer = ~0;

    [Header("Restock Slots")]
    [SerializeField] private List<StationIngredientSlot> ingredientSlots = new();

    [Header("Mixing Settings")]
    [SerializeField] private float mixDurationSeconds = 1.5f;

    private readonly NetworkVariable<NetworkObjectReference> currentGlassRef = new(
        default,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private DrinkContainer currentGlass;
    private CocktailIngredientSource hoveredSource;
    private float mixProgress;

    private float pourTimer = 1f;

    public Transform GlassRestPoint => glassRestPoint;
    public bool HasGlass => currentGlass != null;
    public float MixProgress => mixProgress;
    public bool IsMixed => currentGlass != null && currentGlass.IsMixed;
    public DrinkContainer CurrentGlass => currentGlass;
    public IReadOnlyList<StationIngredientSlot> IngredientSlots => ingredientSlots;

    protected override void Awake()
    {
        base.Awake();

        if (ingredientSlots.Count == 0)
        {
            GetComponentsInChildren(true, ingredientSlots);
        }
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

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

    public bool HasInstalledIngredient(IngredientType ingredient)
    {
        StationIngredientSlot slot = GetSlotForIngredient(ingredient);
        return slot != null && slot.HasInstalledContainer;
    }

    public bool HasAvailableIngredient(IngredientType ingredient)
    {
        StationIngredientSlot slot = GetSlotForIngredient(ingredient);
        return slot != null && slot.HasAvailableIngredient;
    }

    public bool NeedsReplacement(IngredientType ingredient)
    {
        StationIngredientSlot slot = GetSlotForIngredient(ingredient);
        return slot != null && slot.NeedsReplacement;
    }

    private void HandleIngredientSlotChanged(StationIngredientSlot slot, IngredientContainer container)
    {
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

    protected override bool MeetsStationRequirements(FPSPlayerController player)
    {
        if (requireEmptyHands && player.HasHeldItem)
            return false;

        CheckForGlassOnRestPoint();

        return HasGlass && currentGlass.CanPrepare;
    }

    private void CheckForGlassOnRestPoint()
    {
        if (glassRestPoint == null) return;

        Collider[] hits = Physics.OverlapSphere(glassRestPoint.position, detectionRadius);
        foreach (var hit in hits)
        {
            DrinkContainer glass = hit.GetComponentInParent<DrinkContainer>();
            if (glass != null && glass.GlassType != GlassType.Bowl && glass.IsSpawned && !glass.IsHeld && !glass.IsBeingConsumed)
            {
                currentGlass = glass;
                if (IsServer)
                {
                    currentGlassRef.Value = new NetworkObjectReference(glass.NetworkObject);
                }
                return;
            }
        }

        currentGlass = null;
        if (IsServer)
            currentGlassRef.Value = default;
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

        ClearHoveredSource();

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
            ClearHoveredSource();
            return;
        }

        SetDirtyGlassFeedback(currentGlass.IsDirty);

        if (!currentGlass.CanPrepare || currentGlass.IsHeld)
        {
            ClearHoveredSource();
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
        CocktailIngredientSource foundSource = null;
        float closestDist = float.MaxValue;

        RaycastHit[] hits = Physics.RaycastAll(ray, 5f, ingredientLayer, QueryTriggerInteraction.Ignore);
        foreach (var hit in hits)
        {
            CocktailIngredientSource source = hit.collider.GetComponentInParent<CocktailIngredientSource>();
            if (source != null && hit.distance < closestDist)
            {
                closestDist = hit.distance;
                foundSource = source;
            }
        }

        if (hoveredSource != foundSource)
        {
            pourTimer = 1f;
            ClearHoveredSource();
            hoveredSource = foundSource;
            if (hoveredSource != null)
                hoveredSource.SetHighlighted(true);
        }

        if (hoveredSource == null || hoveredSource.Ingredient == IngredientType.None)
            return;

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
                    RequestAddIngredientRpc(hoveredSource.Ingredient, hoveredSource.PourRatePerSecond);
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
                RequestAddIngredientRpc(hoveredSource.Ingredient, hoveredSource.AmountPerClick);
            }
        }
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

    [Rpc(SendTo.Server)]
    private void RequestAddIngredientRpc(IngredientType ingredient, float amountMl, RpcParams rpcParams = default)
    {
        if (!IsUsedBy(rpcParams.Receive.SenderClientId))
            return;

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
        {
            currentGlass = netObj.GetComponent<DrinkContainer>();
        }

        if (currentGlass == null || currentGlass.IsFull || currentGlass.IsHeld || !currentGlass.CanPrepare)
            return;

        float remainingCapacity = Mathf.Max(0f, currentGlass.MaxCapacityMl - currentGlass.TotalVolume);

        float clampedAmount = Mathf.Min(amountMl, remainingCapacity);

        if (clampedAmount > 0f)
            currentGlass.ServerAddIngredient(ingredient, clampedAmount);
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

    private void ClearHoveredSource()
    {
        if (hoveredSource != null)
        {
            hoveredSource.SetHighlighted(false);
            hoveredSource = null;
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
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

public class BeerTapStation : Station, IPlacementTarget
{
    [Header("Beer Tap Setup")]
    [SerializeField] private Transform tapNozzlePoint;

    [Header("Restock Slot")]
    [SerializeField] private StationIngredientSlot beerKegSlot;

    [Header("Minigame Tuning")]
    [SerializeField] private float mouseSensitivity = 0.15f;
    [SerializeField] private float pourRateMlPerSecond = 40f;
    [SerializeField] private float maxTurbulenceFactor = 0.75f;

    // Referência em rede ao copo atualmente na estação
    private readonly NetworkVariable<NetworkObjectReference> currentGlassRef = new(
        default,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private DrinkContainer currentGlass;
    private DrinkContainer serverLockedGlass;
    private IngredientContainer serverLockedKeg;
    private float currentHeightRatio = 0f;

    public bool HasGlass => currentGlass != null;
    public DrinkContainer CurrentGlass => currentGlass;

    public StationIngredientSlot BeerKegSlot => beerKegSlot;
    public IngredientContainer InstalledKeg => beerKegSlot != null ? beerKegSlot.InstalledContainer : null;
    public bool HasInstalledKeg => beerKegSlot != null && beerKegSlot.HasInstalledContainer;
    public bool HasBeerAvailable => beerKegSlot != null && beerKegSlot.HasAvailableIngredient;
    public bool NeedsKegReplacement => beerKegSlot != null && beerKegSlot.NeedsReplacement;

    protected override void Awake()
    {
        base.Awake();

        if (beerKegSlot == null)
            beerKegSlot = GetComponentInChildren<StationIngredientSlot>();
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        if (beerKegSlot != null)
            beerKegSlot.InstalledContainerChanged += HandleKegSlotChanged;
    }

    public override void OnNetworkDespawn()
    {
        if (beerKegSlot != null)
            beerKegSlot.InstalledContainerChanged -= HandleKegSlotChanged;

        base.OnNetworkDespawn();
    }

    private void HandleKegSlotChanged(StationIngredientSlot slot, IngredientContainer container)
    {
        if (container != null)
        {
            Debug.Log(
                $"[BeerTapStation] Recognized installed keg: '{container.ObjectName}' " +
                $"({container.RemainingAmount:0.##}/{container.MaxAmount:0.##})",
                this);
        }
        else
        {
            Debug.Log("[BeerTapStation] Keg removed. Slot ready for replacement.", this);
        }
    }

    // Glass Placement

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

        if (item is not GlassBase glass || !glass.IsSpawned || !glass.CanPrepare)
            return false;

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

        GlassBase glass = glassNetObj.GetComponent<GlassBase>();
        if (glass == null || !glass.IsHeldBy(senderId))
            return;

        if (!TryGetGlassPlacementPose(glass, out Vector3 placePos, out Quaternion placeRot))
            return;

        glass.ServerPlaceAt(placePos, placeRot, makeKinematic: false);
    }

    private GlassBase FindGlassOnRestPoint()
    {
        if (glassRestPoint == null)
            return null;

        Collider[] hits = Physics.OverlapSphere(glassRestPoint.position, detectionRadius);
        for (int i = 0; i < hits.Length; i++)
        {
            GlassBase glass = hits[i].GetComponentInParent<GlassBase>();
            if (glass != null && glass.IsSpawned && !glass.IsHeld && !glass.IsBeingConsumed)
                return glass;
        }

        return null;
    }

    protected override bool MeetsStationRequirements(FPSPlayerController player)
    {
        CheckForGlassOnRestPoint();

        return base.MeetsStationRequirements(player) && HasGlass && currentGlass.CanPrepare;
    }

    private void CheckForGlassOnRestPoint()
    {
        GlassBase glass = FindGlassOnRestPoint();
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

        serverLockedGlass = currentGlass;
        if (serverLockedGlass != null)
            serverLockedGlass.ServerSetStationLocked(true);

        serverLockedKeg = InstalledKeg;
        if (serverLockedKeg != null)
            serverLockedKeg.ServerSetStationLocked(true);
    }

    protected override void OnServerStationExited(ulong previousUserClientId)
    {
        if (serverLockedGlass != null)
        {
            serverLockedGlass.ServerSetStationLocked(false);
            serverLockedGlass = null;
        }

        if (serverLockedKeg != null)
        {
            serverLockedKeg.ServerSetStationLocked(false);
            serverLockedKeg = null;
        }

        base.OnServerStationExited(previousUserClientId);
    }

    protected override void OnMinigameStarted()
    {
        base.OnMinigameStarted();

        GameInputManager.Instance.EnableBeerInputs();

        // Garante que temos a referência local do copo
        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj)) currentGlass = netObj.GetComponent<GlassBase>();

        currentHeightRatio = 0f;

        if (currentGlass != null)
        {
            currentGlass.SetStationControlMode(true, disableNetTransformLocally: !IsServer);
        }
        SetGlassKinematicServerRpc(true);

        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
    }

    protected override void OnMinigameExited()
    {
        base.OnMinigameExited();

        if (currentGlass != null)
        {
            currentGlass.SetStationControlMode(false, disableNetTransformLocally: false);
            if (glassRestPoint != null) currentGlass.transform.SetPositionAndRotation(glassRestPoint.position, glassRestPoint.rotation);
            ResetGlassOnExitServerRpc();
        }
    }


    protected override void Update()
    {
        base.Update();

        if (!isUsingStationLocally)
            return;

        if (currentGlass == null &&
            currentGlassRef.Value.TryGet(out NetworkObject netObj))
        {
            currentGlass = netObj.GetComponent<GlassBase>();
        }

        if (currentGlass == null)
        {
            SetDirtyGlassFeedback(false);
            return;
        }

        SetDirtyGlassFeedback(currentGlass.IsDirty);

        if (!currentGlass.CanPrepare || currentGlass.IsHeld)
            return;

        HandleGlassMovement();
        HandlePouring();
    }

    private void HandleGlassMovement()
    {
        if (GameInputManager.Instance == null || tapNozzlePoint == null || glassRestPoint == null) return;

        // Lê movimento vertical do rato
        Vector2 mouseDelta = GameInputManager.Instance.Actions.Beer.MoveGlass.ReadValue<Vector2>();
        float deltaY = mouseDelta.y * mouseSensitivity * 0.01f;
        currentHeightRatio = Mathf.Clamp01(currentHeightRatio + deltaY);

        // Interpola a posição do copo entre o tabuleiro (0) e a torneira (1)
        Vector3 targetPos = Vector3.Lerp(glassRestPoint.position, tapNozzlePoint.position, currentHeightRatio);
        currentGlass.transform.position = targetPos;

        if (!IsServer)
        {
            UpdateGlassHeightServerRpc(currentHeightRatio);
        }
    }

    private void HandlePouring()
    {
        if (GameInputManager.Instance == null) return;

        BarKeepInputActions inputs = GameInputManager.Instance.Actions;

        // Press [R] to discard the drink and leave the glass dirty.
        if (inputs.Station.EmptyGlass.WasPressedThisFrame())
        {
            currentGlass.SetLocalMixPreview(0f);
            RequestEmptyGlassRpc();
            return;
        }

        // Segurar [ESPAÇO] ativa a torneira
        if (inputs.Beer.Pour.IsPressed())
        {
            if (!HasBeerAvailable)
            {
                if (inputs.Beer.Pour.WasPressedThisFrame())
                {
                    string reason = HasInstalledKeg ? "Installed beer keg is empty." : "No beer keg installed.";
                    Debug.Log($"[BeerTapStation] Cannot pour: {reason}", this);
                }
                return;
            }

            // Espuma por distancia
            float turbulence = Mathf.Lerp(maxTurbulenceFactor, 0.08f, currentHeightRatio);

            float totalPourThisFrame = pourRateMlPerSecond * Time.deltaTime;
            float foamMl = totalPourThisFrame * turbulence;
            float liquidMl = totalPourThisFrame * (1f - turbulence);

            RequestPourRpc(liquidMl, foamMl);
        }
    }

    [Rpc(SendTo.Server)]
    private void SetGlassKinematicServerRpc(bool isKinematic)
    {
        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
            currentGlass = netObj.GetComponent<GlassBase>();

        if (currentGlass != null)
            currentGlass.SetStationControlMode(isKinematic, disableNetTransformLocally: false);
    }

    [Rpc(SendTo.Server)]
    private void UpdateGlassHeightServerRpc(float heightRatio, RpcParams rpcParams = default)
    {
        if (!IsUsedBy(rpcParams.Receive.SenderClientId))
            return;

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
        {
            currentGlass = netObj.GetComponent<GlassBase>();
        }

        if (currentGlass != null && currentGlass.CanPrepare && !currentGlass.IsHeld && glassRestPoint != null && tapNozzlePoint != null)
        {
            currentHeightRatio = Mathf.Clamp01(heightRatio);

            currentGlass.transform.position = Vector3.Lerp(
                glassRestPoint.position,
                tapNozzlePoint.position,
                currentHeightRatio
            );
        }
    }

    [Rpc(SendTo.Server)]
    private void ResetGlassOnExitServerRpc()
    {
        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
            currentGlass = netObj.GetComponent<GlassBase>();

        if (currentGlass != null)
        {
            if (glassRestPoint != null)
                currentGlass.transform.SetPositionAndRotation(glassRestPoint.position, glassRestPoint.rotation);

            currentGlass.SetStationControlMode(false, disableNetTransformLocally: false);
        }
    }

    [Rpc(SendTo.Server)]
    private void RequestPourRpc(
    float liquidMl,
    float foamMl,
    RpcParams rpcParams = default)
    {
        if (!IsUsedBy(rpcParams.Receive.SenderClientId))
            return;

        if (currentGlass == null && currentGlassRef.Value.TryGet(out NetworkObject netObj))
        {
            currentGlass = netObj.GetComponent<GlassBase>();
        }

        if (currentGlass == null || currentGlass.IsHeld || !currentGlass.CanPrepare)
            return;

        IngredientContainer keg = InstalledKeg;
        if (keg == null || keg.IsEmpty || keg.IngredientType != IngredientType.Beer)
            return;

        // Clamp against what the glass can still receive so a full glass never drains the keg
        float maxAddableLiquid = Mathf.Max(0f, currentGlass.MaxCapacityMl - currentGlass.LiquidAmount);
        float targetLiquid = Mathf.Clamp(liquidMl, 0f, maxAddableLiquid);
        float maxAddableFoam = Mathf.Max(0f, currentGlass.MaxCapacityMl - (currentGlass.LiquidAmount + targetLiquid) - currentGlass.FoamAmount);
        float targetFoam = Mathf.Clamp(foamMl, 0f, maxAddableFoam);
        float totalToConsume = targetLiquid + targetFoam;

        if (totalToConsume <= 0.0001f)
            return;

        float consumed = keg.ServerConsume(totalToConsume);
        if (consumed <= 0f)
            return;

        float ratio = consumed / totalToConsume;
        currentGlass.ServerAddIngredient(
            IngredientType.Beer,
            targetLiquid * ratio,
            targetFoam * ratio
        );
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

    private void OnDrawGizmosSelected()
    {
        if (glassRestPoint != null)
        {
            Gizmos.color = Color.yellow;
            Gizmos.DrawWireSphere(glassRestPoint.position, detectionRadius);
        }

        if (tapNozzlePoint != null && glassRestPoint != null)
        {
            Gizmos.color = Color.green;
            Gizmos.DrawLine(glassRestPoint.position, tapNozzlePoint.position);
        }
    }
}
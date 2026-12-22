using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

public class BeerTapStation : Station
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

    protected override bool MeetsStationRequirements(FPSPlayerController player)
    {
        CheckForGlassOnRestPoint();

        return base.MeetsStationRequirements(player) && HasGlass && currentGlass.CanPrepare;
    }

    private void CheckForGlassOnRestPoint()
    {
        if (glassRestPoint == null) return;

        Collider[] hits = Physics.OverlapSphere(glassRestPoint.position, detectionRadius);
        foreach (var hit in hits)
        {
            GlassBase glass = hit.GetComponentInParent<GlassBase>();
            if (glass != null && glass.IsSpawned && !glass.IsHeld && !glass.IsBeingConsumed)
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
        if (IsServer) currentGlassRef.Value = default;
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

        if (currentGlass != null && !currentGlass.IsHeld)
        {
            currentGlass.ServerAddIngredient(
                IngredientType.Beer,
                liquidMl,
                foamMl
            );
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
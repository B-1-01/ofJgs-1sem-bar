using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

[RequireComponent(typeof(NetworkObject))]
[RequireComponent(typeof(Collider))]
public class Station : Interactable
{
    private const ulong NoUser = ulong.MaxValue;

    [Header("Station Perspective")]
    [SerializeField] protected Camera stationCamera;

    [Header("In-Use Feedback")]
    [SerializeField] private GameObject inUseIndicator;

    [Header("Dirty Container Feedback")]
    [SerializeField] private GameObject dirtyGlassMessage;

    [Header("Container Placement")]
    [SerializeField] protected Transform glassRestPoint;
    [SerializeField] protected float detectionRadius = 0.35f;

    private bool dirtyGlassMessageVisible;

    private readonly NetworkVariable<ulong> currentUserId = new(
        NoUser,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    protected bool isUsingStationLocally = false;
    private FPSPlayerController activeLocalPlayer;
    private MinigameHUD minigameHUD;

    private float lastExitTime = -1f;
    private const float ExitInteractCooldown = 0.35f;

    public bool IsInUse => currentUserId.Value != NoUser;
    public bool IsUsedBy(ulong clientId) => currentUserId.Value == clientId;
    public bool IsUsingStationLocally => isUsingStationLocally;

    protected override void Awake()
    {
        base.Awake();

        if (stationCamera != null) stationCamera.enabled = false;
        if (inUseIndicator != null) inUseIndicator.SetActive(false);
        if (dirtyGlassMessage != null) dirtyGlassMessage.SetActive(false);
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();
        currentUserId.OnValueChanged += OnStationUserChanged;
        UpdateVisualFeedback();

        if (IsServer) NetworkManager.OnClientDisconnectCallback += OnClientDisconnected;
    }

    public override void OnNetworkDespawn()
    {
        base.OnNetworkDespawn();
        currentUserId.OnValueChanged -= OnStationUserChanged;

        if (IsServer && IsInUse)
        {
            ulong previousUser = currentUserId.Value;
            currentUserId.Value = NoUser;
            OnServerStationExited(previousUser);
        }

        if (IsServer && NetworkManager != null) NetworkManager.OnClientDisconnectCallback -= OnClientDisconnected;
        if (isUsingStationLocally) RestoreLocalPlayerControls();
    }

    public override bool CanInteract(FPSPlayerController player)
    {
        if (Time.time < lastExitTime + ExitInteractCooldown) return false;
        return IsSpawned && !IsInUse && MeetsStationRequirements(player);
    }

    protected virtual bool MeetsStationRequirements(FPSPlayerController player)
    {
        return !player.HasHeldItem;
    }

    public override void Interact(FPSPlayerController player)
    {
        if (!IsSpawned || IsInUse || !MeetsStationRequirements(player))
            return;

        RequestEnterStationRpc(player.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestEnterStationRpc(ulong playerNetworkObjectId, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (IsInUse) return;
        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerNetworkObjectId, out var netObj)) return;

        FPSPlayerController player = netObj.GetComponent<FPSPlayerController>();
        if (player == null || player.OwnerClientId != senderId)
            return;

        float maxRange = player.InteractRange;
        float sqrDist = (player.transform.position - transform.position).sqrMagnitude;
        if (sqrDist > (maxRange * maxRange) + 2f)
            return;

        if (!MeetsStationRequirements(player))
            return;

        currentUserId.Value = senderId;
        OnServerStationEntered(senderId);
    }

    protected virtual void Update()
    {
        if (!isUsingStationLocally) return;
        if (GameInputManager.Instance == null) return;

        if (GameInputManager.Instance.Actions.Station.Exit.WasPressedThisFrame())
        {
            ExitStation();
        }
    }

    public void ExitStation()
    {
        if (isUsingStationLocally)
        {
            RequestExitStationRpc();
        }
    }

    [Rpc(SendTo.Server)]
    private void RequestExitStationRpc(RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;
        if (!IsUsedBy(senderId)) return;
        currentUserId.Value = NoUser;
        OnServerStationExited(senderId);
    }

    private void OnStationUserChanged(ulong previousUser, ulong newUser)
    {
        UpdateVisualFeedback();

        ulong myClientId = NetworkManager.Singleton != null ? NetworkManager.Singleton.LocalClientId : ulong.MaxValue;

        if (newUser == myClientId) EnterLocalStationMode();
        else if (previousUser == myClientId) RestoreLocalPlayerControls();
    }

    private void EnterLocalStationMode()
    {
        if (NetworkManager.Singleton == null || NetworkManager.Singleton.LocalClient == null) return;

        activeLocalPlayer = NetworkManager.Singleton.LocalClient.PlayerObject.GetComponent<FPSPlayerController>();
        if (activeLocalPlayer == null) return;

        isUsingStationLocally = true;

        activeLocalPlayer.SetPlayerCameraActive(false);

        if (stationCamera != null) stationCamera.enabled = true;

        activeLocalPlayer.SetGameplayInputEnabled(false);

        if(GameInputManager.Instance != null)
        {
            GameInputManager.Instance.Actions.Station.Enable();
        }

        OnMinigameStarted();

        minigameHUD = FindFirstObjectByType<MinigameHUD>();
        if(minigameHUD != null)
        {
            minigameHUD.SetActiveStation(this);
        }
    }

    private void RestoreLocalPlayerControls()
    {
        lastExitTime = Time.time;

        OnMinigameExited();

        isUsingStationLocally = false;

        if(minigameHUD != null)
        {
            minigameHUD.ClearActiveStation(this);
            minigameHUD = null;
        }

        if (stationCamera != null) stationCamera.enabled = false;

        if(GameInputManager.Instance != null)
        {
            GameInputManager.Instance.DisableStationInputs();
        }

        if (activeLocalPlayer != null)
        {
            activeLocalPlayer.SetPlayerCameraActive(true);
            activeLocalPlayer.SetGameplayInputEnabled(true);
            activeLocalPlayer = null;
        }
    }

    protected virtual void OnServerStationEntered(ulong userClientId) { }

    protected virtual void OnServerStationExited(ulong previousUserClientId) { }

    protected virtual void OnMinigameStarted() { }

    protected virtual void OnMinigameExited()
    {
        SetDirtyGlassFeedback(false);
    }

    private void UpdateVisualFeedback()
    {
        if (inUseIndicator != null) inUseIndicator.SetActive(IsInUse);
    }

    private void OnClientDisconnected(ulong clientId)
    {
        if (IsUsedBy(clientId))
        {
            currentUserId.Value = NoUser;
            OnServerStationExited(clientId);
        }
    }

    /// <summary>
    /// Prevents dirty containers from being placed in the station's container rest area.
    /// </summary>
    public bool BlocksDirtyContainerPlacement(Vector3 position)
    {
        if (glassRestPoint == null)
            return false;

        return Vector3.Distance(position, glassRestPoint.position) <= detectionRadius;
    }

    /// <summary>
    /// Displays or hides the local dirty container warning.
    /// </summary>
    protected void SetDirtyGlassFeedback(bool visible)
    {
        if (dirtyGlassMessageVisible == visible)
            return;

        dirtyGlassMessageVisible = visible;

        if (dirtyGlassMessage != null)
            dirtyGlassMessage.SetActive(visible);

        if (visible)
            Debug.Log("[Station] This glass is dirty!", this);
    }
}
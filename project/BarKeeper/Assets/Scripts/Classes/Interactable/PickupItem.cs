using System;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;

[RequireComponent(typeof(NetworkObject))]
[RequireComponent(typeof(NetworkTransform))]
[RequireComponent(typeof(Rigidbody))]
[RequireComponent(typeof(Collider))]
public class PickupItem : Interactable
{
    private const ulong NoHolder = ulong.MaxValue;

    [Min(0f)][SerializeField] private float weight = 0f;

    // Guarda o ID do jogador que tem o objeto (apenas o Servidor pode alterar)
    private readonly NetworkVariable<ulong> holderClientId = new(
        NoHolder,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    // Mantém o objeto fisicamente congelado em todos os clientes.
    private readonly NetworkVariable<bool> isLockedInPlace = new(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    // Bloqueia o item de ser retiraod por um jogador enquanto a estação está a ser usada por outro jogador.
    private readonly NetworkVariable<bool> isStationLocked = new(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private Rigidbody rb;
    private Collider[] itemColliders;
    private NetworkTransform netTransform;
    private FPSPlayerController currentHolder;

    public bool IsHeld => holderClientId.Value != NoHolder;
    public bool IsHeldBy(ulong clientId) => holderClientId.Value == clientId;
    public bool IsLockedInPlace => isLockedInPlace.Value;
    public bool IsStationLocked => isStationLocked.Value;
    public ShelfSection CurrentShelfSection { get; private set; }
    public StationIngredientSlot CurrentStationSlot { get; private set; }
    public CocktailIngredientRack CurrentIngredientRack { get; private set; }
    public virtual float Weight => weight;
    protected virtual bool CanBePickedUp => true;
    protected virtual bool PredictPickupLocally => true;

    public event Action<PickupItem, ulong, ulong> HolderChanged;
    public event Action<PickupItem> Despawning;

    protected override void Awake()
    {
        base.Awake();
        rb = GetComponent<Rigidbody>();
        itemColliders = GetComponentsInChildren<Collider>(true);
        netTransform = GetComponent<NetworkTransform>();
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();
        holderClientId.OnValueChanged += OnHolderChanged;
        isLockedInPlace.OnValueChanged += OnLockedInPlaceChanged;
        isStationLocked.OnValueChanged += OnStationLockedChanged;

        if (IsHeld)
        {
            FPSPlayerController existingHolder = FindPlayerController(holderClientId.Value);
            if (existingHolder != null)
                AttachLocallyTo(existingHolder);
        }

        UpdatePhysicalState();

        if (IsServer)
        {
            NetworkManager.OnClientDisconnectCallback += OnClientDisconnected;
        }
    }

    public void ServerSetStationLocked(bool locked)
    {
        if (!IsServer || !IsSpawned)
            return;

        isStationLocked.Value = locked;
    }

    /// <summary>
    /// Tracks which shelf section currently owns this item on the server,
    /// automatically detaching it from any previous section to avoid stale slot locks.
    /// </summary>
    public void ServerSetShelfSection(ShelfSection newSection)
    {
        if (!IsServer)
            return;

        if (CurrentShelfSection == newSection)
            return;

        ShelfSection previous = CurrentShelfSection;
        CurrentShelfSection = newSection;

        if (previous != null)
        {
            previous.ServerTryRemoveItem(this);
        }
    }

    // Tracks which station slot holds this item on the server
    public void ServerSetStationSlot(StationIngredientSlot newSlot)
    {
        if (!IsServer)
            return;

        if (CurrentStationSlot == newSlot)
            return;

        StationIngredientSlot previous = CurrentStationSlot;
        CurrentStationSlot = newSlot;

        if (previous != null)
        {
            previous.ServerTryRemoveItem(this);
        }
    }

    // Tracks which cocktail ingredient rack holds this item on the server
    public void ServerSetIngredientRack(CocktailIngredientRack newRack)
    {
        if (!IsServer)
            return;

        if (CurrentIngredientRack == newRack)
            return;

        CocktailIngredientRack previous = CurrentIngredientRack;
        CurrentIngredientRack = newRack;

        if (previous != null)
        {
            previous.ServerTryRemoveItem(this);
        }
    }

    public override void OnNetworkDespawn()
    {
        if (IsServer)
        {
            if (CurrentShelfSection != null)
                ServerSetShelfSection(null);

            if (CurrentStationSlot != null)
                ServerSetStationSlot(null);

            if (CurrentIngredientRack != null)
                ServerSetIngredientRack(null);
        }

        Despawning?.Invoke(this);

        base.OnNetworkDespawn();
        holderClientId.OnValueChanged -= OnHolderChanged;
        isLockedInPlace.OnValueChanged -= OnLockedInPlaceChanged;
        isStationLocked.OnValueChanged -= OnStationLockedChanged;

        if (IsServer && NetworkManager != null)
        {
            NetworkManager.OnClientDisconnectCallback -= OnClientDisconnected;
        }

        // Clear the holder's reference when a carried item is despawned.
        // This also handles drinks consumed by successful deliveries.
        if (currentHolder != null)
        {
            if (currentHolder.CurrentlyHeldItem == this)
                currentHolder.ClearHeldItem();

            currentHolder = null;
        }
    }

    private void LateUpdate()
    {
        if (IsHeld && currentHolder == null)
        {
            FPSPlayerController resolved = FindPlayerController(holderClientId.Value);
            if (resolved != null)
                AttachLocallyTo(resolved);
        }

        if (currentHolder != null)
        {
            Transform targetHold = currentHolder.HeldPosition;
            if (targetHold != null)
                transform.SetPositionAndRotation(targetHold.position, targetHold.rotation);
        }
    }

    private void FixedUpdate()
    {
        if (!IsServer || !IsHeld || currentHolder == null) return;
        if (!currentHolder.IsSpawned || currentHolder.OwnerClientId != holderClientId.Value) ServerDrop(Vector3.zero);
    }

    public override void OnFocusEnter()
    {
        if (IsStationLocked)
            return;

        base.OnFocusEnter();
    }

    /// <summary>Não permite focar/interagir se o objeto já estiver a ser segurado por alguém.</summary>
    public override bool CanInteract(FPSPlayerController player)
    {
        return IsSpawned && !IsHeld && !IsStationLocked && !player.HasHeldItem && CanBePickedUp;
    }

    public override void Interact(FPSPlayerController player)
    {
        if (!IsSpawned || IsHeld || IsStationLocked ||
            player.HasHeldItem || !CanBePickedUp)
            return;

        if (PredictPickupLocally)
            AttachLocallyTo(player);

        RequestPickupRpc(player.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestPickupRpc(ulong playerNetworkObjectId, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (IsHeld || IsStationLocked || !CanBePickedUp)
        {
            RejectPickupPredictionClientRpc(senderId);
            return;
        }

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerNetworkObjectId, out var netObj))
        {
            RejectPickupPredictionClientRpc(senderId);
            return;
        }

        FPSPlayerController player = netObj.GetComponent<FPSPlayerController>();
        if (player == null || player.OwnerClientId != senderId)
        {
            RejectPickupPredictionClientRpc(senderId);
            return;
        }

        if (player.HasHeldItem && player.CurrentlyHeldItem != this)
        {
            RejectPickupPredictionClientRpc(senderId);
            return;
        }

        float maxRange = player.InteractRange;
        float sqrDist = (player.transform.position - transform.position).sqrMagnitude;
        if (sqrDist > maxRange * maxRange + 2f)
        {
            RejectPickupPredictionClientRpc(senderId);
            return;
        }

        if (!ServerTryGiveToPlayer(player))
            RejectPickupPredictionClientRpc(senderId);
    }

    [Rpc(SendTo.NotServer)]
    private void RejectPickupPredictionClientRpc(ulong targetClientId)
    {
        if (NetworkManager.Singleton == null || NetworkManager.Singleton.LocalClientId != targetClientId)
            return;

        if (!IsHeld && currentHolder != null)
            DetachLocally();
    }

    /// <summary>
    /// Hands this item directly to a player on the server (e.g., picking up or taking from a shelf).
    /// Atomically verifies the item is free and the player's hands are empty to prevent duplications.
    /// </summary>
    public bool ServerTryGiveToPlayer(FPSPlayerController player)
    {
        if (!IsServer || !IsSpawned || player == null || !player.IsSpawned)
            return false;

        if (IsHeld || IsStationLocked || !CanBePickedUp)
            return false;

        if (player.HasHeldItem && player.CurrentlyHeldItem != this)
            return false;

        ServerSetShelfSection(null);
        ServerSetStationSlot(null);
        ServerSetIngredientRack(null);
        isLockedInPlace.Value = false;
        holderClientId.Value = player.OwnerClientId;
        AttachLocallyTo(player);
        return true;
    }

    public void RequestDrop(Vector3 dropVelocity)
    {
        if (!IsSpawned) return;
        RequestDropRpc(dropVelocity);
    }

    public void RequestPlace(Vector3 position, Quaternion rotation)
    {
        if (!IsSpawned) return;
        RequestPlaceRpc(position, rotation);
    }

    [Rpc(SendTo.Server)]
    private void RequestDropRpc(Vector3 dropVelocity, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!IsHeldBy(senderId)) return;

        ServerDrop(dropVelocity);
    }

    
    [Rpc(SendTo.Server)]
    private void RequestPlaceRpc(Vector3 position, Quaternion rotation, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!IsHeldBy(senderId)) return;

        ServerPlaceAtRpc(position, rotation);
    }

    protected virtual void ServerDrop(Vector3 velocity)
    {
        ServerSetShelfSection(null);
        ServerSetStationSlot(null);
        ServerSetIngredientRack(null);
        isLockedInPlace.Value = false;

        Vector3 releasePos = transform.position;
        Quaternion releaseRot = transform.rotation;

        holderClientId.Value = NoHolder;
        DetachLocally();
        ServerFlushReleaseTransform(releasePos, releaseRot);

        if (rb != null)
        {
            rb.isKinematic = false;
            rb.linearVelocity = velocity;
            rb.angularVelocity = Vector3.zero;
        }
    }
    
    protected virtual void ServerPlaceAtRpc(Vector3 position, Quaternion rotation)
    {
        ServerSetShelfSection(null);
        ServerSetStationSlot(null);
        ServerSetIngredientRack(null);
        isLockedInPlace.Value = false;

        holderClientId.Value = NoHolder;
        DetachLocally();
        ServerFlushReleaseTransform(position, rotation);

        if (rb != null)
        {
            rb.isKinematic = false;
            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
        }
    }

    private void ServerFlushReleaseTransform(Vector3 position, Quaternion rotation)
    {
        transform.SetPositionAndRotation(position, rotation);

        if (netTransform != null && IsSpawned)
        {
            netTransform.enabled = true;
            // o tp dá reset ao "interpolation buffer" assim n dá snap da posição inicial
            netTransform.Teleport(position, rotation, transform.localScale);
        }

        if (IsSpawned)
            SyncReleasedTransformClientRpc(position, rotation);
    }

    [Rpc(SendTo.NotServer)]
    private void SyncReleasedTransformClientRpc(Vector3 position, Quaternion rotation)
    {
        if (IsHeld)
            return;

        transform.SetPositionAndRotation(position, rotation);
    }

    private void OnLockedInPlaceChanged(bool previous, bool current)
    {
        UpdatePhysicalState();
    }

    private void OnStationLockedChanged(bool previous, bool current)
    {
        if (current)
            OnFocusExit();
    }

    private void OnHolderChanged(ulong previous, ulong current)
    {
        if (previous != NoHolder)
        {
            FPSPlayerController prevPlayer = FindPlayerController(previous);
            if (prevPlayer != null)
                prevPlayer.ClearHeldItem();
        }

        if (current != NoHolder)
        {
            currentHolder = FindPlayerController(current);
            if (currentHolder != null)
            {
                AttachLocallyTo(currentHolder);
            }
        }
        else
        {
            DetachLocally();
        }

        HolderChanged?.Invoke(this, previous, current);
    }

    /// <summary>
    /// Configura o objeto para seguir o jogador localmente sem lag.
    /// Desativa o NetworkTransform para que a posição não seja sobrescrita por pacotes de rede.
    /// </summary>
    private void AttachLocallyTo(FPSPlayerController player)
    {
        currentHolder = player;
        player.SetHeldItem(this);
        
        SetCollidersEnabled(false);

        if (rb != null)
        {
            if (!rb.isKinematic)
            {
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            rb.isKinematic = true;
        }

        // networktransform fica ligado no server e desligado no cliente, mais simples.
        if (netTransform != null && !IsServer)
            netTransform.enabled = false;

        Transform targetHold = player.HeldPosition;
        if (targetHold != null) transform.SetPositionAndRotation(targetHold.position, targetHold.rotation);
    }

    /// <summary>
    /// Desassocia o objeto do jogador e reativa o NetworkTransform e a física.
    /// </summary>
    private void DetachLocally()
    {
        if (currentHolder != null)
        {
            currentHolder.ClearHeldItem();
            currentHolder = null;
        }
        SetCollidersEnabled(!IsHeld);

        if (netTransform != null) netTransform.enabled = true;

        UpdatePhysicalState();
    }

    private FPSPlayerController FindPlayerController(ulong clientId)
    {
        if (NetworkManager.Singleton == null) return null;

        if (NetworkManager.Singleton.ConnectedClients.TryGetValue(clientId, out var client) && client.PlayerObject != null) return client.PlayerObject.GetComponent<FPSPlayerController>();

        FPSPlayerController[] players = FindObjectsByType<FPSPlayerController>(FindObjectsSortMode.None);
        foreach (var p in players)
        {
            if (p.IsSpawned && p.OwnerClientId == clientId)
                return p;
        }
        return null;
    }

    protected void UpdatePhysicalState()
    {
        bool isHeld = IsHeld;
        bool isUnavailable = isHeld || !CanBePickedUp;
        bool shouldBeKinematic = isUnavailable || isLockedInPlace.Value;

        SetCollidersEnabled(!isUnavailable);

        if (rb != null)
        {
            if (!rb.isKinematic && shouldBeKinematic)
            {
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }

            rb.isKinematic = shouldBeKinematic;
        }

        if (netTransform != null)
        {
            netTransform.enabled = IsServer || !isHeld;
        }
    }

    private void SetCollidersEnabled(bool enabled)
    {
        if (itemColliders == null)
            return;

        for (int i = 0; i < itemColliders.Length; i++)
        {
            if (itemColliders[i] != null)
                itemColliders[i].enabled = enabled;
        }
    }

    private void OnClientDisconnected(ulong clientId)
    {
        if (IsHeldBy(clientId))
            ServerDrop(Vector3.zero);
    }

    /// <summary>
    /// Coloca o objeto numa posição específica pelo servidor (ex: na bancada ou estação),
    /// libertando-o do jogador e mantendo o estado de rede sincronizado.
    /// </summary>
    public virtual void ServerPlaceAt(Transform targetTransform, bool makeKinematic = true)
    {
        if (!IsServer) return;

        if (targetTransform == null)
        {
            isLockedInPlace.Value = false;
            holderClientId.Value = NoHolder;
            DetachLocally();
            UpdatePhysicalState();
            return;
        }

        ServerPlaceAt(targetTransform.position, targetTransform.rotation, makeKinematic);
    }

    /// <summary>
    /// Coloca o objeto numa posição e rotação específicas pelo servidor (ex: slot de prateleira),
    /// libertando-o do jogador e sincronizando o estado congelado (kinematic) com todos os clientes.
    /// </summary>
    public virtual void ServerPlaceAt(Vector3 position, Quaternion rotation, bool makeKinematic = true)
    {
        if (!IsServer) return;

        isLockedInPlace.Value = makeKinematic;
        holderClientId.Value = NoHolder;
        DetachLocally();
        ServerFlushReleaseTransform(position, rotation);

        UpdatePhysicalState();
    }

    public void SetStationControlMode(bool inStation, bool disableNetTransformLocally)
    {
        if (!CanBePickedUp)
            return;

        if (rb != null)
        {
            if (!rb.isKinematic)
            {
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            rb.isKinematic = inStation;
        }

        if (netTransform != null)
        {
            netTransform.enabled = !(inStation && disableNetTransformLocally);
        }
    }
}

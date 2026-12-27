using System;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

[RequireComponent(typeof(Rigidbody))]
[RequireComponent(typeof(CapsuleCollider))]
[RequireComponent(typeof(NetworkObject))]
public class FPSPlayerController : NetworkBehaviour
{
    [Header("References")]
    [SerializeField] private Camera playerCamera;
    [SerializeField] private Renderer bodyRenderer;

    [Header("Movement")]
    [SerializeField] private float moveSpeed = 4f;
    [SerializeField] private float acceleration = 40f;

    [Header("Camera")]
    [SerializeField] private float mouseSensitivity = 0.15f;
    [SerializeField] private float maxLookAngle = 85f;

    [Header("Interaction")]
    [Tooltip("Distância máxima configurável para permitir interação.")]
    [SerializeField] private float interactRange = 5f;
    [SerializeField] private LayerMask interactableLayer = ~0;
    [Tooltip("Ponto no espaço (ex: filho da câmara) onde o item agarrado deve ficar.")]
    [SerializeField] private Transform heldPosition;

    [Header("Debug")]
    [SerializeField] private bool showLocalBody = false;

    private Rigidbody rb;
    private AudioListener audioListener;
    private PauseMenuController pauseMenu;
    private PlayerHUD playerHUD;

    private Vector2 moveInput;
    private float cameraPitch;
    private float pendingYaw;
    private bool gameplayInputEnabled = true;

    private Interactable currentInteractable;
    private ShelfSection currentShelfSection;
    private StationIngredientSlot currentStationSlot;
    private PeanutsStation currentPeanutsStation;
    private PickupItem currentlyHeldItem;
    private readonly ShelfPlacementPreview shelfPreview = new();
    private bool isRestrictedAction;

    private BarKeepInputActions Inputs => GameInputManager.Instance.Actions;

    public bool HasHeldItem => currentlyHeldItem != null;
    public PickupItem CurrentItem => currentlyHeldItem;
    public PickupItem CurrentlyHeldItem => currentlyHeldItem;
    public Transform HeldPosition => heldPosition != null ? heldPosition : transform;
    public float InteractRange => interactRange;

    public bool GameplayInputEnabled => gameplayInputEnabled;
    public Interactable CurrentInteractable => currentInteractable;
    /// <summary>
    /// Ready for crosshair / HUD UI feedback.
    /// </summary>
    public bool IsRestrictedAction => isRestrictedAction;

    public event Action<bool> RestrictedActionChanged;

    public void SetHeldItem(PickupItem item) => currentlyHeldItem = item;
    public void ClearHeldItem() => currentlyHeldItem = null;

    private void Awake()
    {
        rb = GetComponent<Rigidbody>();

        if (playerCamera == null)
            playerCamera = GetComponentInChildren<Camera>(true);

        if (bodyRenderer == null)
            bodyRenderer = GetComponent<Renderer>();

        if (heldPosition == null)
        {
            heldPosition = transform.Find("HeldPosition");
            if (heldPosition == null && playerCamera != null)
                heldPosition = playerCamera.transform.Find("HeldPosition");
        }

        if (playerCamera != null)
        {
            audioListener = playerCamera.GetComponent<AudioListener>();
            playerCamera.enabled = false;
        }

        if (audioListener != null)
            audioListener.enabled = false;

        rb.constraints = RigidbodyConstraints.FreezeRotation;
    }

    /// <summary>Configura o jogador ap�s o spawn, permitindo apenas ao propriet�rio controlar a c�mara e os movimentos.</summary>
    public override void OnNetworkSpawn()
    {
        if (playerCamera != null)
            playerCamera.enabled = IsOwner;

        if (audioListener != null)
            audioListener.enabled = IsOwner;

        UpdateBodyVisibility();

        if (!IsOwner)
            return;
        
        playerHUD = FindFirstObjectByType<PlayerHUD>();

        if(playerHUD != null)
        {
            playerHUD.RegisterLocalPlayer(this);
        }

        pauseMenu = FindFirstObjectByType<PauseMenuController>();

        if (pauseMenu != null)
            pauseMenu.RegisterLocalPlayer(this);
        else
            SetGameplayInputEnabled(true);
    }

    /// <summary>Desassocia o jogador do menu de pausa, desativa a c�mara e limpa os valores de movimento pendentes.</summary>
    public override void OnNetworkDespawn()
    {
        shelfPreview.Dispose();
        currentShelfSection = null;
        currentStationSlot = null;
        SetRestrictedAction(false);

        if (IsOwner)
        {
            if(playerHUD != null)
                playerHUD.UnregisterLocalPlayer(this);
            
            if(pauseMenu != null)
                pauseMenu.UnregisterLocalPlayer(this);

            SetCursorLocked(false);

            if(GameInputManager.Instance != null)
            {
                GameInputManager.Instance.SetGameplayEnabled(false);
                GameInputManager.Instance.DisableStationInputs();
            }
        }

        if(GameInputManager.Instance != null)
        {
            GameInputManager.Instance.SetGameplayEnabled(false);
            GameInputManager.Instance.DisableStationInputs();
        }

        if (playerCamera != null)
            playerCamera.enabled = false;

        if (audioListener != null)
            audioListener.enabled = false;

        moveInput = Vector2.zero;
        pendingYaw = 0f;
    }

    private void Update()
    {
        if (!IsSpawned || !IsOwner)
            return;

        if(GameInputManager.Instance == null)
            return;

        HandleDebugInput();

        if (!gameplayInputEnabled)
            return;

        if (Cursor.lockState != CursorLockMode.Locked)
        {
            moveInput = Vector2.zero;
            pendingYaw = 0f;
            currentShelfSection = null;
            currentStationSlot = null;
            shelfPreview.Hide();
            SetRestrictedAction(false);
            ClearCurrentInteractable();
            return;
        }

        ReadMovementInput();
        HandleLook();

        // Interaction: Inputs
        HandleInteractionDetection();
        HandleInteractionInput();
    }

    /// <summary>Aplica movimento e rota��o atrav�s do Rigidbody, utilizando acelera��o para atingir a velocidade pretendida.</summary>
    private void FixedUpdate()
    {
        if (!IsSpawned || !IsOwner || rb.isKinematic)
            return;

        Quaternion targetRotation = rb.rotation * Quaternion.Euler(0f, pendingYaw, 0f);
        rb.MoveRotation(targetRotation);
        pendingYaw = 0f;

        Vector3 localMovement = new Vector3(moveInput.x, 0f, moveInput.y);
        Vector3 targetVelocity = targetRotation * localMovement * moveSpeed;

        Vector3 currentVelocity = rb.linearVelocity;
        currentVelocity.y = 0f;

        Vector3 velocityDifference = targetVelocity - currentVelocity;
        Vector3 requiredAcceleration = velocityDifference / Time.fixedDeltaTime;
        requiredAcceleration = Vector3.ClampMagnitude(requiredAcceleration, acceleration);

        rb.AddForce(requiredAcceleration, ForceMode.Acceleration);
    }

    /// <summary>L� o movimento atrav�s das teclas WASD e normaliza o vetor para evitar maior velocidade na diagonal.</summary>
    private void ReadMovementInput()
    {
        moveInput = Inputs.Gameplay.Move.ReadValue<Vector2>();
    }

    /// <summary>Utiliza o movimento do rato para rodar horizontalmente a c�psula e controlar a inclina��o vertical da c�mara.</summary>
    private void HandleLook()
    {
        if (playerCamera == null)
            return;

        Vector2 mouseDelta = Inputs.Gameplay.Look.ReadValue<Vector2>();

        pendingYaw += mouseDelta.x * mouseSensitivity;

        cameraPitch -= mouseDelta.y * mouseSensitivity;
        cameraPitch = Mathf.Clamp(cameraPitch, -maxLookAngle, maxLookAngle);

        playerCamera.transform.localRotation = Quaternion.Euler(cameraPitch, 0f, 0f);
    }

    // Camera
    public void SetPlayerCameraActive(bool active)
    {
        playerCamera.enabled = active;
    }

    private void HandleDebugInput()
    {
        if (Keyboard.current == null)
            return;

        if (Inputs.Debug.ToggleBody.WasPressedThisFrame())
        {
            showLocalBody = !showLocalBody;
            UpdateBodyVisibility();
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD

        if (gameplayInputEnabled &&
            currentlyHeldItem is DrinkContainer container)
        {
            if (Inputs.Debug.DebugF6.WasPressedThisFrame())
            {
                container.RequestDebugSetDirtyRpc(true);
            }

            if (Inputs.Debug.DebugF7.WasPressedThisFrame())
            {
                container.RequestDebugSetDirtyRpc(false);
            }
        }

#endif
    }

    private void UpdateBodyVisibility()
    {
        if (bodyRenderer == null)
            return;

        bodyRenderer.enabled = true;

        if (IsOwner && !showLocalBody)
        {
            bodyRenderer.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
        }
        else
        {
            bodyRenderer.shadowCastingMode = ShadowCastingMode.On;
        }
    }

    public void SetGameplayInputEnabled(bool enabled)
    {
        gameplayInputEnabled = enabled;

        if (!enabled)
        {
            moveInput = Vector2.zero;
            pendingYaw = 0f;
            currentShelfSection = null;
            currentStationSlot = null;
            shelfPreview.Hide();
            SetRestrictedAction(false);
            ClearCurrentInteractable();
        }

        if (IsSpawned && IsOwner)
            SetCursorLocked(enabled);
        
        if(IsSpawned && IsOwner && GameInputManager.Instance != null)
        {
            GameInputManager.Instance.SetGameplayEnabled(enabled);
        }
    }

    public void RegisterExternalPanel(System.Action closeAction)
    {
        if(!IsOwner || pauseMenu == null)
            return;
        
        pauseMenu.RegisterExternalPanel(this, closeAction);
    }

    public void UnregisterExternalPanel()
    {
        if(!IsOwner || pauseMenu == null)
            return;
        
        pauseMenu.UnregisterExternalPanel(this);
    }

    private void SetCursorLocked(bool locked)
    {
        Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible = !locked;
    }

    private void OnDisable()
    {
        shelfPreview.Hide();
        currentShelfSection = null;
        currentStationSlot = null;
        currentPeanutsStation = null;
        SetRestrictedAction(false);

        if (IsOwner)
            SetCursorLocked(false);
    }

    public override void OnDestroy()
    {
        shelfPreview.Dispose();
        base.OnDestroy();
    }

    // Interaction
    private void HandleInteractionDetection()
    {
        if(playerCamera == null) return;

        Ray ray = new Ray(playerCamera.transform.position, playerCamera.transform.forward);
        if (Physics.Raycast(ray, out RaycastHit hit, interactRange, interactableLayer, QueryTriggerInteraction.Ignore))
        {
            currentShelfSection = ResolveShelfSection(hit.collider);
            currentStationSlot = ResolveStationSlot(hit.collider);
            currentPeanutsStation = ResolvePeanutsStation(hit.collider);

            if (HasHeldItem && currentShelfSection != null)
            {
                if (currentlyHeldItem is Package heldPackage)
                {
                    if (currentShelfSection.TryGetUnpackPreviewPose(
                        heldPackage,
                        out GameObject itemPrefab,
                        out Vector3 ghostPos,
                        out Quaternion ghostRot))
                    {
                        SetRestrictedAction(false);
                        shelfPreview.Show(itemPrefab, ghostPos, ghostRot);
                    }
                    else
                    {
                        shelfPreview.Hide();
                        SetRestrictedAction(true);
                    }
                }
                else if (currentShelfSection.TryGetNextSlotPose(currentlyHeldItem, out Vector3 ghostPos, out Quaternion ghostRot))
                {
                    SetRestrictedAction(false);
                    shelfPreview.Show(currentlyHeldItem, ghostPos, ghostRot);
                }
                else
                {
                    shelfPreview.Hide();
                    SetRestrictedAction(true);
                }
            }
            else if (HasHeldItem && currentStationSlot != null)
            {
                if (currentStationSlot.TryGetInstallPreviewPose(currentlyHeldItem, out Vector3 ghostPos, out Quaternion ghostRot))
                {
                    SetRestrictedAction(false);
                    shelfPreview.Show(currentlyHeldItem, ghostPos, ghostRot);
                }
                else
                {
                    shelfPreview.Hide();
                    SetRestrictedAction(true);
                }
            }
            else if (HasHeldItem && currentPeanutsStation != null)
            {
                if (currentPeanutsStation.TryGetBowlPlacementPose(currentlyHeldItem, out Vector3 ghostPos, out Quaternion ghostRot))
                {
                    SetRestrictedAction(false);
                    shelfPreview.Show(currentlyHeldItem, ghostPos, ghostRot);
                }
                else
                {
                    shelfPreview.Hide();
                    SetRestrictedAction(true);
                }
            }
            else if (HasHeldItem && hit.collider.GetComponentInParent<TrashCan>() is TrashCan aimedTrash)
            {
                shelfPreview.Hide();
                SetRestrictedAction(!aimedTrash.CanDispose(currentlyHeldItem));
            }
            else
            {
                shelfPreview.Hide();
                SetRestrictedAction(false);
            }

            Interactable interactable = hit.collider.GetComponentInParent<Interactable>();

            if (interactable != null)
            {
                if (currentInteractable != interactable)
                {
                    ClearCurrentInteractable();
                    currentInteractable = interactable;
                    currentInteractable.OnFocusEnter();
                }
                return;
            }

            ClearCurrentInteractable();
            return;
        }

        currentShelfSection = null;
        currentStationSlot = null;
        currentPeanutsStation = null;
        shelfPreview.Hide();
        SetRestrictedAction(false);
        ClearCurrentInteractable();
    }

    private void SetRestrictedAction(bool restricted)
    {
        if (isRestrictedAction == restricted)
            return;

        isRestrictedAction = restricted;
        RestrictedActionChanged?.Invoke(restricted);
    }

    private static ShelfSection ResolveShelfSection(Collider hitCollider)
    {
        if (hitCollider == null)
            return null;

        ShelfSection directSection = hitCollider.GetComponentInParent<ShelfSection>();
        if (directSection != null)
            return directSection;

        PickupItem hitItem = hitCollider.GetComponentInParent<PickupItem>();
        if (hitItem != null && hitItem.IsSpawned)
            return ShelfSection.FindSectionContaining(hitItem);

        return null;
    }

    private static StationIngredientSlot ResolveStationSlot(Collider hitCollider)
    {
        if (hitCollider == null)
            return null;

        StationIngredientSlot directSlot = hitCollider.GetComponentInParent<StationIngredientSlot>();
        if (directSlot != null)
            return directSlot;

        PickupItem hitItem = hitCollider.GetComponentInParent<PickupItem>();
        if (hitItem != null && hitItem.IsSpawned)
            return StationIngredientSlot.FindSlotContaining(hitItem);

        return null;
    }

    private static PeanutsStation ResolvePeanutsStation(Collider hitCollider)
    {
        if (hitCollider == null)
            return null;

        PeanutsStation direct = hitCollider.GetComponentInParent<PeanutsStation>();
        if (direct != null)
            return direct;

        NetworkObject netObj = hitCollider.GetComponentInParent<NetworkObject>();
        if (netObj != null)
            return netObj.GetComponentInChildren<PeanutsStation>();

        return hitCollider.GetComponentInChildren<PeanutsStation>();
    }

    private void HandleInteractionInput()
    {
        // Customer order interactions.
        if (currentInteractable != null)
        {
            CustomerNPC customer =
                currentInteractable.GetComponentInParent<CustomerNPC>();

            if (customer != null)
            {
                // Left click: advance the order.
                if (Inputs.Shelf.AdvanceOrder.WasPressedThisFrame())
                {
                    customer.RequestAdvanceOrder(this);
                    return;
                }

                // Right click: cancel the order.
                if (Inputs.Shelf.CancelOrder.WasPressedThisFrame())
                {
                    customer.RequestCancelOrder(this);
                    return;
                }
            }
        }

        // Left click while holding a Package aimed at a ShelfSection: unpack 1 item onto the shelf.
        if (GameInputManager.Instance != null &&
            GameInputManager.Instance.Actions.Shelf.AdvanceOrder.WasPressedThisFrame() &&
            HasHeldItem &&
            currentlyHeldItem is Package heldPackage &&
            currentShelfSection != null)
        {
            if (currentShelfSection.CanUnpackPackage(heldPackage))
            {
                currentShelfSection.RequestUnpackOne(this);
            }
            return;
        }

        if (GameInputManager.Instance.Actions.Gameplay.Interact.WasPressedThisFrame())
        {
            if (HasHeldItem)
            {
                Ray ray = new Ray(playerCamera.transform.position, playerCamera.transform.forward);
                bool hasHit = Physics.Raycast(ray, out RaycastHit hit, interactRange, interactableLayer, QueryTriggerInteraction.Ignore);

                // If aiming at a shelf section (or an item already on it), store singular item if allowed or cancel.
                ShelfSection targetShelf = hasHit ? ResolveShelfSection(hit.collider) : null;
                if (targetShelf != null)
                {
                    if (currentlyHeldItem is not Package && targetShelf.CanAcceptItem(currentlyHeldItem))
                    {
                        targetShelf.RequestStoreHeldItem(this);
                        shelfPreview.Hide();
                    }
                    return;
                }

                // Station restock slot
                StationIngredientSlot targetSlot = hasHit ? ResolveStationSlot(hit.collider) : null;
                if (targetSlot != null)
                {
                    if (targetSlot.CanAcceptItem(currentlyHeldItem))
                    {
                        targetSlot.RequestInstallHeldItem(this);
                        shelfPreview.Hide();
                    }
                    return;
                }

                // Peanuts station bowl placement
                PeanutsStation targetPeanuts = hasHit ? ResolvePeanutsStation(hit.collider) : null;
                if (targetPeanuts != null)
                {
                    if (targetPeanuts.CanAcceptBowl(currentlyHeldItem))
                    {
                        targetPeanuts.RequestPlaceBowl(this);
                        shelfPreview.Hide();
                    }
                    return;
                }

                // If aiming at a TrashCan while holding an item, recycle if eligible or cancel.
                TrashCan targetTrash = hasHit ? hit.collider.GetComponentInParent<TrashCan>() : null;
                if (targetTrash != null)
                {
                    if (targetTrash.CanDispose(currentlyHeldItem))
                    {
                        targetTrash.RequestDisposeHeldItem(this);
                        SetRestrictedAction(false);
                    }
                    return;
                }

                // Normal drop/place on raycast location.
                Vector3 dropPosition;
                Quaternion dropRotation = Quaternion.Euler(0f, transform.eulerAngles.y + 180f, 0f);

                if (hasHit)
                {
                    float bottomOffset = GetHeldItemBottomOffset(currentlyHeldItem);
                    float clearance = hit.rigidbody != null ? 0.04f : 0.02f;
                    dropPosition = hit.point + Vector3.up * (bottomOffset + clearance);

                    // Push slightly away from vertical walls/sides to avoid clipping into the hit collider.
                    if (hit.normal.y < 0.5f)
                        dropPosition += hit.normal * 0.15f;
                }
                else
                {
                    dropPosition = playerCamera.transform.position + playerCamera.transform.forward * (interactRange * 0.7f);
                }
                currentlyHeldItem.RequestPlace(dropPosition, dropRotation);
                return;
            }

            if (currentInteractable is PickupItem && currentInteractable.CanInteract(this))
            {
                currentInteractable.Interact(this);
                return;
            }

            if (currentStationSlot != null && currentStationSlot.HasInstalledContainer)
            {
                currentStationSlot.RequestRemoveInstalledItem(this);
                return;
            }

            if (currentInteractable != null && currentInteractable.CanInteract(this))
            {
                currentInteractable.Interact(this);
                return;
            }

            if (currentShelfSection != null && !currentShelfSection.IsEmpty)
            {
                currentShelfSection.RequestTakeItem(this);
            }
        }
    }

    private static float GetHeldItemBottomOffset(PickupItem item)
    {
        if (item == null)
            return 0f;

        Renderer[] renderers = item.GetComponentsInChildren<Renderer>(false);
        Bounds combinedBounds = default;
        bool hasBounds = false;

        for (int i = 0; i < renderers.Length; i++)
        {
            Renderer r = renderers[i];
            if (r == null || !r.enabled)
                continue;

            if (!hasBounds)
            {
                combinedBounds = r.bounds;
                hasBounds = true;
            }
            else
            {
                combinedBounds.Encapsulate(r.bounds);
            }
        }

        if (!hasBounds)
            return 0.005f;

        return Mathf.Max(0f, item.transform.position.y - combinedBounds.min.y);
    }

    private void ClearCurrentInteractable()
    {
        if (currentInteractable != null)
        {
            currentInteractable.OnFocusExit();
            currentInteractable = null;
        }
    }

    // Interact: Scene View
    private void OnDrawGizmosSelected()
    {
        if (playerCamera != null)
        {
            Gizmos.color = Color.cyan;
            Gizmos.DrawRay(playerCamera.transform.position, playerCamera.transform.forward * interactRange);
        }
    }
}
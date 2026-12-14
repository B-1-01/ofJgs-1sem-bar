using UnityEngine;
using TMPro;
using UnityEngine.InputSystem;

public class PlayerHUD : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private GameObject crosshair;
    [SerializeField] private TMP_Text interactionText;

    private FPSPlayerController localPlayer;

    public void RegisterLocalPlayer(FPSPlayerController player)
    {
        if(player == null || !player.IsOwner)
            return;
        
        localPlayer = player;
    }

    public void UnregisterLocalPlayer(FPSPlayerController player)
    {
        if(localPlayer == player)
            localPlayer = null;
    }

    private void Update()
    {
        bool fpsActive = localPlayer != null && localPlayer.IsSpawned && localPlayer.GameplayInputEnabled && Cursor.lockState == CursorLockMode.Locked;

        if(crosshair != null)
            crosshair.SetActive(fpsActive);
        
        UpdateInteractionText(fpsActive);
    }

    private void UpdateInteractionText(bool fpsActive)
    {
        if(interactionText == null)
            return;
        
        Interactable target = fpsActive ? localPlayer.CurrentInteractable : null;
        bool canInteract = target != null && target.CanInteract(localPlayer);
        interactionText.gameObject.SetActive(canInteract);

        
        if(!canInteract || GameInputManager.Instance == null)
            return;
            
        BarKeepInputActions inputs = GameInputManager.Instance.Actions;

        CustomerNPC customer = target.GetComponentInParent<CustomerNPC>();

        if(customer != null)
        {
            string advanceKey = inputs.Shelf.AdvanceOrder.GetBindingDisplayString();
            string cancelKey = inputs.Shelf.CancelOrder.GetBindingDisplayString();

            switch (customer.CurrentOrderStatus)
            {
                case OrderStatus.Pending: interactionText.SetText($"[{advanceKey}] Accept Order\n" + $"[{cancelKey}] Cancel Order");
                    break;

                case OrderStatus.InPreparation: interactionText.SetText($"[{advanceKey}] Deliver Drink\n" + $"[{cancelKey}] Cancel Order");
                    break;

                default: interactionText.gameObject.SetActive(false);
                    break;
            }

            return;
        }

        string key = inputs.Gameplay.Interact.GetBindingDisplayString();
        interactionText.SetText($"[{key}] {target.ObjectName}");
    }

}

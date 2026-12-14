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

        if(canInteract)
        {
            if(GameInputManager.Instance == null)
                return;
            
            string key = GameInputManager.Instance.Actions.Gameplay.Interact.GetBindingDisplayString();
            interactionText.SetText($"[{key}] {target.ObjectName}");
        }
    }

}

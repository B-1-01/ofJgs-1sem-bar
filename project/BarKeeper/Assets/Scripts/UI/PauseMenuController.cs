using System;
using UnityEngine;
using UnityEngine.InputSystem;

public class PauseMenuController : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private GameObject menuPanel;

    [Header("Settings")]
    [SerializeField] private bool startWithMenuOpen = true;

    private FPSPlayerController playerController;
    private Action closeActivePanel;

    public bool IsOpen { get; private set; }

    private void Start()
    {
        SetMenuOpen(startWithMenuOpen);
    }

    private void Update()
    {
        if (Keyboard.current == null)
            return;

        bool escapePressed = Keyboard.current.escapeKey.wasPressedThisFrame;

#if UNITY_EDITOR
        escapePressed |= Keyboard.current.pKey.wasPressedThisFrame;
#endif

        if (!escapePressed)
            return;
        
        if(closeActivePanel != null)
        {
            Action closeAction = closeActivePanel;
            closeAction.Invoke();
            return;
        }

        if(!IsOpen && playerController != null && !playerController.GameplayInputEnabled)
        {
            return;
        }

        ToggleMenu();
    }

    public void RegisterLocalPlayer(FPSPlayerController player)
    {
        playerController = player;
        playerController.SetGameplayInputEnabled(!IsOpen);
    }

    public void UnregisterLocalPlayer(FPSPlayerController player)
    {
        if (playerController == player)
        {
            closeActivePanel = null;
            playerController = null;
        }  
    }

    public void ToggleMenu()
    {
        SetMenuOpen(!IsOpen);
    }

    public void SetMenuOpen(bool open)
    {
        if(!IsOpen && playerController != null && !playerController.GameplayInputEnabled)
        {
            return;
        }

        IsOpen = open;

        if (menuPanel != null)
            menuPanel.SetActive(open);

        if (playerController != null)
        {
            playerController.SetGameplayInputEnabled(!open);
        }
        else
        {
            Cursor.lockState = open ? CursorLockMode.None : CursorLockMode.Locked;
            Cursor.visible = open;
        }
    }

    public void RegisterExternalPanel(FPSPlayerController player, Action closeAction)
    {
        if(playerController != player)
            return;
        
        closeActivePanel = closeAction;
    }

    public void UnregisterExternalPanel(FPSPlayerController player)
    {
        if(playerController != player)
            return;
        
        closeActivePanel = null;
    }
}

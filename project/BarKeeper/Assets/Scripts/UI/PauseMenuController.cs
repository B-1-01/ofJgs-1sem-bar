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
        if (GameInputManager.Instance == null)
            return;
        
        BarKeepInputActions inputs = GameInputManager.Instance.Actions;

        bool escapePressed = inputs.Global.Pause.WasPressedThisFrame();

#if UNITY_EDITOR
        escapePressed |= inputs.Debug.EditorPause.WasPressedThisFrame();
#endif

        if (!escapePressed)
            return;
        
        if(closeActivePanel != null)
        {
            Action closeAction = closeActivePanel;
            closeAction.Invoke();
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
        if(open && !IsOpen && playerController != null && !playerController.GameplayInputEnabled)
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

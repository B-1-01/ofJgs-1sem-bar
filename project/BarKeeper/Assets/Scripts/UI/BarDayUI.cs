using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class BarDayUI : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private BarDayManager dayManager;

    [Header("Panel")]
    [SerializeField] private GameObject dayControlPanel;

    private FPSPlayerController interactingPlayer;

    [SerializeField] private List<TMP_Text> dayText;
    [SerializeField] private List<TMP_Text> timerText;
    [SerializeField] private List<TMP_Text> stateText;
    [SerializeField] private Button StartDayButton;
    [SerializeField] private Button CloseButton;

    private void Start()
    {
        if (dayControlPanel != null)
            dayControlPanel.SetActive(false);
    }

    private void Update()
    {
        if (dayManager == null || !dayManager.IsSpawned)
        {
            return;
        }

        if(dayText != null)
        {
            foreach(TMP_Text text in dayText)
            {
                text.SetText("DAY {0}", dayManager.CurrentDay);
            }
            
        }

        if(StartDayButton != null)
        {
            StartDayButton.interactable = dayManager.CurrentState == BarDayState.Preparation;
        }

        UpdateUI();
    }

    private void UpdateUI()
    {
        if (dayManager == null)
        {
            return;
        }

        switch (dayManager.CurrentState)
        {
            case BarDayState.Preparation:
                if(timerText != null)
                {
                    foreach(TMP_Text text in timerText)
                    {
                        text.SetText("--:--");
                    }
                }

                if(stateText != null)
                {
                    foreach(TMP_Text text in stateText)
                    {
                        text.SetText("PREPARATION");
                    }
                }
                break;

            case BarDayState.Open:
                if(timerText != null)
                {
                    foreach(TMP_Text text in timerText)
                    {
                        text.SetText(FormatTime(dayManager.TimeRemaining));
                    }
                }

                if(stateText != null)
                {
                    foreach(TMP_Text text in stateText)
                    {
                        text.SetText("BAR OPEN");
                    }
                }
                break;

            case BarDayState.Closing:
                if(timerText != null)
                {
                    foreach(TMP_Text text in timerText)
                    {
                        text.SetText(FormatTime(dayManager.TimeRemaining));
                    }
                }

                if(stateText != null)
                {
                    foreach(TMP_Text text in stateText)
                    {
                        text.SetText("CLOSING");
                    }
                }
                break;

            case BarDayState.DayEnded:
                if(timerText != null)
                {
                    foreach(TMP_Text text in timerText)
                    {
                        text.SetText("00:00");
                    }
                }

                if(stateText != null)
                {
                    foreach(TMP_Text text in stateText)
                    {
                        text.SetText("DAY ENDED");
                    }
                }
                break;
        }
    }

    public void OpenDayControlPanel(FPSPlayerController player)
    {
        if (dayControlPanel == null || player == null)
        {
            return;
        }

        interactingPlayer = player;

        dayControlPanel.SetActive(true);
        interactingPlayer.RegisterExternalPanel(CloseDayControlPanel);
        interactingPlayer.SetGameplayInputEnabled(false);
    }

    public void CloseDayControlPanel()
    {
        if (dayControlPanel == null)
        {
            return;
        }

        dayControlPanel.SetActive(false);

        if (interactingPlayer != null)
        {
            interactingPlayer.UnregisterExternalPanel();
            interactingPlayer.SetGameplayInputEnabled(true);
            interactingPlayer = null;
        }
    }

    public void OnStartDayButtonClicked()
    {
        if(dayManager == null)
        {
            return;
        }

        dayManager.RequestStartDay();

        CloseDayControlPanel();
    }

    private string FormatTime(float seconds)
    {
        int totalSeconds = Mathf.CeilToInt(seconds);

        int minutes = totalSeconds / 60;
        int remainingSeconds = totalSeconds % 60;

        return $"{minutes:00}:{remainingSeconds:00}";
    }
}

using UnityEngine;

public class CustomerOrdersPanelController : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private GameObject ordersPanel;

    private void Start()
    {
        if(ordersPanel != null)
        {
            ordersPanel.SetActive(false);
        }
    }

    private void Update()
    {
        if(GameInputManager.Instance == null || ordersPanel == null)
            return;

        bool showOrders = GameInputManager.Instance.Actions.Global.ShowOrders.IsPressed();

        if(ordersPanel.activeSelf != showOrders)
        {
            ordersPanel.SetActive(showOrders);
        }
    }

    public void OnDisable()
    {
        if(ordersPanel != null)
        {
            ordersPanel.SetActive(false);
        }
    }
}

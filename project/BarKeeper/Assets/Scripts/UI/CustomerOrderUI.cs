using UnityEngine;
using TMPro;
using UnityEngine.UI;

public class CustomerOrderUI : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private TMP_Text customerText;
    [SerializeField] private TMP_Text drinkText;
    [SerializeField] private TMP_Text statusText;
    [SerializeField] private TMP_Text patienceText;

    [SerializeField] private Slider patienceSlider;
    [SerializeField] private Image patienceFill;

    [Header("Patience Colors")]
    [SerializeField] private Color normalColor = Color.green;
    [SerializeField] private Color warningColor = Color.yellow;
    [SerializeField] private Color criticalColor = Color.red;

    private CustomerNPC customer;

    public void Initialize(CustomerNPC targetCustomer)
    {
        customer = targetCustomer;

        Refresh();
    }

    public void Refresh()
    {
        if(customer == null || !customer.IsSpawned)
            return;
        
        UpdateCustomerText();
        UpdateDrinkText();
        UpdateStatusText();
        UpdatePatienceText();
    }

    private void UpdateCustomerText()
    {
        if(customerText == null)
            return;
        
        customerText.SetText("Counter {0} | Customer #{1}", customer.CounterPointIndex + 1, customer.CustomerId);
    }

    private void UpdateDrinkText()
    {
        if(drinkText == null)
            return;

        DrinkRecipeDefinition recipe = customer.GetRecipe();

        drinkText.SetText(recipe != null ? recipe.DisplayName : customer.RecipeId);
    }

    private void UpdateStatusText()
    {
        if(statusText == null)
            return;

        switch (customer.CurrentOrderStatus)
        {
            case OrderStatus.Pending: statusText.SetText("Waiting for service");
            break;

            case OrderStatus.InPreparation: statusText.SetText("In preparation");
            break;

            case OrderStatus.Completed: statusText.SetText("Completed");
            break;

            case OrderStatus.Cancelled: statusText.SetText("Cancelled");
            break;

            case OrderStatus.Rejected: statusText.SetText("Rejected");
            break;
        }
    }

    private void UpdatePatienceText()
    {
        float remaining = customer.PatienceRemaining;
        float duration = customer.PatienceDuration;

        float percentage = duration > 0f ? Mathf.Clamp01(remaining / duration) : 0f;

        if(patienceText != null)
        {
            patienceText.SetText(duration > 0f ? FormatTime(remaining): "--:--");
        }

        if(patienceSlider != null)
        {
            patienceSlider.SetValueWithoutNotify(percentage);
        }

        if(patienceFill != null)
        {
            if(percentage <= 0.1f)
                patienceFill.color = criticalColor;
            else if(percentage <= 0.5f)
                patienceFill.color = warningColor;
            else
                patienceFill.color = normalColor;
        }
    }

    private string FormatTime(float time)
    {
        int totalSeconds = Mathf.CeilToInt(Mathf.Max(0f, time));
        int minutes = totalSeconds/60;
        int seconds = totalSeconds%60;
        return $"{minutes:00}:{seconds:00}";
    }
}

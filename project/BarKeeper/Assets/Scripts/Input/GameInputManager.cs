using UnityEngine;

public class GameInputManager : MonoBehaviour
{
    public static GameInputManager Instance{get; private set;}
    public BarKeepInputActions Actions{get; private set;}

    private void Awake()
    {
        if(Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;

        Actions = new BarKeepInputActions();
        Actions.Global.Enable();
        Actions.Debug.Enable();
    }

    public void SetGameplayEnabled(bool enabled)
    {
        if (enabled)
        {
            Actions.Gameplay.Enable();
            Actions.Shelf.Enable();
        }
        else
        {
            Actions.Gameplay.Disable();
            Actions.Shelf.Disable();
        }
            
    }

    public void EnableBeerInputs()
    {
        Actions.Gameplay.Disable();
        Actions.Shelf.Disable();
        Actions.Cocktail.Disable();

        Actions.Station.Enable();
        Actions.Beer.Enable();
    }

    public void EnableCocktailInputs()
    {
        Actions.Gameplay.Disable();
        Actions.Shelf.Disable();
        Actions.Beer.Disable();

        Actions.Station.Enable();
        Actions.Cocktail.Enable();
    }

    public void DisableStationInputs()
    {
        Actions.Station.Disable();
        Actions.Beer.Disable();
        Actions.Cocktail.Disable();
    }

    private void OnDestroy()
    {
        if(Instance != this)
            return;
        
        Actions?.Dispose();

        Instance = null;
    }
}

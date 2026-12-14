using UnityEngine;
using TMPro;

public class MinigameHUD : MonoBehaviour
{
    [Header("Beer HUD")]
    [SerializeField] private GameObject beerPanel;
    [SerializeField] private TMP_Text beerVolumeText;
    [SerializeField] private TMP_Text foamText;

    [Header("Cocktail HUD")]
    [SerializeField] private GameObject cocktailPanel;
    [SerializeField] private TMP_Text cocktailVolumeText;

    private Station activeStation;

    public void SetActiveStation(Station station)
    {
        activeStation = station;
    }

    public void ClearActiveStation(Station station)
    {
        if(activeStation == station)
            activeStation = null;
    }

    private void Update()
    {
        bool stationActive = activeStation != null && activeStation.IsUsingStationLocally;
        BeerTapStation beerStation = stationActive ? activeStation as BeerTapStation : null;
        CocktailPrepStation cocktailStation = stationActive ? activeStation as CocktailPrepStation : null;

        if(beerPanel != null)
            beerPanel.SetActive(beerStation != null);
        
        if(cocktailPanel != null)
            cocktailPanel.SetActive(cocktailStation != null);
        
        if(beerStation != null)
            UpdateBeerHUD(beerStation);
        
        if(cocktailStation != null)
            UpdateCocktailHUD(cocktailStation);
    }

    private void UpdateBeerHUD(BeerTapStation station)
    {
        DrinkContainer glass = station.CurrentGlass;
        if(beerVolumeText != null)
        {
            if(glass != null)
            {
                beerVolumeText.SetText("{0:0} / {1:0} ml", glass.TotalVolume, glass.MaxCapacityMl);

            }
            else
            {
                beerVolumeText.SetText("-- / -- ml");
            }
        }

        if(foamText != null)
        {
            foamText.SetText("Foam: {0:0} ml", glass != null ? glass.FoamAmount : 0f);
        }
    }

    private void UpdateCocktailHUD(CocktailPrepStation station)
    {
        DrinkContainer glass = station.CurrentGlass;

        if(cocktailVolumeText != null)
        {
            if(glass != null)
            {
                cocktailVolumeText.SetText("{0:0} / {1:0} ml", glass.TotalVolume, glass.MaxCapacityMl);
            }
            else
            {
                cocktailVolumeText.SetText("-- / -- ml");
            }
        }
    }
}

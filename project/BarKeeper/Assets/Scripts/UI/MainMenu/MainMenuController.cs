using System.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;
using TMPro;

public class MainMenuController : MonoBehaviour
{
    [Header("Menu Panels")]
    [SerializeField] private GameObject mainMenuPanel;
    [SerializeField] private GameObject lobbyPanel;

    [Header("Lobby")]
    [SerializeField] private TMP_InputField lobbyIdInput;
    [SerializeField] private TMP_Text statusText;

    [Header("Scene Configuration")]
#if UNITY_EDITOR
    [SerializeField] private UnityEditor.SceneAsset gameplayScene;
#endif

    [SerializeField, HideInInspector]
    private string gameplayScenePath;

    private bool isLoading;

#if UNITY_EDITOR
    private void OnValidate()
    {
        gameplayScenePath = gameplayScene != null ? UnityEditor.AssetDatabase.GetAssetPath(gameplayScene) : "";
    }
#endif

    private void Start()
    {
        ShowMainMenu();
    }

    //apresenta o menu principal
    public void ShowMainMenu()
    {
        if (isLoading)
            return;

        mainMenuPanel.SetActive(true);
        lobbyPanel.SetActive(false);
    }

    //apresenta o menu de create e join lobby
    public void ShowLobbyMenu()
    {
        if (isLoading)
            return;

        mainMenuPanel.SetActive(false);
        lobbyPanel.SetActive(true);

        statusText.text = "";
    }

    public void CreateLobby()
    {
        LoadGameplay(true, "");
    }

    public void JoinLobby()
    {
        string lobbyId = lobbyIdInput.text.Trim();
        if (string.IsNullOrEmpty(lobbyId))
        {
            statusText.text = "Please enter a Lobby ID.";
            return;
        }

        LoadGameplay(false, lobbyId);
    }

    private void LoadGameplay(bool createLobby, string lobbyId)
    {
        if (isLoading)
            return;

        int sceneIndex = SceneUtility.GetBuildIndexByScenePath(gameplayScenePath);

        if (sceneIndex < 0)
        {
            statusText.text = "Invalid gameplay scene.";
            return;
        }

        isLoading = true;
        statusText.text = "Loading...";

        //mantem o controlador ativo durante a transição
        DontDestroyOnLoad(gameObject);

        StartCoroutine(ConnectToLobby(sceneIndex, createLobby, lobbyId));
    }

    private IEnumerator ConnectToLobby(int sceneIndex, bool createLobby, string lobbyId)
    {
        yield return SceneManager.LoadSceneAsync(sceneIndex, LoadSceneMode.Single);

        //aguarda pelo inicialização dos componentes da cena
        yield return null;

        EOSLoginManager loginManager = FindFirstObjectByType<EOSLoginManager>();

        EOSLobbyManager lobbyManager = FindFirstObjectByType<EOSLobbyManager>();

        if (loginManager == null || lobbyManager == null)
        {
            Debug.LogError("EOS managers not found.");
            Destroy(gameObject);
            yield break;
        }

        float timeout = Time.realtimeSinceStartup + 30f;

        //aguardar pela autenticação EOS
        while (!loginManager.IsLoggedIn && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        if (!loginManager.IsLoggedIn)
        {
            Debug.LogError("EOS login timed out.");
            Destroy(gameObject);
            yield break;
        }

        //reutiliza a logica de multiplayer existente
        if (createLobby)
            lobbyManager.CreateLobby();
        else
            lobbyManager.JoinLobby(lobbyId);

        Destroy(gameObject);
    }

    //encerra o jogo
    public void QuitGame()
    {
        Application.Quit();
    }
}

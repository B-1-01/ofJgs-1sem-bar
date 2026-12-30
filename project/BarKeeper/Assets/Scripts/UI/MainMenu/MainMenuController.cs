using System.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;
using TMPro;
using Epic.OnlineServices;
using Epic.OnlineServices.Lobby;
using PlayEveryWare.EpicOnlineServices;

public class MainMenuController : MonoBehaviour
{
    [Header("Menu Panels")]
    [SerializeField] private GameObject mainMenuPanel;
    [SerializeField] private GameObject lobbyPanel;

    [Header("Lobby")]
    [SerializeField] private TMP_InputField lobbyIdInput;
    [SerializeField] private TMP_Text statusText;
    [SerializeField] private EOSLoginManager menuLoginManager;

    [Header("Scene Configuration")]
#if UNITY_EDITOR
    [SerializeField] private UnityEditor.SceneAsset gameplayScene;
#endif

    [SerializeField, HideInInspector]
    private string gameplayScenePath;

    private bool isLoading;
    private bool isValidating;

    private int menuSceneIndex;

    private static bool returnToLobby;
    private static string previousLobbyId;
    private static string connectionError;

#if UNITY_EDITOR
    //guarda o caminho da cena no inspector
    private void OnValidate()
    {
        gameplayScenePath = gameplayScene != null ? UnityEditor.AssetDatabase.GetAssetPath(gameplayScene) : "";
    }
#endif

    private void Start()
    {
        menuSceneIndex = gameObject.scene.buildIndex;

        //recuperar o menu após uma falha de ligação
        if (returnToLobby)
        {
            returnToLobby = false;

            ShowLobbyMenu();

            lobbyIdInput.text = previousLobbyId;
            statusText.text = connectionError;

            previousLobbyId = "";
            connectionError = "";
        }
        else
        {
            ShowMainMenu();
        }
    }

    //apresenta o menu principal
    public void ShowMainMenu()
    {
        if (isLoading || isValidating)
            return;

        mainMenuPanel.SetActive(true);
        lobbyPanel.SetActive(false);
    }

    //apresenta o menu de create e join lobby
    public void ShowLobbyMenu()
    {
        if (isLoading || isValidating)
            return;

        mainMenuPanel.SetActive(false);
        lobbyPanel.SetActive(true);

        statusText.text = "";
    }

    public void CreateLobby()
    {
        if (isLoading || isValidating)
            return;

        LoadGameplay(true, "");
    }

    public void JoinLobby()
    {
        if (isLoading || isValidating)
            return;

        string lobbyId = lobbyIdInput.text.Trim();

        if (string.IsNullOrEmpty(lobbyId))
        {
            statusText.text = "Please enter a Lobby ID.";
            return;
        }

        StartCoroutine(ValidateLobby(lobbyId));
    }

    //verifica se o lobby existe antes de carregar a cena
    private IEnumerator ValidateLobby(string lobbyId)
    {
        isValidating = true;
        statusText.text = "Connecting to EOS...";

        if (menuLoginManager == null)
        {
            ValidationFailed("EOS Login Manager not found.");
            yield break;
        }

        float timeout = Time.realtimeSinceStartup + 30f;

        //aguarda pela autenticação EOS
        while (!menuLoginManager.IsLoggedIn && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        if (!menuLoginManager.IsLoggedIn)
        {
            ValidationFailed("EOS login timed out. Try again.");
            yield break;
        }

        if (EOSManager.Instance == null)
        {
            ValidationFailed("EOS Manager not found.");
            yield break;
        }

        var platform = EOSManager.Instance.GetEOSPlatformInterface();

        if (platform == null)
        {
            ValidationFailed("EOS platform unavailable.");
            yield break;
        }

        var lobbyInterface = platform.GetLobbyInterface();

        if (lobbyInterface == null)
        {
            ValidationFailed("EOS lobby service unavailable.");
            yield break;
        }

        statusText.text = "Searching for lobby...";

        //criar uma pesquisa de lobby
        var searchOptions = new CreateLobbySearchOptions { MaxResults = 1 };

        Result Result = lobbyInterface.CreateLobbySearch(ref searchOptions, out LobbySearch search);

        if (Result != Result.Success || search == null)
        {
            ValidationFailed("Unable to search for lobby.");
            yield break;
        }

        //limita a pesquisa ao ID introduzido
        var lobbyIdOptions = new LobbySearchSetLobbyIdOptions { LobbyId = lobbyId };

        Result = search.SetLobbyId(ref lobbyIdOptions);

        if (Result != Result.Success)
        {
            search.Release();
            ValidationFailed("Invalid Lobby ID.");
            yield break;
        }

        var findOptions = new LobbySearchFindOptions { LocalUserId = menuLoginManager.LocalUserId };

        //executa a pesquisa e verifica o resultado
        search.Find(ref findOptions, null, (ref LobbySearchFindCallbackInfo data) =>
        {
            var countOptions = new LobbySearchGetSearchResultCountOptions();

            bool lobbyFound = data.ResultCode == Result.Success && search.GetSearchResultCount(ref countOptions) > 0;

            search.Release();

            if (this == null)
                return;

            if (!lobbyFound)
            {
                if (data.ResultCode == Result.Success || data.ResultCode == Result.NotFound)
                {
                    ValidationFailed("Lobby not found. Try again.");
                }
                else
                {
                    ValidationFailed($"Lobby search failed: {data.ResultCode}");
                }

                return;
            }

            //carregar a cena se o lobby existir
            isValidating = false;
            LoadGameplay(false, lobbyId);
        });
    }

    //apresenta o erro e permite uma nova tentativa
    private void ValidationFailed(string message)
    {
        isValidating = false;
        statusText.text = message;
    }

    private void LoadGameplay(bool createLobby, string lobbyId)
    {
        if (isLoading || isValidating)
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
        EOSNetworkBridge networkBridge = FindFirstObjectByType<EOSNetworkBridge>();

        if (loginManager == null || lobbyManager == null || networkBridge == null)
        {
            yield return ReturnToLobbyMenu(lobbyId, "EOS managers not found.");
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
            yield return ReturnToLobbyMenu(lobbyId, "EOS login timed out. Try again.");
            yield break;
        }

        bool connectionFailed = false;
        bool connectionStarted = false;

        void OnConnectionFailed(string reason)
        {
            connectionFailed = true;
        }

        void OnStateChanged(EOSNetworkBridge.ConnectionState state, string message)
        {
            if (state == EOSNetworkBridge.ConnectionState.Connecting)
                connectionStarted = true;

            if (connectionStarted && state == EOSNetworkBridge.ConnectionState.Disconnected)
                connectionFailed = true;
        }

        //acompanha o estado da ligação inicial
        networkBridge.ConnectionFailed += OnConnectionFailed;
        networkBridge.StateChanged += OnStateChanged;

        //reutiliza a logica de multiplayer existente
        if (createLobby)
            lobbyManager.CreateLobby();
        else
            lobbyManager.JoinLobby(lobbyId);

        timeout = Time.realtimeSinceStartup + 10f;

        while (!connectionFailed && networkBridge.State != EOSNetworkBridge.ConnectionState.Connected && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        networkBridge.ConnectionFailed -= OnConnectionFailed;
        networkBridge.StateChanged -= OnStateChanged;

        //termina o controlador se a ligação for sucedida
        if (!connectionFailed && networkBridge.State == EOSNetworkBridge.ConnectionState.Connected)
        {
            Destroy(gameObject);
            yield break;
        }

        //aguarda pela limpeza da sessão
        if (lobbyManager.IsInLobby)
            lobbyManager.LeaveLobby();

        networkBridge.Shutdown();

        timeout = Time.realtimeSinceStartup + 15f;

        while ((lobbyManager.IsInLobby || networkBridge.State != EOSNetworkBridge.ConnectionState.Disconnected) && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        if (lobbyManager.IsInLobby || networkBridge.State != EOSNetworkBridge.ConnectionState.Disconnected)
        {
            Debug.LogError("Session cleanup failed.");
            Destroy(gameObject);
            yield break;
        }

        yield return ReturnToLobbyMenu(lobbyId, "Connection failed. Please try again. :)");
    }

    //regressa ao menu e recupera o ID introduzido
    private IEnumerator ReturnToLobbyMenu(string lobbyId, string message)
    {
        returnToLobby = true;
        previousLobbyId = lobbyId;
        connectionError = message;

        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;

        yield return SceneManager.LoadSceneAsync(menuSceneIndex, LoadSceneMode.Single);

        Destroy(gameObject);
    }

    //encerra o jogo
    public void QuitGame()
    {
        Application.Quit();
    }
}

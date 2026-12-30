#if UNITY_EDITOR
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

//testes automáticos ao sistema de interação
public class InteractionTests
{
    private GameObject inputManagerObject;
    private GameObject networkManagerObject;
    private GameObject interactableObject;
    private NetworkManager networkManager;
    private NetworkObject player;
    private Camera playerCamera;
    private GameObject wall;

    //prepara uma sessão local antes de cada teste
    [UnitySetUp]
    public IEnumerator SetUp()
    {
        Assert.IsNull(NetworkManager.Singleton);

        //carrega o prefab original do player
        GameObject playerPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/Player.prefab");

        Assert.IsNotNull(playerPrefab);

        //cria o input manager
        MonoScript inputManagerScript = AssetDatabase.LoadAssetAtPath<MonoScript>("Assets/Scripts/Input/GameInputManager.cs");

        Assert.IsNotNull(inputManagerScript);

        inputManagerObject = new GameObject("QA_GameInputManager");
        inputManagerObject.AddComponent(inputManagerScript.GetClass());

        //cria o network manager
        networkManagerObject = new GameObject("QA_NetworkManager");

        UnityTransport transport = networkManagerObject.AddComponent<UnityTransport>();
        transport.SetConnectionData("127.0.0.1", 17777);

        networkManager = networkManagerObject.AddComponent<NetworkManager>();

        networkManager.NetworkConfig = new NetworkConfig
        {
            NetworkTransport = transport,
            PlayerPrefab = playerPrefab,
            EnableSceneManagement = false,
            ConnectionApproval = false
        };

        //inicia o host local
        Assert.IsTrue(networkManager.StartHost());

        //aguarda pelo spawn do player
        float timeout = Time.realtimeSinceStartup + 5f;

        while (networkManager.LocalClient?.PlayerObject == null && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        player = networkManager.LocalClient?.PlayerObject;

        Assert.IsNotNull(player);

        //desativa a gravidade durante os testes
        player.GetComponent<Rigidbody>().useGravity = false;

        playerCamera = player.GetComponentInChildren<Camera>();

        Assert.IsNotNull(playerCamera);
    }

    //verifica se o objeto fica destacado quando o player olha para ele
    [UnityTest]
    public IEnumerator AQA015_Interaction_ShouldHighlightObject()
    {
        Behaviour outline = CreateInteractable();

        yield return null;
        yield return null;

        Assert.IsTrue(outline.enabled, "O objeto não ficou destacado");
    }

    //verifica se o destaque desaparece quando o player desvia a mira
    [UnityTest]
    public IEnumerator AQA016_Interaction_ShouldRemoveHighlight()
    {
        Behaviour outline = CreateInteractable();

        yield return null;
        yield return null;

        Assert.IsTrue(outline.enabled, "O objeto não ficou destacado");

        //roda o player para retirar a mira do objeto
        player.transform.Rotate(0f, 90f, 0f);

        Physics.SyncTransforms();

        yield return null;
        yield return null;

        Assert.IsFalse(outline.enabled, "O objeto continua destacado");
    }

    //verifica se o player não consegue interagir fora do alcance
    [UnityTest]
    public IEnumerator AQA017_Interaction_ShouldRespectRange()
    {
        Behaviour outline = CreateInteractable();

        yield return null;
        yield return null;

        Assert.IsTrue(outline.enabled, "O objeto não ficou destacado");

        //coloca o objeto fora do alcance
        interactableObject.transform.position = playerCamera.transform.position + playerCamera.transform.forward * 6f;

        Physics.SyncTransforms();

        yield return null;
        yield return null;

        Assert.IsFalse(outline.enabled, "O objeto continua destacado fora do alcance");

        yield return VerifyInteractionBlocked();
    }

    //verifica se uma parede impede a interação com o objeto
    [UnityTest]
    public IEnumerator AQA018_Interaction_ShouldRespectObstacles()
    {
        Behaviour outline = CreateInteractable();

        yield return null;
        yield return null;

        Assert.IsTrue(outline.enabled, "O objeto não ficou destacado");

        //cria uma parede entre o player e o objeto
        wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
        wall.name = "QA_Wall";
        wall.transform.position = playerCamera.transform.position + playerCamera.transform.forward;
        wall.transform.rotation = playerCamera.transform.rotation;
        wall.transform.localScale = new Vector3(1f, 1f, 0.2f);

        Physics.SyncTransforms();

        yield return null;
        yield return null;

        Assert.IsFalse(outline.enabled, "O objeto ficou destacado através da parede");

        yield return VerifyInteractionBlocked();
    }

    //cria um objeto interativo à frente do player
    private Behaviour CreateInteractable()
    {
        interactableObject = GameObject.CreatePrimitive(PrimitiveType.Cube);
        interactableObject.name = "QA_Interactable";

        MonoScript interactableScript = AssetDatabase.LoadAssetAtPath<MonoScript>("Assets/Scripts/Objects/Debug/SimpleInteractable.cs");

        Assert.IsNotNull(interactableScript);

        interactableObject.AddComponent<NetworkObject>();
        interactableObject.AddComponent(interactableScript.GetClass());

        Behaviour outline = interactableObject.GetComponent("Outline") as Behaviour;

        Assert.IsNotNull(outline);
        Assert.IsFalse(outline.enabled);

        interactableObject.transform.position = playerCamera.transform.position + playerCamera.transform.forward * 2f;

        Physics.SyncTransforms();

        return outline;
    }

    //simula a tecla E e verifica se a interação foi bloqueada
    private IEnumerator VerifyInteractionBlocked()
    {
        Keyboard keyboard = InputSystem.AddDevice<Keyboard>();

        bool interacted = false;

        Application.LogCallback onLog = (message, stackTrace, type) =>
        {
            if (message.StartsWith("[Sucesso] Interagiu com QA_Interactable"))
                interacted = true;
        };

        Application.logMessageReceived += onLog;

        try
        {
            keyboard.MakeCurrent();

            InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.E));

            yield return null;
            yield return null;

            Assert.IsTrue(keyboard.eKey.isPressed);
            Assert.IsFalse(interacted, "O player conseguiu interagir");
        }
        finally
        {
            Application.logMessageReceived -= onLog;
            InputSystem.RemoveDevice(keyboard);
        }
    }

    //limpa o ambiente após cada teste
    [UnityTearDown]
    public IEnumerator TearDown()
    {
        //remove a parede de teste
        if (wall != null)
            Object.Destroy(wall);

        if (interactableObject != null)
            Object.Destroy(interactableObject);

        if (networkManager != null && networkManager.IsListening)
        {
            networkManager.Shutdown();
            yield return null;
        }

        if (networkManagerObject != null)
            Object.Destroy(networkManagerObject);

        yield return null;

        if (inputManagerObject != null)
            Object.Destroy(inputManagerObject);

        yield return null;
    }
}
#endif
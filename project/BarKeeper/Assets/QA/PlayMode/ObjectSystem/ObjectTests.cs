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

//testes automáticos ao sistema de objetos
public class ObjectTests
{
    private GameObject inputManagerObject;
    private GameObject networkManagerObject;
    private NetworkManager networkManager;
    private NetworkObject player;
    private NetworkObject item;
    private GameObject itemPrefab;
    private Camera playerCamera;
    private Keyboard keyboard;
    private NetworkObject secondItem;

    //prepara uma sessão local antes de cada teste
    [UnitySetUp]
    public IEnumerator SetUp()
    {
        Assert.IsNull(NetworkManager.Singleton);

        //carrega os prefabs originais
        GameObject playerPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/Player.prefab");
        itemPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/TemplateGlass.prefab");

        Assert.IsNotNull(playerPrefab);
        Assert.IsNotNull(itemPrefab);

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

        //regista o prefab do objeto na rede
        networkManager.AddNetworkPrefab(itemPrefab);

        //inicia o host local
        Assert.IsTrue(networkManager.StartHost());

        float timeout = Time.realtimeSinceStartup + 5f;

        while (networkManager.LocalClient?.PlayerObject == null && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        player = networkManager.LocalClient?.PlayerObject;

        Assert.IsNotNull(player);

        player.GetComponent<Rigidbody>().useGravity = false;

        playerCamera = player.GetComponentInChildren<Camera>();

        Assert.IsNotNull(playerCamera);

        //cria um teclado virtual
        keyboard = InputSystem.AddDevice<Keyboard>();
        keyboard.MakeCurrent();
    }

    //verifica se o player consegue agarrar um objeto ao pressionar E
    [UnityTest]
    public IEnumerator AQA019_Object_ShouldBePickedUp()
    {
        yield return PickupObject();
    }

    //verifica se o objeto acompanha o movimento do player
    [UnityTest]
    public IEnumerator AQA020_Object_ShouldFollowPlayer()
    {
        yield return PickupObject();

        Transform heldPosition = playerCamera.transform.Find("HeldPosition");

        Assert.IsNotNull(heldPosition);

        Vector3 initialPosition = player.transform.position;

        //simula o movimento para a frente
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.W));

        yield return null;

        for (int i = 0; i < 30; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        yield return null;
        yield return null;

        //confirma que o player se movimentou
        Assert.Greater(Vector3.Distance(initialPosition, player.transform.position), 0.1f);

        //verifica se o objeto continua na mão do player
        Assert.IsTrue(IsHeldByPlayer(item));

        Assert.Less(Vector3.Distance(item.transform.position, heldPosition.position), 0.05f, "O objeto não acompanhou o player");
    }

    //verifica se o player não consegue agarrar dois objetos simultaneamente
    [UnityTest]
    public IEnumerator AQA021_Object_ShouldPreventSecondPickup()
    {
        yield return PickupObject();

        secondItem = CreateObject();

        yield return null;
        yield return null;

        //confirma que a mira está apontada para o segundo objeto
        Assert.IsTrue(Physics.Raycast(playerCamera.transform.position, playerCamera.transform.forward, out RaycastHit hit, 5f));
        Assert.AreEqual(secondItem.gameObject, hit.collider.gameObject);

        Assert.IsTrue(IsHeldByPlayer(item));
        Assert.IsFalse(IsHeldByPlayer(secondItem));

        //verifica se o primeiro objeto é pousado sem agarrar o segundo
        yield return PlaceObject();

        Assert.IsFalse(IsHeldByPlayer(secondItem), "O segundo objeto foi agarrado");
    }

    //verifica se o objeto é pousado na direção da mira
    [UnityTest]
    public IEnumerator AQA022_Object_ShouldBePlaced()
    {
        yield return PickupObject();

        Vector3 expectedPosition = playerCamera.transform.position + playerCamera.transform.forward * 3.5f;

        yield return PlaceObject();

        Assert.Less(Vector3.Distance(item.transform.position, expectedPosition), 0.1f, "O objeto não foi colocado na posição esperada");
    }

    //verifica se o objeto volta a reagir à física depois de ser pousado
    [UnityTest]
    public IEnumerator AQA023_Object_ShouldRestorePhysics()
    {
        yield return PickupObject();

        Rigidbody rb = item.GetComponent<Rigidbody>();

        Assert.IsTrue(rb.isKinematic, "O objeto não está cinematicamente controlado");
        Assert.IsFalse(item.GetComponent<Collider>().enabled);

        //ativa a gravidade para testar a física
        rb.useGravity = true;

        yield return PlaceObject();

        //verifica se a física e o collider foram restabelecidos
        Assert.IsFalse(rb.isKinematic, "A física não foi restabelecida");
        Assert.IsTrue(item.GetComponent<Collider>().enabled);

        //aguardar pela atualização da pos após pousar o obj
        Physics.SyncTransforms();

        yield return new WaitForFixedUpdate();

        float initialHeight = rb.position.y;

        //aguarda vários ciclos de física
        for (int i = 0; i < 10; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //verifica se o objeto caiu
        Assert.Less(rb.position.y, initialHeight - 0.05f, "O objeto não reagiu à gravidade");
    }

    //verifica se o objeto pode ser agarrado novamente depois de pousado
    [UnityTest]
    public IEnumerator AQA024_Object_ShouldBePickedUpAgain()
    {
        yield return PickupObject();

        yield return PlaceObject();

        //aguardar atualização da física do object
        Physics.SyncTransforms();

        yield return new WaitForFixedUpdate();

        //confirma que o objeto pode ser detetado pela mira
        Assert.IsTrue(item.GetComponent<Collider>().enabled);

        Assert.IsTrue(Physics.Raycast(playerCamera.transform.position, playerCamera.transform.forward, out RaycastHit hit, 5f), "A mira não detetou o objeto");

        Assert.AreEqual(item.gameObject, hit.collider.gameObject, "A mira não está a apontar para o objeto");

        yield return GrabObject();
    }

    //cria um objeto à frente do player
    private NetworkObject CreateObject()
    {
        Vector3 position = playerCamera.transform.position + playerCamera.transform.forward * 2f;

        GameObject itemObject = Object.Instantiate(itemPrefab, position, Quaternion.identity);

        NetworkObject networkItem = itemObject.GetComponent<NetworkObject>();
        networkItem.Spawn();

        networkItem.GetComponent<Rigidbody>().useGravity = false;

        Physics.SyncTransforms();

        return networkItem;
    }

    //cria um objeto e simula a ação de o agarrar
    private IEnumerator PickupObject()
    {
        item = CreateObject();

        yield return GrabObject();
    }

    //simula a ação de agarrar um objeto existente
    private IEnumerator GrabObject()
    {
        keyboard.MakeCurrent();

        //simula largar a tecla E
        InputSystem.QueueStateEvent(keyboard, new KeyboardState());

        yield return null;
        yield return null;

        Assert.IsFalse(IsHeldByPlayer(item));

        InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.E));

        yield return null;
        yield return null;

        float timeout = Time.realtimeSinceStartup + 5f;

        while (!IsHeldByPlayer(item) && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        Assert.IsTrue(IsHeldByPlayer(item), "O objeto não foi agarrado");
    }

    //simula a ação de pousar o objeto
    private IEnumerator PlaceObject()
    {
        keyboard.MakeCurrent();

        //simula largar a tecla E
        InputSystem.QueueStateEvent(keyboard, new KeyboardState());

        yield return null;
        yield return null;

        Assert.IsFalse(keyboard.eKey.isPressed, "A tecla E não foi largada");

        //simula pressionar novamente a tecla E
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.E));

        yield return null;
        yield return null;

        Assert.IsTrue(keyboard.eKey.isPressed, "A tecla E não foi pressionada");

        float timeout = Time.realtimeSinceStartup + 5f;

        while (IsHeldByPlayer(item) && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        Assert.IsFalse(IsHeldByPlayer(item), "O objeto não foi pousado");
    }

    //verifica se o objeto está a ser segurado pelo player local
    private bool IsHeldByPlayer(NetworkObject target)
    {
        Component pickup = target.GetComponent("GlassBase");

        Assert.IsNotNull(pickup);

        return (bool)pickup.GetType().GetMethod("IsHeldBy").Invoke(pickup, new object[] { player.OwnerClientId });
    }

    //limpa o ambiente após cada teste
    [UnityTearDown]
    public IEnumerator TearDown()
    {
        if (keyboard != null)
            InputSystem.RemoveDevice(keyboard);

        if (item != null && item.IsSpawned)
            item.Despawn();

        if (secondItem != null && secondItem.IsSpawned)
            secondItem.Despawn();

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
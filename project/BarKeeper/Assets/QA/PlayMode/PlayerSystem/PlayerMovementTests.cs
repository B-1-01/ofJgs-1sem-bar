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

//UnitySetUp (preparar o ambiente do teste) -> UnityTest (executar o teste) -> UnityTearDown (limpar ambiente após o teste)

//testes automáticos ao movimento do player
public class PlayerMovementTests
{
    private GameObject networkManagerObject;
    private NetworkManager networkManager;
    private NetworkObject player;
    private Keyboard keyboard;
    private Mouse mouse;
    private GameObject wall;
    private GameObject inputManagerObject;

    //prepara uma sessão local antes de cada teste
    [UnitySetUp]
    public IEnumerator SetUp()
    {
        Assert.IsNull(NetworkManager.Singleton, "Já existe um NetworkManager ativo");

        //carrega o prefab original do player
        GameObject playerPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/Player.prefab");

        Assert.IsNotNull(playerPrefab, "Player prefab não encontrado");

        //criar input manager para os testes
        MonoScript inputManagerScript = AssetDatabase.LoadAssetAtPath<MonoScript>("Assets/Scripts/Input/GameInputManager.cs");

        Assert.IsNotNull(inputManagerScript, "GameInputManager não encontrado");

        System.Type inputManagerType = inputManagerScript.GetClass();

        Assert.IsNotNull(inputManagerType, "Classe GameInputManager não encontrada");

        inputManagerObject = new GameObject("QA_GameInputManager");
        inputManagerObject.AddComponent(inputManagerType);

        //cria um network manager exclusivo para os testes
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
        Assert.IsTrue(networkManager.StartHost(), "Não foi possível iniciar o host");

        //aguarda pelo spawn do player
        float timeout = Time.realtimeSinceStartup + 5f;

        while (networkManager.LocalClient?.PlayerObject == null && Time.realtimeSinceStartup < timeout)
        {
            yield return null;
        }

        player = networkManager.LocalClient?.PlayerObject;

        Assert.IsNotNull(player, "O player não foi criado");
    }

    //verifica se o player local está pronto para ser testado
    [UnityTest]
    public IEnumerator AQA003_PlayerSetup_ShouldSpawnLocalPlayer()
    {
        yield return null;

        Assert.IsTrue(player.IsSpawned);
        Assert.IsTrue(player.IsOwner);
    }

    //verifica o movimento para a frente ao pressionar W
    [UnityTest]
    public IEnumerator AQA004_Player_ShouldMoveForward()
    {
        yield return TestMovement(Key.W, Vector3.forward);
    }

    //verifica o movimento para trás ao pressionar S
    [UnityTest]
    public IEnumerator AQA005_Player_ShouldMoveBackward()
    {
        yield return TestMovement(Key.S, Vector3.back);
    }

    //verifica o movimento para a esquerda ao pressionar A
    [UnityTest]
    public IEnumerator AQA006_Player_ShouldMoveLeft()
    {
        yield return TestMovement(Key.A, Vector3.left);
    }

    //verifica o movimento para a direita ao pressionar D
    [UnityTest]
    public IEnumerator AQA007_Player_ShouldMoveRight()
    {
        yield return TestMovement(Key.D, Vector3.right);
    }

    //verifica se o movimento diagonal mantém a mesma velocidade
    [UnityTest]
    public IEnumerator AQA008_Player_ShouldMaintainDiagonalSpeed()
    {
        Rigidbody rb = player.GetComponent<Rigidbody>();

        Assert.IsNotNull(rb, "Rigidbody não encontrado");

        //desativa a gravidade
        rb.useGravity = false;

        //cria um teclado virtual
        keyboard = InputSystem.AddDevice<Keyboard>();
        keyboard.MakeCurrent();

        Assert.AreEqual(CursorLockMode.Locked, Cursor.lockState, "O cursor não está bloqueado");

        //simula o movimento para a frente
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.W));

        yield return null;

        for (int i = 0; i < 30; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //regista a velocidade em linha reta
        Vector3 straightVelocity = rb.linearVelocity;
        straightVelocity.y = 0f;

        float straightSpeed = straightVelocity.magnitude;

        Assert.Greater(straightSpeed, 0.05f, "O player não se movimentou");

        //simula o movimento diagonal
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.W, Key.D));

        yield return null;

        for (int i = 0; i < 30; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //regista a velocidade diagonal
        Vector3 diagonalVelocity = rb.linearVelocity;
        diagonalVelocity.y = 0f;

        float diagonalSpeed = diagonalVelocity.magnitude;

        //verifica se o player se move nas duas direções
        Assert.Greater(Vector3.Dot(diagonalVelocity, player.transform.forward), 0.05f, "O player não se moveu para a frente");
        Assert.Greater(Vector3.Dot(diagonalVelocity, player.transform.right), 0.05f, "O player não se moveu para a direita");

        //compara as velocidades
        Assert.That(diagonalSpeed, Is.EqualTo(straightSpeed).Within(0.1f), "A velocidade diagonal é diferente da velocidade em linha reta");
    }

    //verifica se o player para ao largar a tecla W
    [UnityTest]
    public IEnumerator AQA009_Player_ShouldStopWhenKeyReleased()
    {
        Rigidbody rb = player.GetComponent<Rigidbody>();

        Assert.IsNotNull(rb, "Rigidbody não encontrado");

        rb.useGravity = false;

        keyboard = InputSystem.AddDevice<Keyboard>();
        keyboard.MakeCurrent();

        //simula a pressão da tecla W
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.W));

        yield return null;

        for (int i = 0; i < 30; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //confirma que o player está em movimento
        Vector3 velocity = rb.linearVelocity;
        velocity.y = 0f;

        Assert.Greater(velocity.magnitude, 0.05f, "O player não se movimentou");

        //simula largar a tecla W
        InputSystem.QueueStateEvent(keyboard, new KeyboardState());

        yield return null;

        for (int i = 0; i < 30; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //verifica se o player parou
        velocity = rb.linearVelocity;
        velocity.y = 0f;

        Assert.Less(velocity.magnitude, 0.05f, "O player não parou");
    }

    //verifica se o player fica parado ao pressionar W e S
    [UnityTest]
    public IEnumerator AQA010_Player_ShouldNotMoveWithOppositeKeys()
    {
        Rigidbody rb = player.GetComponent<Rigidbody>();

        Assert.IsNotNull(rb, "Rigidbody não encontrado");

        rb.useGravity = false;

        keyboard = InputSystem.AddDevice<Keyboard>();
        keyboard.MakeCurrent();

        //regista a posição inicial
        Vector3 initialPosition = rb.position;

        //simula a pressão de W e S
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.W, Key.S));

        yield return null;

        for (int i = 0; i < 30; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //calcula o deslocamento horizontal do player
        Vector3 displacement = rb.position - initialPosition;
        //ignora o deslocamento vertical
        displacement.y = 0f;

        //verifica se existiu movimento horizontal
        Assert.Less(displacement.magnitude, 0.05f, "O player movimentou-se com teclas opostas");

        Assert.AreEqual(CursorLockMode.Locked, Cursor.lockState, "O cursor não está bloqueado");

        //confirma que ambas as teclas estão pressionadas
        Assert.IsTrue(keyboard.wKey.isPressed && keyboard.sKey.isPressed, "As teclas W e S não estão pressionadas");
    }

    //verifica se o player roda horizontalmente ao mover o rato
    [UnityTest]
    public IEnumerator AQA011_Player_ShouldRotateHorizontally()
    {
        Rigidbody rb = player.GetComponent<Rigidbody>();

        Assert.IsNotNull(rb, "Rigidbody não encontrado");

        mouse = InputSystem.AddDevice<Mouse>();
        mouse.MakeCurrent();

        //regista a rotação inicial
        float initialRotation = rb.rotation.eulerAngles.y;

        //simula o movimento do rato para a direita
        InputSystem.QueueDeltaStateEvent(mouse.delta, new Vector2(100f, 0f));

        yield return null;

        for (int i = 0; i < 5; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //verifica se o player rodou para a direita
        float rotation = Mathf.DeltaAngle(initialRotation, rb.rotation.eulerAngles.y);

        Assert.Greater(rotation, 0.1f, "O player não rodou para a direita");
    }

    //verifica se a câmara roda verticalmente ao mover o rato
    [UnityTest]
    public IEnumerator AQA012_Player_ShouldRotateVertically()
    {
        Camera camera = player.GetComponentInChildren<Camera>();

        Assert.IsNotNull(camera, "Câmara não encontrada");

        mouse = InputSystem.AddDevice<Mouse>();
        mouse.MakeCurrent();

        //regista a reotação inicial da câmara
        float initialRotation = camera.transform.localEulerAngles.x;

        //simular o movimento do rato para cima
        InputSystem.QueueDeltaStateEvent(mouse.delta, new Vector2(0f, 100f));

        yield return null;
        yield return null;

        //verifica se a câmara rodou para cima
        float rotation = Mathf.DeltaAngle(initialRotation, camera.transform.localEulerAngles.x);

        Assert.Less(rotation, -0.1f, "A câmara não rodou para cima");
    }

    //verifica se a câmara respeita os limites verticais
    [UnityTest]
    public IEnumerator AQA013_Player_ShouldRespectVerticalLookLimits()
    {
        Camera camera = player.GetComponentInChildren<Camera>();

        Assert.IsNotNull(camera, "Câmara não encontrada");

        mouse = InputSystem.AddDevice<Mouse>();
        mouse.MakeCurrent();

        //simula o movimento contínuo do rato para cima
        for (int i = 0; i < 30; i++)
        {
            InputSystem.QueueDeltaStateEvent(mouse.delta, new Vector2(0f, 100f));

            yield return null;

            Assert.LessOrEqual(Quaternion.Angle(Quaternion.identity, camera.transform.localRotation), 85.1f, "A câmara ultrapassou o limite vertical");
        }

        //verifica se a câmara atingiu o limite superior
        float rotation = Mathf.DeltaAngle(0f, camera.transform.localEulerAngles.x);

        Assert.That(rotation, Is.EqualTo(-85f).Within(0.1f), "A câmara não atingiu o limite superior");

        //simula o movimento contínuo do para para baixo
        for (int i = 0; i < 30; i++)
        {
            InputSystem.QueueDeltaStateEvent(mouse.delta, new Vector2(0f, -100f));

            yield return null;

            Assert.LessOrEqual(Quaternion.Angle(Quaternion.identity, camera.transform.localRotation), 85.1f, "A câmara ultrapassou o limite vertical");
        }

        //verifica se a câmara atingiu o limite inferior
        rotation = Mathf.DeltaAngle(0f, camera.transform.localEulerAngles.x);

        Assert.That(rotation, Is.EqualTo(85f).Within(0.1f), "A câmara não atingiu o limite inferior.");
    }

    //verifica se o player não atravessa paredes
    [UnityTest]
    public IEnumerator AQA014_Player_ShouldNotWalkThroughWalls()
    {
        Rigidbody rb = player.GetComponent<Rigidbody>();
        
        Assert.IsNotNull(rb, "Rigidbody não encontrado");

        rb.useGravity = false;

        keyboard = InputSystem.AddDevice<Keyboard>();
        keyboard.MakeCurrent();

        Vector3 initialPosition = rb.position;
        Vector3 forward = player.transform.forward;

        //cria uma parede à frente do player
        wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
        wall.name = "QA_Wall";
        wall.transform.position = initialPosition + forward * 2f;
        wall.transform.rotation = rb.rotation;
        wall.transform.localScale = new Vector3(5f, 5f, 0.5f);

        //simula a pressao contínua da tecla W
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(Key.W));

        yield return null;

        for (int i = 0; i < 60; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //verifica se o player chegou à parede sem a atravessar
        float distance = Vector3.Dot(rb.position - initialPosition, forward);

        Assert.That(distance, Is.EqualTo(1.25f).Within(0.1f), "O player não parou corretamente junto à parede");
    }

    //simula uma tecla e verifica a direção do movimento
    private IEnumerator TestMovement(Key key, Vector3 direction)
    {
        Rigidbody rb = player.GetComponent<Rigidbody>();

        Assert.IsNotNull(rb, "Rigidbody não encontrado");

        //desativa a gravidade
        rb.useGravity = false;

        //cria um teclado virtual
        keyboard = InputSystem.AddDevice<Keyboard>();
        keyboard.MakeCurrent();

        Vector3 initialPosition = rb.position;
        Vector3 expectedDirection = player.transform.TransformDirection(direction);

        Assert.AreEqual(CursorLockMode.Locked, Cursor.lockState, "O cursor não está bloqueado");

        //simula a pressão da tecla
        InputSystem.QueueStateEvent(keyboard, new KeyboardState(key));

        yield return null;

        for (int i = 0; i < 10; i++)
        {
            yield return new WaitForFixedUpdate();
        }

        //verifica o deslocamento na direção esperada
        Vector3 displacement = rb.position - initialPosition;
        float distance = Vector3.Dot(displacement, expectedDirection);

        Assert.Greater(distance, 0.05f, $"O player não se deslocou na direção esperada ao pressionar {key}");
    }

    //limpa o ambiente após cada teste
    [UnityTearDown]
    public IEnumerator TearDown()
    {
        //remove o teclado virtual
        if (keyboard != null)
        {
            InputSystem.RemoveDevice(keyboard);
            keyboard = null;
        }

        //remove o rato virtual
        if (mouse != null)
        {
            InputSystem.RemoveDevice(mouse);
            mouse = null;
        }

        //remove a parede de teste
        if (wall != null)
        {
            Object.Destroy(wall);
            wall = null;
        }

        //encerra o host local
        if (networkManager != null && networkManager.IsListening)
        {
            networkManager.Shutdown();
            yield return null;
        }

        //remove o network manager
        if (networkManagerObject != null)
        {
            Object.Destroy(networkManagerObject);
        }

        yield return null;

        //remove input manager
        if (inputManagerObject != null)
        {
            Object.Destroy(inputManagerObject);
            inputManagerObject = null;
        }

        yield return null;
    }
}
#endif
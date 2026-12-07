using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

//verifica se os testes de PlayMode estão a funcionar
public class PlayModeSetupTests
{
    //verifica se o jogo entra em execução durante um teste de PlayMode
    [UnityTest]
    public IEnumerator AQA002_Game_ShouldRunInPlayMode()
    {
        yield return null;

        Assert.IsTrue(Application.isPlaying);
    }
}
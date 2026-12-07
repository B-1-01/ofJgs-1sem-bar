using NUnit.Framework;

//verifica se os testes de EditMode estão a funcionar
public class SetupTests
{
    //verifica se o Test Runner executa um teste simples com sucesso
    [Test]
    public void AQA001_TestRunner_ShouldRunEditModeTests()
    {
        Assert.AreEqual(4, 2 + 2);
    }
}
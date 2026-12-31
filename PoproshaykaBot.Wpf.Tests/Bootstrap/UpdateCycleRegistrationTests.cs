namespace PoproshaykaBot.Wpf.Tests.Bootstrap;

[TestFixture]
public sealed class UpdateCycleRegistrationTests
{
    [Test]
    public void Обычная_сборка_не_регистрирует_драйвер_стенда()
    {
        Assert.That(App.CreateUpdateCycle(), Is.Null);
    }
}

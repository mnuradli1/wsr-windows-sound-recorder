using System.Reflection;

namespace WSR.Windows.Tests;

public sealed class GlobalHotkeyServiceTests
{
    [Fact]
    public void RegistrationId_StaysInsideWin32ApplicationRange()
    {
        var serviceType = typeof(MainWindow).Assembly.GetType(
            "WSR.Windows.Services.GlobalHotkeyService",
            throwOnError: true)!;
        var field = serviceType.GetField(
            "HotkeyId",
            BindingFlags.NonPublic | BindingFlags.Static);

        var id = Assert.IsType<int>(field?.GetRawConstantValue());
        Assert.InRange(id, 1, 0xBFFF);
    }
}

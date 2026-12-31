namespace LanMessenger.Core.Persistence;

/// <summary>
/// The folder the app keeps everything in: <c>%APPDATA%\LanMessenger</c>, or a
/// scratch one in a test run (see <see cref="TestIsolation"/>).
///
/// It uses no other class of the app, because the logger needs it as well. The
/// logger used to ask <see cref="ConfigStore"/>, which logs what is wrong with a
/// damaged config while <c>ConfigStore.Shared</c> is still being made. The logger
/// then found no store there, threw, and the app could not start again.
/// </summary>
public static class AppDataFolder
{
    public static string Location { get; } = Resolve();

    private static string Resolve()
    {
        // No test saves config today, but every queued message or contact
        // change does, and a test that reached one would put its pending
        // message in the real outbox.
        if (TestIsolation.IsActive) return TestIsolation.ScratchPath("config");

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(appData))
            appData = Environment.GetEnvironmentVariable("APPDATA");
        if (string.IsNullOrEmpty(appData))
            appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "Roaming");
        return Path.Combine(appData, "LanMessenger");
    }
}

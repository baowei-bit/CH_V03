using System.IO;

namespace CH_V03.App.Services;

internal static class AppPaths
{
    private static string LastLoginFile => Path.Combine(AppContext.BaseDirectory, "config", "last-login.json");

    public static string ReadLastLogin()
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<string>(File.ReadAllText(LastLoginFile)) ?? string.Empty;
        }
        catch (IOException) { return string.Empty; }
        catch (System.Text.Json.JsonException) { return string.Empty; }
    }

    public static void RememberLogin(string userName) =>
        CH_V03.Core.Airtightness.AirtightnessStore.WriteAtomic(LastLoginFile, userName);

    public static string AirtightnessDirectory => Path.Combine(AppContext.BaseDirectory, "data", "airtightness");
    public static string LoginSelectionFile => Path.Combine(AppContext.BaseDirectory, "config", "last-module.json");

    public static string ConfigurationFile => Path.Combine(
        AppContext.BaseDirectory,
        "config",
        "appsettings.json");

    public static string ProjectProfilesDirectory => Path.Combine(
        AppContext.BaseDirectory,
        "profiles");
}

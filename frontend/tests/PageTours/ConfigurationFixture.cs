namespace MFAAvalonia.Configuration
{
    public static class ConfigurationKeys
    {
        public const string HasCompletedFirstUseTutorial = "UI.HasCompletedFirstUseTutorial";
        public const string DefaultConfig = "DefaultConfig";
    }
    internal static class ConfigurationFiles
    {
        internal static void Update(string path, Func<Dictionary<string, object>, bool> edit, bool requireExisting)
        {
            if (requireExisting && !File.Exists(path)) throw new IOException("Profile deleted");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var entries = File.Exists(path)
                ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(path))!
                : new Dictionary<string, object>();
            if (edit(entries)) File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(entries));
        }
    }
    public static class ConfigurationManager { public static ConfigurationFixture Current { get; set; } = new(); }
    public sealed class ConfigurationFixture
    {
        public Dictionary<string, object> Config { get; set; } = new();
        public string FileName { get; set; } = "fixture";
        public bool ContainsKey(string key) => Config.ContainsKey(key);
        public void SetValue(string key, object value) => Config[key] = value;
    }
}
namespace MFAAvalonia.Services
{
    public static class ScriptStudioGuard { public static bool IntroductionActive; }
    public static class PersonalTransfer { public static string Safe(string dir, string name) => Path.Combine(dir, name); }
}
namespace MFAAvalonia.Helper
{
    public static class LoggerHelper { public static void Warning(string message) { } }
}

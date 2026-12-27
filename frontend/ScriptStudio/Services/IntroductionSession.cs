using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using MFAAvalonia.Configuration;
using MFAAvalonia.Helper;

namespace MFAAvalonia.Services;

// The host caches its configuration and instances for the lifetime of the process.
// Decide which profile to use before initializing any of those singletons.
public static class IntroductionSession
{
    public const string ReturnArgument = "--after-introduction";
    public static bool SkipAutomaticStartup { get; private set; }
    public static bool IsActive => ConfigDirectory != null;
    public static string? ConfigDirectory { get; private set; }
    internal static PageTourProgress? Progress { get; private set; }
    private static DirectoryInfo? _temporary;

    public static void Prepare(string directory, string globalFile, string[] args)
    {
        SkipAutomaticStartup = args.Contains(ReturnArgument);
        try
        {
            // Read the selected profile name and tour markers only. Never activate this
            // profile, copy it into the lesson, or write anything before instance admission.
            var path = PersonalTransfer.Safe(directory, "config.json");
            if (File.Exists(globalFile))
            {
                using var global = Read(globalFile);
                if (global.RootElement.TryGetProperty(ConfigurationKeys.DefaultConfig, out var selected) &&
                    selected.GetString() is { Length: > 0 } name && name != "Default")
                {
                    if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException("配置名无效");
                    var custom = PersonalTransfer.Safe(directory, $"mfa_{name}.json");
                    if (File.Exists(custom)) path = custom;
                }
            }
            string? saved = null;
            var legacy = false;
            var existing = File.Exists(path);
            if (existing)
            {
                using var file = Read(path);
                var root = file.RootElement;
                legacy = root.TryGetProperty(ConfigurationKeys.HasCompletedFirstUseTutorial, out _);
                if (root.TryGetProperty(PageTourProgress.Key, out var value)) saved = value.GetString();
                if (root.TryGetProperty(PageTourConfiguration.ResetKey, out var reset) && reset.ValueKind == JsonValueKind.True)
                    saved = PageTourProgress.ResetPages(saved, PageTourCatalog.Pages.Select(p => p.Id));
            }
            var progress = new PageTourProgress(saved, PageTourProgress.IsFreshConfiguration(directory, globalFile),
                legacy, json => ConfigurationFiles.Update(path, values =>
                {
                    values[PageTourProgress.Key] = json;
                    values[PageTourConfiguration.ResetKey] = false;
                    return true;
                }, requireExisting: existing), message => LoggerHelper.Warning(message));
            if (progress.RequiredPage == null) return;
            _temporary = Directory.CreateTempSubdirectory("maazmxy4-lesson-");
            AppDomain.CurrentDomain.ProcessExit += Cleanup;
            ConfigDirectory = _temporary.CreateSubdirectory("config").FullName;
            Progress = progress;
            SkipAutomaticStartup = true;
            ScriptStudioGuard.IntroductionActive = true;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"无法初始化教学配置（{error.GetType().Name}）：{error.Message}");
        }
    }

    private static JsonDocument Read(string path) => JsonDocument.Parse(File.ReadAllText(path),
        new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });

    internal static void Cleanup(object? sender, EventArgs e)
    {
        AppDomain.CurrentDomain.ProcessExit -= Cleanup;
        try
        {
            if (_temporary is { Exists: true } dir && dir.Name.StartsWith("maazmxy4-lesson-", StringComparison.Ordinal)
                && Path.TrimEndingDirectorySeparator(Path.GetTempPath()).Equals(dir.Parent?.FullName, StringComparison.OrdinalIgnoreCase)
                && dir.LinkTarget == null) dir.Delete(recursive: true);
        }
        catch (Exception error) { Console.Error.WriteLine($"教学临时目录清理失败（{error.GetType().Name}）：{error.Message}"); }
        finally
        {
            _temporary = null;
            ConfigDirectory = null;
            Progress = null;
            ScriptStudioGuard.IntroductionActive = false;
            SkipAutomaticStartup = false;
        }
    }
}

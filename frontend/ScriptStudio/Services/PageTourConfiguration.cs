using System;
using MFAAvalonia.Configuration;
using MFAAvalonia.Helper;

namespace MFAAvalonia.Services;

public static class PageTourConfiguration
{
    public const string ResetKey = "PageTours.ResetOnRestart";

    public static bool IsResetPending => ConfigurationManager.Current.Config.TryGetValue(ResetKey, out var pending) && pending is true;

    public static void RequestReset() => ConfigurationManager.Current.SetValue(ResetKey, true);

    public static PageTourProgress Current()
    {
        if (IntroductionSession.Progress is { } lesson) return lesson;
        var config = ConfigurationManager.Current;
        var values = config.Config;
        var filename = config.FileName;
        var saved = values.TryGetValue(PageTourProgress.Key, out var value) ? value?.ToString() : null;
        // Profile switches must not start a mandatory lesson in an already loaded personal workspace.
        var progress = new PageTourProgress(saved, false,
            config.ContainsKey(ConfigurationKeys.HasCompletedFirstUseTutorial), json =>
            {
                if (ReferenceEquals(ConfigurationManager.Current, config) && ReferenceEquals(values, config.Config) && filename == config.FileName)
                    config.SetValue(PageTourProgress.Key, json);
            }, message => LoggerHelper.Warning(message), allowIntroduction: false);
        progress.Initialize();
        return progress;
    }
}

using System;
using System.Runtime.CompilerServices;

namespace MFAAvalonia.Helper;

/// <summary>Rows and cloned task icons should live only as long as their UI owners.</summary>
internal static class TaskLanguageUpdates
{
    // ConditionalWeakTable permits a value delegate to reference its own weak key.
    private static readonly ConditionalWeakTable<object, EventHandler<LanguageHelper.LanguageEventArgs>> Listeners = new();

    static TaskLanguageUpdates()
    {
        LanguageHelper.LanguageChanged += (sender, args) =>
        {
            foreach (var listener in Listeners) listener.Value(sender, args);
        };
    }

    internal static void Track(object owner, EventHandler<LanguageHelper.LanguageEventArgs> listener) =>
        Listeners.AddOrUpdate(owner, listener);
}

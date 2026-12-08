using Windows.UI.ViewManagement;

namespace Gauge.Views;

/// <summary>
/// Windows' "Animation effects" setting. Explicit storyboards and frame-driven tweens are
/// not suppressed by the OS when it is off, so every one of them checks this and jumps
/// straight to its end state instead.
/// </summary>
internal static class MotionPreference
{
    private static readonly UISettings Settings = new();

    // Read live on each call, so a change in Settings applies to the next animation.
    public static bool AnimationsEnabled => Settings.AnimationsEnabled;
}

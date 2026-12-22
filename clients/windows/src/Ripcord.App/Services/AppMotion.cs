using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace Ripcord_App.Services;

/// <summary>
/// Decides whether the app animates, from the system-wide animation setting. XAML's theme transitions consult
/// the setting themselves; anything driven from code must check here, above all
/// <see cref="Microsoft.UI.Xaml.Media.Animation.ConnectedAnimation"/>, and must also work when skipped.
/// </summary>
internal static class AppMotion
{
    /// <summary>Key for the card-to-stream handoff when a console connects.</summary>
    public const string ConnectAnimationKey = "ConnectToConsole";

    // Read per animation, not subscribed to.
    private static readonly UISettings Settings = new();

    /// <summary>False when the user has asked Windows for no animation. Check before starting any.</summary>
    public static bool Enabled => Settings.AnimationsEnabled;

    /// <summary>
    /// A duration token from Ripcord.Motion.xaml, for an animation built in code. 150 ms when the key is missing.
    /// </summary>
    public static TimeSpan Duration(string key)
        => Application.Current.Resources.TryGetValue(key, out object? value) && value is Duration duration
            ? duration.TimeSpan
            : TimeSpan.FromMilliseconds(150);

    /// <summary>An easing token from Ripcord.Motion.xaml, copied, since a KeySpline cannot be shared between frames.</summary>
    public static KeySpline Ease(string key)
    {
        KeySpline spline = new()
        {
            ControlPoint1 = new Windows.Foundation.Point(0.1, 0.9),
            ControlPoint2 = new Windows.Foundation.Point(0.2, 1),
        };

        if (Application.Current.Resources.TryGetValue(key, out object? value) && value is KeySpline token)
        {
            spline.ControlPoint1 = token.ControlPoint1;
            spline.ControlPoint2 = token.ControlPoint2;
        }

        return spline;
    }}

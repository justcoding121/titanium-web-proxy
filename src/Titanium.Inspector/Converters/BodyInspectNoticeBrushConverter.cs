using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Converters;

/// <summary>Maps <see cref="BodyInspectNoticeSeverity"/> to theme-aware Inspect notice foreground brushes.</summary>
public sealed class BodyInspectNoticeBrushConverter : IValueConverter
{
    public static readonly BodyInspectNoticeBrushConverter Instance = new();

    /// <summary>
    ///     Immutable, because a <see cref="SolidColorBrush"/> is an <see cref="Avalonia.AvaloniaObject"/>
    ///     and its <c>Color</c> getter calls <c>VerifyAccess</c>. The converter is static and shared, so a
    ///     mutable brush created on one thread (or a theme brush resolved from a headless app) throws
    ///     "The calling thread cannot access this object" when anything reads it from another.
    /// </summary>
    private static readonly IBrush FallbackWarning = new ImmutableSolidColorBrush(Color.Parse("#7A5200"));
    private static readonly IBrush FallbackError = new ImmutableSolidColorBrush(Color.Parse("#A4262C"));

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var severity = value is BodyInspectNoticeSeverity s ? s : BodyInspectNoticeSeverity.None;
        return severity switch
        {
            BodyInspectNoticeSeverity.Warning =>
                ResolveBrush("StatusFeedbackWarningBrush", FallbackWarning),
            BodyInspectNoticeSeverity.Error =>
                ResolveBrush("InspectorErrorTextBrush", FallbackError),
            _ => null,
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static IBrush ResolveBrush(string resourceKey, IBrush fallback)
    {
        if (Application.Current?.TryGetResource(resourceKey, Application.Current.ActualThemeVariant, out var resource) == true
            && resource is IBrush brush)
        {
            // A theme brush is a live AvaloniaObject owned by the app's UI thread. Copy it to an
            // immutable brush so reading the color later (another thread, a background render pass, a
            // test) cannot throw VerifyAccess.
            return brush is ISolidColorBrush solid ? new ImmutableSolidColorBrush(solid.Color) : brush;
        }

        return fallback;
    }
}

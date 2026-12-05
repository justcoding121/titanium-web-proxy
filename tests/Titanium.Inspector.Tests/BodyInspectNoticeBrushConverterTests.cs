using System.Globalization;
using Avalonia.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Converters;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

[TestClass]
public class BodyInspectNoticeBrushConverterTests
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    [TestMethod]
    public void Convert_None_ReturnsNull()
    {
        var result = BodyInspectNoticeBrushConverter.Instance.Convert(
            BodyInspectNoticeSeverity.None, typeof(IBrush), null, Culture);
        Assert.IsNull(result);
    }

    [TestMethod]
    public void Convert_InvalidValue_TreatedAsNone()
    {
        var result = BodyInspectNoticeBrushConverter.Instance.Convert("not-a-severity", typeof(IBrush), null, Culture);
        Assert.IsNull(result);
    }

    [TestMethod]
    public void Convert_WarningAndError_UseFallbackColorsWhenNoApp()
    {
        var warning = AssertSolid(BodyInspectNoticeBrushConverter.Instance.Convert(
            BodyInspectNoticeSeverity.Warning, typeof(IBrush), null, Culture));
        var error = AssertSolid(BodyInspectNoticeBrushConverter.Instance.Convert(
            BodyInspectNoticeSeverity.Error, typeof(IBrush), null, Culture));

        Assert.AreEqual(Color.Parse("#7A5200"), warning.Color);
        Assert.AreEqual(Color.Parse("#A4262C"), error.Color);
    }

    [TestMethod]
    public void ConvertBack_Throws()
    {
        Assert.ThrowsExactly<NotSupportedException>(() =>
            BodyInspectNoticeBrushConverter.Instance.ConvertBack(null, typeof(BodyInspectNoticeSeverity), null, Culture));
    }

    [TestMethod]
    public void FallbackBrushes_AreReadableFromAnotherThread()
    {
        // Bug class: the converter is static and shared, and a SolidColorBrush is an AvaloniaObject
        // whose Color getter calls VerifyAccess. A mutable fallback therefore threw
        // "The calling thread cannot access this object" whenever a test or render pass read it from
        // a different thread than the one that created it.
        var warning = AssertSolid(BodyInspectNoticeBrushConverter.Instance.Convert(
            BodyInspectNoticeSeverity.Warning, typeof(IBrush), null, Culture));

        Color? fromOtherThread = null;
        Exception? thrown = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                fromOtherThread = warning.Color;
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
        });
        thread.Start();
        thread.Join();

        Assert.IsNull(thrown, "reading the brush from another thread must not throw: " + thrown?.Message);
        Assert.AreEqual(Color.Parse("#7A5200"), fromOtherThread);
    }

    /// <summary>
    ///     The converter returns an immutable brush so reading it from another thread cannot throw
    ///     VerifyAccess, so the assertion is on the interface, not on <see cref="SolidColorBrush" />.
    /// </summary>
    private static ISolidColorBrush AssertSolid(object? value)
    {
        Assert.IsInstanceOfType<ISolidColorBrush>(value);
        return (ISolidColorBrush)value!;
    }
}

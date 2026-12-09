using Avalonia.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Covers the Avalonia 12 clipboard shim. Avalonia 12 replaced <c>IClipboard.SetTextAsync</c> with
/// <see cref="IClipboard.SetDataAsync"/>, and all three copy actions (URLs, session text, run log)
/// route through this one helper. A regression here silently breaks every copy button, so the
/// contract is pinned directly: exactly one item, plain text, never a null body.
/// </summary>
/// <remarks>
/// The clipboard itself is not exercised. Avalonia seals both <c>IClipboard</c> and
/// <c>IClipboardImpl</c> against user implementations, so the transfer this helper builds is the
/// part that can be asserted on any OS and in any order.
/// </remarks>
[TestClass]
public sealed class ClipboardTextTests
{
    [TestMethod]
    public void BuildTextTransfer_CarriesExactlyOneTextItem()
    {
        var transfer = ClipboardText.BuildTextTransfer("GET https://example.test/path");

        Assert.AreEqual(1, transfer.Items.Count, "clipboard should carry one text item");
        var item = transfer.Items[0];
        Assert.IsTrue(DataTransferItemExtensions.Contains(item, DataFormat.Text), "the item must declare text");
        Assert.AreEqual("GET https://example.test/path", item.TryGetText());
    }

    [TestMethod]
    public void BuildTextTransfer_NullBody_BecomesEmptyString()
    {
        // Copying a session with no body must not put a null on the clipboard; some platforms throw.
        var transfer = ClipboardText.BuildTextTransfer(null);

        Assert.AreEqual(1, transfer.Items.Count);
        var item = transfer.Items[0];
        Assert.IsTrue(DataTransferItemExtensions.Contains(item, DataFormat.Text), "an empty item must still declare text");
        Assert.AreEqual(string.Empty, item.TryGetText());
    }

    [TestMethod]
    public void BuildTextTransfer_EmptyBody_StaysEmpty()
    {
        var transfer = ClipboardText.BuildTextTransfer(string.Empty);

        Assert.AreEqual(1, transfer.Items.Count);
        Assert.AreEqual(string.Empty, transfer.Items[0].TryGetText());
    }
}

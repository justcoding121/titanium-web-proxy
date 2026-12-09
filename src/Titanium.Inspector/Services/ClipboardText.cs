using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Input.Platform;

namespace Titanium.Inspector.Services;

/// <summary>
///     Clipboard text helpers for Avalonia 12, which replaced <c>IClipboard.SetTextAsync</c> with
///     the general data-transfer API (<see cref="IClipboard.SetDataAsync"/>). Kept in one place so
///     the three copy actions (URLs, session text, run log) cannot drift apart.
/// </summary>
internal static class ClipboardText
{
    /// <summary>Puts <paramref name="text"/> on the clipboard as plain text.</summary>
    public static Task SetAsync(IClipboard clipboard, string text) =>
        clipboard.SetDataAsync(BuildTextTransfer(text));

    /// <summary>
    ///     The transfer a copy action hands to the clipboard: exactly one item, plain text, never a
    ///     null body. Split out from <see cref="SetAsync"/> so the shape can be asserted without a
    ///     platform clipboard (Avalonia seals both <c>IClipboard</c> and <c>IClipboardImpl</c>).
    /// </summary>
    internal static DataTransfer BuildTextTransfer(string? text)
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateText(text ?? string.Empty));
        return transfer;
    }
}

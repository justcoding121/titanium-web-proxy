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
    public static Task SetAsync(IClipboard clipboard, string text)
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateText(text ?? string.Empty));
        return clipboard.SetDataAsync(transfer);
    }
}

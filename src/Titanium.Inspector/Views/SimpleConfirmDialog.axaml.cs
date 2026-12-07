using Titanium.Inspector.Localization;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Titanium.Inspector.Views;

public partial class SimpleConfirmDialog : Window
{
    private bool _accepted;

    /// <summary>
    ///     When set, confirm dialogs return this answer instead of showing a window.
    ///     Tests use it to prove which dialog ran, and in which order, without a real modal.
    /// </summary>
    internal static Func<string, (bool Accepted, bool OptionChecked)?>? AnswerForTests { get; set; }

    public SimpleConfirmDialog()
    {
        InitializeComponent();
        LanguageService.AttachWindow(this);
        DialogWorkArea.Attach(this);
        AcceptButton.Click += OnAccept;
        CancelButton.Click += OnCancel;
    }

    public static Task<bool> ShowAsync(
        Window? owner,
        string title,
        string message,
        string accept,
        string cancel) =>
        ShowAsync(owner, title, message, accept, cancel, height: 200);

    public static async Task<bool> ShowAsync(
        Window? owner,
        string title,
        string message,
        string accept,
        string cancel,
        double height)
    {
        _ = height;
        var (accepted, _) = await ShowWithOptionAsync(
            owner, title, message, accept, cancel, optionLabel: null).ConfigureAwait(false);
        return accepted;
    }

    /// <summary>
    /// Confirm dialog with one optional checkbox. The checkbox stays unticked, so a destructive
    /// choice is always an explicit one.
    /// </summary>
    /// <returns>Whether the user accepted, and whether they ticked the checkbox.</returns>
    public static async Task<(bool Accepted, bool OptionChecked)> ShowWithOptionAsync(
        Window? owner,
        string title,
        string message,
        string accept,
        string cancel,
        string? optionLabel,
        double height = 240)
    {
        if (AnswerForTests is { } answer && answer(title) is { } scripted)
            return scripted;

        var dialog = new SimpleConfirmDialog
        {
            Title = title,
        };
        // Callers still pass a height. Applying it leaves empty space between a short message
        // and the buttons, which is what the AppImage install prompt and the uninstall choice
        // both showed. The window sizes to the text instead.
        _ = height;
        dialog.MessageText.Text = message;
        dialog.AcceptButton.Content = accept;
        dialog.CancelButton.Content = cancel;
        dialog.ConfigureOption(optionLabel);

        if (owner is null)
        {
            // Headless / no owner — treat as cancel (production always has a main window).
            return (false, false);
        }

        await dialog.ShowDialog(owner);
        return (dialog._accepted, dialog._accepted && dialog.OptionBox.IsChecked == true);
    }

    /// <summary>
    ///     Drops the fixed height so the checkbox sits under the message instead of at the
    ///     bottom of a tall window.
    /// </summary>
    internal void UseContentHeight()
    {
        Height = double.NaN;
        SizeToContent = SizeToContent.Height;
    }

    /// <summary>
    ///     Shows the checkbox only when <paramref name="optionLabel"/> has text. The box starts
    ///     hidden in XAML, so a caller that sets the label and forgets visibility leaves the
    ///     uninstall purge choice off the dialog.
    /// </summary>
    internal void ConfigureOption(string? optionLabel)
    {
        if (string.IsNullOrWhiteSpace(optionLabel))
        {
            OptionBox.IsVisible = false;
            return;
        }

        OptionBox.Content = optionLabel;
        OptionBox.IsChecked = false;
        OptionBox.IsVisible = true;
    }

    private void OnAccept(object? sender, RoutedEventArgs e)
    {
        _accepted = true;
        Close();
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        _accepted = false;
        Close();
    }
}

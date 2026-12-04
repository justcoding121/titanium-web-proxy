using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Localization;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Covers the language switch fan-out. Production switches language from the UI thread, but a test
/// host can switch it while a previous fixture's controls are still subscribed. That handler used to
/// throw "the calling thread cannot access this object because a different thread owns it" from
/// <c>SetCurrentValue</c> and abort the switch for every remaining target, which cost nine UI-portable
/// failures on Ubuntu and Windows. The switch must therefore skip a target it cannot touch instead of
/// dying on it.
/// </summary>
/// <remarks>
/// <see cref="LanguageService"/> is a process-wide singleton and the assembly pins English, so this
/// class opts out of parallel execution and restores English before it returns.
/// <para>
/// The thread-ownership half of <c>RefreshTargets</c> cannot be driven here: AvaloniaObject.CheckAccess
/// is not virtual, so every target created on this thread reports access. That half is covered on the
/// real window path by the headless UI suite. What this pins is the part that regressed: a switch must
/// complete and update the targets it can reach.
/// </para>
/// </remarks>
[TestClass]
[DoNotParallelize]
public sealed class LanguageServiceTargetRefreshTests
{
    [TestMethod]
    public void SwitchingLanguage_RefreshesRegisteredTargetsAndFinishes()
    {
        var target = new StubTarget();

        LanguageService.Instance.Track(target, StubTarget.CaptionProperty, "menu.uninstall");

        try
        {
            // Any Load raises the same RefreshTargets path the real switch uses.
            LanguageService.Instance.Load(LanguageService.English);

            Assert.AreEqual(1, target.SetCalls, "a registered target must receive the new value");
            Assert.IsTrue(
                target.LastCaption?.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) == true,
                $"expected the English catalog text, got '{target.LastCaption}'");
            Assert.AreNotEqual(0, target.LastCaption?.Length ?? 0, "the target must receive catalog text");
            Assert.AreEqual(LanguageService.English, LanguageService.Instance.ActiveCulture);
        }
        finally
        {
            LanguageService.PinForTests(LanguageService.English);
        }
    }

    private sealed class StubTarget : Avalonia.AvaloniaObject
    {
        public static readonly Avalonia.StyledProperty<string> CaptionProperty =
            Avalonia.AvaloniaProperty.Register<StubTarget, string>(nameof(Caption));

        public string? LastCaption { get; private set; }
        public int SetCalls { get; private set; }

        public string Caption
        {
            get => GetValue(CaptionProperty);
            set => SetCurrentValue(CaptionProperty, value);
        }

        protected override void OnPropertyChanged(Avalonia.AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property == CaptionProperty)
            {
                SetCalls++;
                LastCaption = change.NewValue as string;
            }

            base.OnPropertyChanged(change);
        }
    }
}

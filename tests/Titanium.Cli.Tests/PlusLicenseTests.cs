using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Updates;

namespace Titanium.Cli.Tests;

/// <summary>
///     Plus is PolyForm Noncommercial and needs agreement. The rule has to refuse a silent install
///     (CI, piped output) while staying usable on a terminal, so every branch is pinned here.
/// </summary>
[TestClass]
public class PlusLicenseTests
{
    private string _root = null!;
    private string _identity = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "twp-plus-lic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _identity = Path.Combine(_root, "TitaniumCli", "installed-release.json");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [TestMethod]
    public void NoFlagAndNoTerminal_IsRefused()
    {
        // CI and piped installs must fail closed. "Nobody said no" is not agreement.
        var lines = new List<string>();
        var errors = new List<string>();
        var decision = PlusLicense.Evaluate(
            acceptFlag: false,
            alreadyAccepted: false,
            interactive: false,
            write: lines.Add,
            writeError: errors.Add,
            confirm: null);

        Assert.IsFalse(decision.Proceed, "a non-interactive install without the flag must be refused");
        Assert.IsFalse(decision.Recorded);
        Assert.IsTrue(errors.Exists(l => l.Contains(PlusLicense.AsIsSentence, StringComparison.Ordinal)),
            "the refusal must state the existing no-liability sentence: " + string.Join(" | ", errors));
        Assert.IsTrue(errors.Exists(l => l.Contains(PlusLicense.AcceptFlag, StringComparison.Ordinal)),
            "the refusal must name the flag on stderr so it is actionable in a script: " +
            string.Join(" | ", errors));
    }

    [TestMethod]
    public void Flag_AcceptsWithoutTerminal()
    {
        var decision = PlusLicense.Evaluate(
            acceptFlag: true,
            alreadyAccepted: false,
            interactive: false,
            write: _ => { },
            writeError: _ => { },
            confirm: null);

        Assert.IsTrue(decision.Proceed);
        Assert.IsTrue(decision.Recorded, "a fresh acceptance must be persisted");
    }

    [TestMethod]
    public void Flag_PrintsTheNoLiabilitySentence()
    {
        var lines = new List<string>();
        PlusLicense.Evaluate(
            acceptFlag: true,
            alreadyAccepted: false,
            interactive: false,
            write: lines.Add,
            writeError: _ => { },
            confirm: null);

        Assert.IsTrue(lines.Exists(l => l.Contains(PlusLicense.AsIsSentence, StringComparison.Ordinal)),
            "accepting with the flag must still show the existing no-liability sentence");
    }

    [TestMethod]
    public void AlreadyAccepted_DoesNotPromptOrReRecord()
    {
        var prompted = false;
        var decision = PlusLicense.Evaluate(
            acceptFlag: false,
            alreadyAccepted: true,
            interactive: true,
            write: _ => { },
            writeError: _ => { },
            confirm: () => { prompted = true; return true; });

        Assert.IsTrue(decision.Proceed);
        Assert.IsFalse(decision.Recorded, "nothing new to record when the terms were already accepted");
        Assert.IsFalse(prompted, "an accepted user must not be asked again");
    }

    [TestMethod]
    public void TerminalPrompt_YesAccepts()
    {
        var output = new List<string>();
        var decision = PlusLicense.Evaluate(
            acceptFlag: false,
            alreadyAccepted: false,
            interactive: true,
            write: output.Add,
            writeError: _ => { },
            confirm: () => true);

        Assert.IsTrue(decision.Proceed);
        Assert.IsTrue(decision.Recorded);
        Assert.IsTrue(output.Exists(l => l.Contains("noncommercial", StringComparison.OrdinalIgnoreCase)),
            "the prompt must state the restriction before asking: " + string.Join(" | ", output));
        Assert.IsTrue(output.Exists(l => l.Contains(PlusLicense.AsIsSentence, StringComparison.Ordinal)),
            "the prompt must state the existing no-liability sentence before asking");
    }

    [TestMethod]
    public void CliNotice_IsShownOnceAndKeepsPlusAcceptance()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_identity)!);
        File.WriteAllText(_identity, """{"plusLicenseVersion":"PolyForm-Noncommercial-1.0.0","tag":"8.0.11"}""");
        var lines = new List<string>();

        CliLicenseNotice.ShowOnce(lines.Add, _identity);
        CliLicenseNotice.ShowOnce(lines.Add, _identity);

        Assert.AreEqual(1, lines.Count, "the MIT notice is once per terms version");
        StringAssert.Contains(lines[0], "AS IS");
        Assert.IsTrue(CliLicenseNotice.IsRecorded(_identity));
        Assert.IsTrue(PlusLicense.IsAccepted(_identity), "recording the CLI notice must not drop Plus acceptance");
        StringAssert.Contains(File.ReadAllText(_identity), "8.0.11");
    }

    [TestMethod]
    public void TerminalPrompt_NoRefuses()
    {
        var decision = PlusLicense.Evaluate(
            acceptFlag: false,
            alreadyAccepted: false,
            interactive: true,
            write: _ => { },
            writeError: _ => { },
            confirm: () => false);

        Assert.IsFalse(decision.Proceed);
        Assert.IsFalse(decision.Recorded);
    }

    [TestMethod]
    public void Record_RoundTripsAndKeepsExistingKeys()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_identity)!);
        File.WriteAllText(_identity, """{"tag":"8.0.11","channel":"stable"}""");

        Assert.IsFalse(PlusLicense.IsAccepted(_identity), "an install without a recorded version is not accepted");

        PlusLicense.Record(_identity);

        Assert.IsTrue(PlusLicense.IsAccepted(_identity));
        var text = File.ReadAllText(_identity);
        StringAssert.Contains(text, "\"tag\"", "recording acceptance must not drop the existing identity data");
        StringAssert.Contains(text, "\"channel\"");
    }

    [TestMethod]
    public void OldTermsVersion_IsNotAccepted()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_identity)!);
        File.WriteAllText(_identity, """{"plusLicenseVersion":"PolyForm-Noncommercial-0.9.0"}""");

        Assert.IsFalse(PlusLicense.IsAccepted(_identity),
            "raising the terms version must re-prompt existing users");
    }

    [TestMethod]
    public void CorruptIdentityFile_IsNotTreatedAsAccepted()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_identity)!);
        File.WriteAllText(_identity, "{ not json");

        Assert.IsFalse(PlusLicense.IsAccepted(_identity),
            "an unreadable identity file is not proof of agreement");
    }

    [TestMethod]
    public void ShippedTermsFile_ExistsInTheRepository()
    {
        // The Notices clause needs the text beside the software; the release workflow copies this
        // exact file into the Plus bundle and the Inspector/CLI payloads.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "licenses", PlusLicense.LocalFileName)))
            dir = Path.GetDirectoryName(dir);

        Assert.IsNotNull(dir, "licenses/" + PlusLicense.LocalFileName + " must exist in the repo");
    }
}

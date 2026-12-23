using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Updates;

namespace Titanium.Cli.Tests;

/// <summary>
///     Plus is PolyForm Noncommercial and needs agreement. The rule has to refuse a silent install
///     (CI, piped output) while staying usable on a terminal, so every branch is pinned here.
/// </summary>
[TestClass]
[DoNotParallelize]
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
        CliLicenseNotice.IdentityPathForTests = null;
        CliLicenseNotice.ResetRecordFailureForTests();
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

    [TestMethod]
    public void TermsUrl_MatchesThePolyFormNoncommercialText()
    {
        Assert.AreEqual("https://polyformproject.org/licenses/noncommercial/1.0.0", PlusLicense.Url);
        Assert.AreEqual(PlusLicense.Url, PlusLicense.TermsUri.AbsoluteUri);

        var errors = new List<string>();
        PlusLicense.Evaluate(false, false, false, _ => { }, errors.Add, null);
        Assert.IsTrue(errors.Exists(l => l.Contains(PlusLicense.Url, StringComparison.Ordinal)),
            string.Join(" | ", errors));
    }

    [TestMethod]
    public void InteractivePrompt_FlushesTheNoticeBeforeAsking()
    {
        var flushed = false;
        var sawFlushBeforeConfirm = false;
        PlusLicense.Evaluate(
            acceptFlag: false,
            alreadyAccepted: false,
            interactive: true,
            write: _ => { },
            writeError: _ => { },
            confirm: () =>
            {
                sawFlushBeforeConfirm = flushed;
                return true;
            },
            flush: () => flushed = true);

        Assert.IsTrue(sawFlushBeforeConfirm, "the notice must be flushed before the [y/N] prompt");
    }

    [TestMethod]
    public void InteractivePrompt_WritesTermsBeforeTheQuestion()
    {
        var stdout = new StringWriter();
        var previousOut = Console.Out;
        var previousIn = Console.In;
        try
        {
            Console.SetOut(TextWriter.Synchronized(stdout));
            Console.SetIn(new StringReader("y\n"));
            var decision = PlusLicense.Evaluate(
                acceptFlag: false,
                alreadyAccepted: false,
                interactive: true,
                write: AsyncConsole.WriteLine,
                writeError: _ => { },
                confirm: PlusLicense.Confirm,
                flush: AsyncConsole.Flush);

            Assert.IsTrue(decision.Proceed);
            Assert.IsTrue(decision.Recorded);
            var text = stdout.ToString();
            var terms = text.IndexOf("PolyForm", StringComparison.Ordinal);
            var prompt = text.IndexOf("[y/N]", StringComparison.Ordinal);
            Assert.IsTrue(terms >= 0, text);
            Assert.IsTrue(prompt > terms, text);
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetIn(previousIn);
        }
    }

    [TestMethod]
    public void Record_LeavesACorruptIdentityFileUntouched()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_identity)!);
        const string corrupt = "{ not json, \"tag\":\"8.0.11\", \"channel\":\"stable\" }";
        File.WriteAllText(_identity, corrupt);

        PlusLicense.Record(_identity);
        CliLicenseNotice.Record(_identity);

        Assert.AreEqual(corrupt, File.ReadAllText(_identity));
        Assert.AreEqual(0, Directory.GetFiles(Path.GetDirectoryName(_identity)!, "*.tmp").Length);
    }

    [TestMethod]
    public void Record_LeavesANonObjectIdentityFileUntouched()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_identity)!);
        File.WriteAllText(_identity, "[\"tag\"]");

        PlusLicense.Record(_identity);

        Assert.AreEqual("[\"tag\"]", File.ReadAllText(_identity));
    }

    [TestMethod]
    public void Record_WritesAtomicallyAndKeepsExistingKeys()
    {
        var parent = Path.GetDirectoryName(_identity)!;
        Assert.IsFalse(Directory.Exists(parent));

        PlusLicense.Record(_identity);

        Assert.IsTrue(PlusLicense.IsAccepted(_identity));
        Assert.AreEqual(0, Directory.GetFiles(parent, "*.tmp").Length);
        var text = File.ReadAllText(_identity);
        StringAssert.Contains(text, PlusLicense.CurrentVersion);

        CliLicenseNotice.Record(_identity);
        Assert.IsTrue(CliLicenseNotice.IsRecorded(_identity));
        Assert.IsTrue(PlusLicense.IsAccepted(_identity), "the CLI notice must not drop Plus acceptance");
        Assert.AreEqual(0, Directory.GetFiles(parent, "*.tmp").Length);
    }

    [TestMethod]
    public void ShowOnce_RemembersAnIoFailureAndDoesNotSpam()
    {
        CliLicenseNotice.ResetRecordFailureForTests();
        var blocker = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(blocker, "x");
        var identity = Path.Combine(blocker, "installed-release.json");
        var lines = new List<string>();

        CliLicenseNotice.ShowOnce(lines.Add, identity);
        CliLicenseNotice.ShowOnce(lines.Add, identity);

        Assert.AreEqual(1, lines.Count, "a failed record must not print the notice again in this process");
        StringAssert.Contains(lines[0], "AS IS");
        Assert.AreEqual("x", File.ReadAllText(blocker));
        CliLicenseNotice.ResetRecordFailureForTests();
    }

    [TestMethod]
    public async Task Program_PutsTheNoticeOnStderrAndStillExitsWithTheCommandCode()
    {
        CliLicenseNotice.ResetRecordFailureForTests();
        var previous = CliLicenseNotice.IdentityPathForTests;
        var identity = Path.Combine(_root, "cli-notice", "installed-release.json");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var previousOut = Console.Out;
        var previousErr = Console.Error;
        try
        {
            CliLicenseNotice.IdentityPathForTests = identity;
            await AsyncConsole.FlushAsync();
            Console.SetOut(TextWriter.Synchronized(stdout));
            Console.SetError(TextWriter.Synchronized(stderr));

            var code = await Program.Main(["version"]);
            await AsyncConsole.FlushAsync();

            Assert.AreEqual(0, code);
            var outText = stdout.ToString();
            var errText = stderr.ToString();
            StringAssert.Contains(outText, "Cli:");
            Assert.IsFalse(outText.Contains("AS IS", StringComparison.Ordinal), outText);
            StringAssert.Contains(errText, "AS IS");
            Assert.IsTrue(CliLicenseNotice.IsRecorded(identity));

            var again = await Program.Main(["version"]);
            await AsyncConsole.FlushAsync();
            Assert.AreEqual(0, again);
            Assert.AreEqual(1, Count(stderr.ToString(), "This notice is shown once"));
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousErr);
            CliLicenseNotice.IdentityPathForTests = previous;
            CliLicenseNotice.ResetRecordFailureForTests();
        }
    }

    [TestMethod]
    public void IdentityPath_HonorsXdgDataHome()
    {
        var previousXdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var previousHook = CliLicenseNotice.IdentityPathForTests;
        var xdg = Path.Combine(_root, "xdg-data");
        try
        {
            CliLicenseNotice.IdentityPathForTests = null;
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", xdg);

            var expected = OperatingSystem.IsWindows()
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TitaniumCli",
                    "installed-release.json")
                : Path.Combine(xdg, "TitaniumCli", "installed-release.json");

            Assert.AreEqual(expected, CliLicenseNotice.IdentityPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previousXdg);
            CliLicenseNotice.IdentityPathForTests = previousHook;
        }
    }

    [TestMethod]
    public void IdentityPath_FallsBackToLocalApplicationData_WhenXdgUnsetOrRelative()
    {
        var previousXdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var previousHook = CliLicenseNotice.IdentityPathForTests;
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TitaniumCli",
            "installed-release.json");
        try
        {
            CliLicenseNotice.IdentityPathForTests = null;

            Environment.SetEnvironmentVariable("XDG_DATA_HOME", null);
            Assert.AreEqual(expected, CliLicenseNotice.IdentityPath);

            // A relative XDG_DATA_HOME is invalid and must be ignored.
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", "relative");
            Assert.AreEqual(expected, CliLicenseNotice.IdentityPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previousXdg);
            CliLicenseNotice.IdentityPathForTests = previousHook;
        }
    }

    private static int Count(string text, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }
}

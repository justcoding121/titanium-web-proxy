using Titanium.Cli.Admin;
using Titanium.Cli.Config;
using Titanium.Cli.Http3;
using Titanium.Cli.Scripting;
using Titanium.Cli.Service;
using Titanium.Cli.Updates;
using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.Scripting;

namespace Titanium.Cli;

internal static class Program
{
    internal static void ApplyMacSocketDefaults(bool macOS, Func<string, string?> read, Action<string, string> write)
    {
        if (!macOS)
        {
            return;
        }

        SetIfEmpty(read, write, "DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS", "1");
        SetIfEmpty(read, write, "DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT", "1");
        SetIfEmpty(read, write, "DOTNET_ThreadPool_UnfairSemaphoreSpinLimit", "0");
    }

    private static void SetIfEmpty(Func<string, string?> read, Action<string, string> write, string name, string value)
    {
        if (string.IsNullOrEmpty(read(name)))
        {
            write(name, value);
        }
    }

    public static async Task<int> Main(string[] args)
    {
        // SocketAsyncEngine reads these from the environment the first time a socket engine
        // is created. Set them before any network type loads. The thread-pool spin limit is
        // read by the runtime at process start, so this export only reaches processes spawned
        // after Main; the probe sets it on macOS children before they start.
        ApplyMacSocketDefaults(OperatingSystem.IsMacOS(), Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable);

        args = PrivilegePrompt.TakeInternalArgs(args);
        PrivilegePrompt.TryAttachParentConsole();

        // Framework-dependent macOS Debug: make app-local libmsquic visible to QuicListener.
        // On Linux, leftover root-owned OpenSSL beside MsQuic must stop before MsQuic loads.
        var blockedOpenSsl = Http3NativeBootstrap.EnsureAppLocalMsQuicVisible(args);
        if (blockedOpenSsl.Count > 0)
        {
            AsyncConsole.WriteError(Http3NativeBootstrap.FormatBlockedOpenSslMessage(blockedOpenSsl));
            return 1;
        }

        // Before any configuration is loaded, so kind: lua / kind: wasm plugins resolve. Registration is lazy: no native
        // library loads until a configuration names a script kind.
        ScriptingBootstrap.Register();

        // MIT disclaimer, once per terms version. A failure to record it must not stop the command.
        try
        {
            CliLicenseNotice.ShowOnce(AsyncConsole.WriteError);
        }
        catch (Exception)
        {
            // The proxy still runs when the notice cannot be shown.
        }

        try
        {
            if (args.Length == 0)
            {
                PrintHelp();
                return 1;
            }

            var command = args[0].ToLowerInvariant();
            try
            {
                return command switch
                {
                    "run" => await RunCommand.ExecuteAsync(args),
                    "reload" => await ReloadCommand.ExecuteAsync(args),
                    "restart" => await RestartCommand.ExecuteAsync(args),
                    "test" => await TestCommand.ExecuteAsync(args),
                    "healthcheck" => await HealthcheckCommand.ExecuteAsync(args),
                    "version" => await VersionCommand.ExecuteAsync(args),
                    "update" => await UpdateCommand.ExecuteAsync(args),
                    "http3-deps" => await Http3DepsCommand.ExecuteAsync(args),
                    "scripting-deps" => await ScriptingDepsCommand.ExecuteAsync(args),
                    "service" => await ServiceCommand.ExecuteAsync(args),
                    "plus" => await PlusCommand.ExecuteAsync(args),
                    "help" or "-h" or "--help" => PrintHelp(),
                    _ => await UnknownAsync(command),
                };
            }
            catch (Exception ex)
            {
                AsyncConsole.WriteError(ex.Message);
                return 1;
            }
        }
        finally
        {
            await AsyncConsole.FlushAsync();
        }
    }

    private static int PrintHelp()
    {
        AsyncConsole.WriteLine("""
            Titanium Web Proxy CLI

            Usage:
              titanium run -c <config> [-v|--verbose] [--service] [--watch] [--managed-stack [true|false]]
              titanium reload -c <config>
              titanium restart -c <config>   (Linux hot restart)
              titanium test -c <config>
              titanium healthcheck (-c <config> | --url <url>)
              titanium version [--check] [--plus] [--channel beta]
              titanium update [--plus] [--remove-plus] [--channel beta]
              titanium http3-deps status|install
              titanium scripting-deps status|install
              titanium service install|uninstall|start|stop|restart|status
              titanium plus hash-password [--user <name>] [--role operator|viewer] [password]

            Nested help: titanium <command> --help
            """);
        CliHelp.WriteDocsFooter();
        return 0;
    }

    private static Task<int> UnknownAsync(string command)
    {
        AsyncConsole.WriteError($"Unknown command: {command}");
        PrintHelp();
        return Task.FromResult(1);
    }
}

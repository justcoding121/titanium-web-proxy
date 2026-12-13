using System;
using System.Runtime.CompilerServices;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     macOS socket-engine defaults. The socket engine reads these the first time it is created, so a
///     module initializer publishes them before any proxy type runs. Explicit process values are left alone.
/// </summary>
internal static class MacSocketDefaults
{
    internal const string InlineCompletionsVariable = "DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS";
    internal const string ThreadCountVariable = "DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT";

    internal static void Apply(bool macOS, Func<string, string?> read, Action<string, string> write)
    {
        if (!macOS)
            return;

        SetIfEmpty(read, write, InlineCompletionsVariable, "1");
        SetIfEmpty(read, write, ThreadCountVariable, "1");
    }

    // Library hosts never execute Program.Main. The initializer publishes the socket defaults
    // before SocketAsyncEngine is created; CA2255 is the library-vs-app guidance this call is for.
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Initialize()
    {
        Apply(OperatingSystem.IsMacOS(), Environment.GetEnvironmentVariable, Environment.SetEnvironmentVariable);
    }
#pragma warning restore CA2255

    private static void SetIfEmpty(Func<string, string?> read, Action<string, string> write, string name, string value)
    {
        if (string.IsNullOrEmpty(read(name)))
            write(name, value);
    }
}

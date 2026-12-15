using Titanium.Web.Proxy.Http3;
using Titanium.Web.Proxy.RpsLoadProbe;

// macOS SslStream stays on Secure Transport, which cannot do TLS 1.3, unless this
// opt-in is set before the first handshake. .NET 11 then uses Network.framework for
// a client and for a server that has a certificate, when the protocol list is the
// default or TLS 1.2+1.3. The RPS rows already use that list, so they negotiate
// TLS 1.3 on Mac the same way Windows and Linux do. Children inherit the variable.
//
// An explicit DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK is honoured rather than
// overwritten, so a run can deliberately select Secure Transport (=0) for diagnosis.
// Overwriting it here made every "=0" experiment silently run as =1.
//
// The origin child is the exception: ChildProcessStack starts it with the variable at
// "0" because Network.framework cannot serve concurrent TLS handshakes (see the
// remarks on ChildProcessStack.OriginChildEnv).
if (OperatingSystem.IsMacOS())
{
    var requested = Environment.GetEnvironmentVariable(TitaniumCliHost.NetworkFrameworkEnvironmentVariable);
    if (string.IsNullOrEmpty(requested))
    {
        AppContext.SetSwitch("System.Net.Security.UseNetworkFramework", true);
        Environment.SetEnvironmentVariable(TitaniumCliHost.NetworkFrameworkEnvironmentVariable, "1");
    }
    else
    {
        AppContext.SetSwitch("System.Net.Security.UseNetworkFramework",
            requested.Trim() is "1" or "true" or "True");
    }
}

// Framework-dependent macOS: make app-local libmsquic visible to QuicListener
// (same reexec as CLI). Without this, H3 arms skip on Darwin ("QuicListener is not supported").
AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
var blockedOpenSsl = Http3NativeBootstrap.EnsureAppLocalMsQuicVisible(args);
if (blockedOpenSsl.Count > 0)
{
    Console.Error.WriteLine(Http3NativeBootstrap.FormatBlockedOpenSslMessage(blockedOpenSsl));
    return 1;
}

return Cli.Run(args);

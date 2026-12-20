using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Titanium.Web.Proxy.IntegrationTests.Setup;

// set up an ASP.NET Core test server
public class TestServer : IDisposable
{
    private readonly IHost host;

    private Func<HttpContext, Task> requestHandler = null!;
    private Func<ConnectionContext, Task> tcpRequestHandler = null!;

    public TestServer(X509Certificate2 serverCertificate, bool requireMutualTls)
    {
        host = Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration((_, config) =>
            {
                // This test host reads no appsettings. Drop the file configuration sources so each
                // TestServer does not allocate a FileSystemWatcher (one inotify instance on Linux).
                // With ~100+ [TestClass]es each creating a TestServer, the default reloadOnChange
                // providers exhaust the 128-instance inotify limit and the suite hangs.
                foreach (var source in config.Sources.OfType<FileConfigurationSource>().ToList())
                {
                    config.Sources.Remove(source);
                }
            })
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddDebug();
                logging.SetMinimumLevel(LogLevel.Trace);
            })
            .ConfigureWebHostDefaults(webBuilder =>
            {
                webBuilder.UseStartup(x => new Startup(() => requestHandler));
                webBuilder.ConfigureKestrel(options =>
                {
                    options.Listen(IPAddress.Loopback, 0);
                    if (requireMutualTls)
                    {
                        options.ConfigureHttpsDefaults(options =>
                        {
                            options.ClientCertificateValidation = (certificate, chain, errors) =>
                            {
                                return true;
                            };
                            options.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                        });
                    }

                    options.Listen(IPAddress.Loopback, 0, listenOptions =>
                    {
                        // TestCertificateAuthority.ServerCertificate vends a fresh, independent
                        // X509Certificate2 each time (backed by cached PKCS12 bytes), so the server host
                        // can safely dispose it without affecting any other TestServer instance.
                        listenOptions.UseHttps(serverCertificate);
                    });
                    options.Listen(IPAddress.Loopback, 0, listenOptions =>
                    {
                        listenOptions.Run(context =>
                        {
                            if (tcpRequestHandler == null)
                            {
                                throw new Exception("Test server not configured to handle tcp request.");
                            }

                            return tcpRequestHandler(context);
                        });
                    });
                });
            })
            .Build();

        host.Start();

        var addresses = host.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.ToArray();

        HttpListeningPort = new Uri(addresses[0]).Port;
        HttpsListeningPort = new Uri(addresses[1]).Port;
        TcpListeningPort = new Uri(addresses[2]).Port;
    }

    public string ListeningHttpUrl => $"http://localhost:{HttpListeningPort}";
    public string ListeningHttpsUrl => $"https://localhost:{HttpsListeningPort}";
    public string ListeningTcpUrl => $"http://localhost:{TcpListeningPort}";

    public int HttpListeningPort { get; }
    public int HttpsListeningPort { get; }
    public int TcpListeningPort { get; }

    public void Dispose()
    {
        host.StopAsync().Wait();
        host.Dispose();
        GC.SuppressFinalize(this);
    }

    public void HandleRequest(Func<HttpContext, Task> requestHandler)
    {
        this.requestHandler = requestHandler;
    }

    public void HandleTcpRequest(Func<ConnectionContext, Task> tcpRequestHandler)
    {
        this.tcpRequestHandler = tcpRequestHandler;
    }

    private class Startup
    {
        private readonly Func<Func<HttpContext, Task>> requestHandler;

        public Startup(Func<Func<HttpContext, Task>> requestHandler)
        {
            this.requestHandler = requestHandler;
        }

        public void Configure(IApplicationBuilder app)
        {
            app.Run(context =>
            {
                if (requestHandler == null)
                {
                    throw new Exception("Test server not configured to handle request.");
                }

                return requestHandler()(context);
            });
        }

        public static void ConfigureServices(IServiceCollection services)
        {
        }
    }
}

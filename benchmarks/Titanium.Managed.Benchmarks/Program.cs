using System;
using BenchmarkDotNet.Running;

namespace Titanium.Managed.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("Pass BenchmarkDotNet arguments, or 'probe' with alloc, rsa, idle, storm, machine, quic, quic-loop, quic-cell, quic-handshake, quic-floor, gcm-micro, or quic-trace (build with -p:QuicTrace=true).");
            return;
        }

        if (string.Equals(args[0], "probe", StringComparison.Ordinal))
        {
            var rest = new string[args.Length - 1];
            Array.Copy(args, 1, rest, 0, rest.Length);
            if (rest.Length > 0 && string.Equals(rest[0], "crossproto", StringComparison.Ordinal))
            {
                CrossProtocolSanity.Run();
                return;
            }

            ProbeCommand.Run(rest);
            return;
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}

using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.ClassLevel)]

internal static class XdsTestThreadPool
{
    [ModuleInitializer]
    internal static void RaiseMinThreads()
    {
        ThreadPool.GetMinThreads(out var worker, out var io);
        var target = Math.Max(worker, Environment.ProcessorCount * 8);
        ThreadPool.SetMinThreads(target, Math.Max(io, target));
    }
}

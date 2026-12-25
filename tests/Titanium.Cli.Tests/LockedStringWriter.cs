using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Titanium.Cli.Tests;

internal sealed class LockedStringWriter : TextWriter
{
    private readonly StringBuilder _builder = new();
    private readonly object _gate = new();

    public override Encoding Encoding => Encoding.Unicode;

    public override void Write(char value)
    {
        lock (_gate)
        {
            _builder.Append(value);
        }
    }

    public override void Write(char[]? buffer, int index, int count)
    {
        lock (_gate)
        {
            _builder.Append(buffer, index, count);
        }
    }

    public override void Write(ReadOnlySpan<char> buffer)
    {
        lock (_gate)
        {
            _builder.Append(buffer);
        }
    }

    public override void Write(string? value)
    {
        lock (_gate)
        {
            _builder.Append(value);
        }
    }

    public override void Write(StringBuilder? value)
    {
        lock (_gate)
        {
            _builder.Append(value);
        }
    }

    public override void WriteLine()
    {
        lock (_gate)
        {
            _builder.Append(CoreNewLine);
        }
    }

    public override void WriteLine(char value)
    {
        lock (_gate)
        {
            _builder.Append(value).Append(CoreNewLine);
        }
    }

    public override void WriteLine(char[]? buffer, int index, int count)
    {
        lock (_gate)
        {
            _builder.Append(buffer, index, count).Append(CoreNewLine);
        }
    }

    public override void WriteLine(ReadOnlySpan<char> buffer)
    {
        lock (_gate)
        {
            _builder.Append(buffer).Append(CoreNewLine);
        }
    }

    public override void WriteLine(string? value)
    {
        lock (_gate)
        {
            _builder.Append(value).Append(CoreNewLine);
        }
    }

    public override Task WriteAsync(char value)
    {
        Write(value);
        return Task.CompletedTask;
    }

    public override Task WriteAsync(string? value)
    {
        Write(value);
        return Task.CompletedTask;
    }

    public override Task WriteAsync(char[]? buffer, int index, int count)
    {
        Write(buffer, index, count);
        return Task.CompletedTask;
    }

    public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        lock (_gate)
        {
            _builder.Append(buffer.Span);
        }

        return Task.CompletedTask;
    }

    public override Task WriteLineAsync()
    {
        WriteLine();
        return Task.CompletedTask;
    }

    public override Task WriteLineAsync(char value)
    {
        WriteLine(value);
        return Task.CompletedTask;
    }

    public override Task WriteLineAsync(string? value)
    {
        WriteLine(value);
        return Task.CompletedTask;
    }

    public override Task WriteLineAsync(char[]? buffer, int index, int count)
    {
        WriteLine(buffer, index, count);
        return Task.CompletedTask;
    }

    public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        lock (_gate)
        {
            _builder.Append(buffer.Span).Append(CoreNewLine);
        }

        return Task.CompletedTask;
    }

    public override string ToString()
    {
        lock (_gate)
        {
            return _builder.ToString();
        }
    }
}

using System;

namespace Titanium.Web.Proxy.Pac;

/// <summary>
///     Thrown when a proxy auto-configuration script cannot be parsed, calls something that does not
///     exist, or exceeds one of its <see cref="PacScriptLimits" />.
///     <para>
///         This is a script fault, not a transport fault: the caller is expected to fall back to
///         <c>DIRECT</c> (or the platform resolver) rather than fail the request.
///     </para>
/// </summary>
public sealed class PacScriptException : Exception
{
    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The fault description.</param>
    public PacScriptException(string message) : base(message)
    {
    }

    /// <summary>Creates the exception with a message and an inner cause.</summary>
    /// <param name="message">The fault description.</param>
    /// <param name="innerException">The underlying failure.</param>
    public PacScriptException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

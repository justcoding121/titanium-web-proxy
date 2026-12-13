using System;

namespace Titanium.Web.Proxy.Network.WinAuth;

/// <summary>
///     Recognizes the platform failures that mean "the directory refused to delegate this identity",
///     as opposed to a wrong password or an unreachable origin.
///     <para>
///         A delegation denial is terminal: no retry, no extra handshake leg, and no fallback to the
///         process identity can succeed, because the decision was made by the directory (or by the
///         service account's own restrictions) and not by anything the client can change. The proxy uses
///         this to stop the loop and report a structured diagnostic instead of bouncing 401s.
///     </para>
/// </summary>
internal static class KerberosDelegationFailure
{
    /// <summary><c>SEC_E_NO_IMPERSONATION</c>: the supplied token cannot be impersonated for S4U2Proxy.</summary>
    internal const int SecENoImpersonation = unchecked((int)0x8009030E);

    /// <summary><c>SEC_E_LOGON_DENIED</c>: the directory rejected the S4U2Self logon.</summary>
    internal const int SecELogonDenied = unchecked((int)0x8009030C);

    /// <summary><c>SEC_E_BAD_BINDINGS</c>: the token's channel binding does not match the peer endpoint.</summary>
    internal const int SecEBadBindings = unchecked((int)0x80090346);

    /// <summary><c>SEC_E_WRONG_PRINCIPAL</c>: the service ticket is for a different SPN than requested.</summary>
    internal const int SecEWrongPrincipal = unchecked((int)0x80090322);

    /// <summary><c>SEC_E_TARGET_UNKNOWN</c>: the delegation target SPN is not registered.</summary>
    internal const int SecETargetUnknown = unchecked((int)0x80090303);

    /// <summary><c>ERROR_PRIVILEGE_NOT_HELD</c>: the service account lacks the delegation/protocol-transition right.</summary>
    internal const int ErrorPrivilegeNotHeld = 1314;

    /// <summary><c>ERROR_ACCESS_DENIED</c>: the account is not permitted to act for the client.</summary>
    internal const int ErrorAccessDenied = 5;

    /// <summary>
    ///     <c>KDC_ERR_POLICY</c>: directory policy forbids the requested S4U operation, which is how a
    ///     Protected Users member (or an account with "sensitive and cannot be delegated") is refused.
    /// </summary>
    internal const int KrbErrPolicy = 12;

    /// <summary><c>KDC_ERR_CLIENT_REVOKED</c>: the client account is disabled, locked, or otherwise revoked.</summary>
    internal const int KrbErrClientRevoked = 18;

    /// <summary>
    ///     <c>KRB_ERR_S4U_DELEGATION_DENIED</c>: a KDC-reported rejection of the S4U2Proxy step. Some
    ///     implementations surface this Kerberos error table code inside the platform failure rather than
    ///     mapping it onto a distinct <c>SEC_E_*</c> value.
    /// </summary>
    internal const int KrbErrS4uDelegationDenied = 0x3F;

    private static readonly string[] DelegationDenialFragments =
    {
        "no impersonation",
        "cannot be delegated",
        "not allowed to delegate",
        "delegation denied",
        "delegation is forbidden",
        "privilege not held",
        "kdc_err_policy",
        "client revoked",
        "sensitive and cannot be delegated",
        "protected users"
    };

    /// <summary>
    ///     True when <paramref name="nativeStatus" /> is one of the documented delegation-denial codes.
    /// </summary>
    internal static bool IsDelegationDenialStatus(int nativeStatus)
    {
        return nativeStatus switch
        {
            SecENoImpersonation or SecELogonDenied or SecEBadBindings or SecEWrongPrincipal
                or SecETargetUnknown or ErrorPrivilegeNotHeld or ErrorAccessDenied
                or KrbErrPolicy or KrbErrClientRevoked or KrbErrS4uDelegationDenied => true,
            _ => false
        };
    }

    /// <summary>
    ///     True when an exception represents a delegation denial. Matches on the platform status when the
    ///     exception carries one, and otherwise on the message text, because the provider wraps the native
    ///     failure in a generic <see cref="System.ComponentModel.Win32Exception" /> on some platforms.
    /// </summary>
    internal static bool IsDelegationDenial(Exception? exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is System.ComponentModel.Win32Exception win32 &&
                IsDelegationDenialStatus(win32.NativeErrorCode))
                return true;

            // Both an HRESULT and a raw Win32 code can arrive in HResult, so test it as each.
            if (IsDelegationDenialStatus(current.HResult)) return true;

            if (LooksLikeDelegationDenialText(current.Message)) return true;
        }

        return false;
    }

    /// <summary>
    ///     True when the text names a delegation denial. Used for providers that report the failure only as
    ///     a message, including the "sensitive account / Protected Users" wording.
    /// </summary>
    internal static bool LooksLikeDelegationDenialText(string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;

        foreach (var fragment in DelegationDenialFragments)
        {
            if (message.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>Extracts a native status from an exception chain, when one is present.</summary>
    internal static int? TryGetNativeStatus(Exception? exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is System.ComponentModel.Win32Exception win32) return win32.NativeErrorCode;

            // 0 is "no status" for both an uninitialized HRESULT and Success.
            if (current.HResult != 0 && IsDelegationDenialStatus(current.HResult)) return current.HResult;
        }

        return exception?.HResult is int hresult and not 0 ? hresult : null;
    }
}

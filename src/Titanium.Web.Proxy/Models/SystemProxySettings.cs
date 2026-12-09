using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy;

/// <summary>
///     Options applied when configuring an explicit endpoint as the Windows system proxy.
/// </summary>
public class SystemProxySettings
{
    private const string SubtractImplicitLoopbackRule = "<-loopback>";

    /// <summary>
    ///     Gets or sets whether loopback requests should use the proxy.
    /// </summary>
    /// <remarks>
    ///     This adds the WinINET <c>&lt;-loopback&gt;</c> rule. It only affects applications that honor compatible
    ///     Windows system proxy settings and can expose otherwise trusted local traffic to the proxy.
    /// </remarks>
    public bool ProxyLoopback { get; set; }

    /// <summary>
    ///     Gets or sets where the <c>&lt;-loopback&gt;</c> rule is placed in the bypass list.
    /// </summary>
    /// <remarks>
    ///     Ordering matters because rules are evaluated left-to-right; a subtractive rule such as
    ///     <c>&lt;-loopback&gt;</c> has a different effect before versus after a contradicting bypass rule.
    /// </remarks>
    public SystemProxyLoopbackPlacement ProxyLoopbackPlacement { get; set; } = SystemProxyLoopbackPlacement.First;

    /// <summary>
    ///     Gets or sets whether <see cref="ProxyLoopback"/> alone decides if the <c>&lt;-loopback&gt;</c> rule is applied.
    /// </summary>
    /// <remarks>
    ///     When <see langword="true"/>, any <c>&lt;-loopback&gt;</c> found in the existing bypass list or in
    ///     <see cref="BypassRules"/> is discarded, so <see cref="ProxyLoopback"/> <see langword="false"/> really
    ///     stops loopback going through the proxy even if a previous run left the rule behind.
    ///     Defaults to <see langword="false"/>: an existing or explicitly listed rule is kept as-is.
    /// </remarks>
    public bool ManageLoopbackRule { get; set; }

    /// <summary>
    ///     Gets additional WinINET host patterns that should bypass the proxy.
    /// </summary>
    public IList<string> BypassRules { get; } = new List<string>();

    /// <summary>
    ///     Gets or sets how <see cref="BypassRules"/> are combined with the current Windows system proxy bypass list.
    /// </summary>
    public SystemProxyBypassRuleMode BypassRuleMode { get; set; } = SystemProxyBypassRuleMode.Merge;

    /// <summary>
    ///     Builds the WinINET-style semicolon-separated bypass list that would be applied to the OS.
    /// </summary>
    public string BuildProxyOverride(string? currentProxyOverride) =>
        BuildProxyOverrideInternal(currentProxyOverride);

    /// <summary>
    ///     Validates the configured bypass rules, throwing when any rule is malformed.
    /// </summary>
    internal void Validate()
    {
        foreach (var rule in BypassRules)
        {
            if (string.IsNullOrWhiteSpace(rule))
                throw new ArgumentException("System proxy bypass rules cannot be null or empty.");

            if (rule.Contains(';'))
                throw new ArgumentException(
                    "Add each system proxy bypass rule separately; rules cannot contain semicolons.");
        }
    }

    internal string BuildProxyOverrideInternal(string? currentProxyOverride)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // WinINET walks left to right. An explicit localhost / 127.0.0.1 / ::1 after <-loopback>
        // puts loopback back on the bypass list, so ProxyLoopback would not actually proxy it.
        var omitExplicitLoopbackHosts = ProxyLoopback;

        if (ProxyLoopback && ProxyLoopbackPlacement == SystemProxyLoopbackPlacement.First)
            AddRule(result, seen, SubtractImplicitLoopbackRule);

        if (BypassRuleMode == SystemProxyBypassRuleMode.Merge && !string.IsNullOrWhiteSpace(currentProxyOverride))
            foreach (var rule in currentProxyOverride.Split(';'))
                AddRule(result, seen, rule, ManageLoopbackRule, omitExplicitLoopbackHosts);

        foreach (var rule in BypassRules)
            AddRule(result, seen, rule, ManageLoopbackRule, omitExplicitLoopbackHosts);

        if (ProxyLoopback && ProxyLoopbackPlacement == SystemProxyLoopbackPlacement.Last)
            AddRule(result, seen, SubtractImplicitLoopbackRule);

        return string.Join(";", result);
    }

    private static void AddRule(List<string> result, HashSet<string> seen, string? rule,
        bool skipLoopbackSubtract = false, bool skipExplicitLoopbackHosts = false)
    {
        if (string.IsNullOrWhiteSpace(rule)) return;

        var normalizedRule = rule.Trim();
        if (skipLoopbackSubtract &&
            normalizedRule.Equals(SubtractImplicitLoopbackRule, StringComparison.OrdinalIgnoreCase))
            return;

        if (skipExplicitLoopbackHosts && IsExplicitLoopbackHost(normalizedRule))
            return;

        if (seen.Add(normalizedRule)) result.Add(normalizedRule);
    }

    /// <summary>Hosts that re-bypass loopback when they appear after <c>&lt;-loopback&gt;</c>.</summary>
    private static bool IsExplicitLoopbackHost(string rule) =>
        rule.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || rule.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
        || rule.Equals("::1", StringComparison.OrdinalIgnoreCase)
        || rule.Equals("[::1]", StringComparison.OrdinalIgnoreCase);
}

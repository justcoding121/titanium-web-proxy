using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Titanium.Web.Proxy.Pac.Scripting;

/// <summary>
///     Evaluator for the proxy auto-configuration script subset. Every evaluation is bounded by
///     <see cref="PacScriptLimits" /> and sees the network only through
///     <see cref="IPacHostEnvironment" />, so a hostile or buggy script cannot block a request thread,
///     open a socket, or reach the file system.
/// </summary>
internal sealed class PacInterpreter
{
    private static readonly string[] Weekdays = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    private static readonly string[] Months =
    [
        "JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC",
    ];

    private readonly IPacHostEnvironment environment;
    private readonly PacScriptLimits limits;
    private readonly Dictionary<string, JsValue> globals = new(StringComparer.Ordinal);
    private readonly DateTimeOffset now;
    private List<Scope> scopes = [];
    private long steps;
    private int depth;

    private PacInterpreter(IPacHostEnvironment environment, PacScriptLimits limits, DateTimeOffset now)
    {
        this.environment = environment;
        this.limits = limits;
        this.now = now;
        RegisterHelpers();
    }

    /// <summary>
    ///     Parses <paramref name="source" /> and calls <paramref name="entryPoint" /> with the destination.
    /// </summary>
    /// <param name="source">The script text.</param>
    /// <param name="entryPoint">The function to call, usually <c>FindProxyForURL</c>.</param>
    /// <param name="url">The destination URL.</param>
    /// <param name="host">The destination host.</param>
    /// <param name="environment">The sandboxed network view.</param>
    /// <param name="limits">The evaluation budget.</param>
    /// <param name="now">The instant <c>new Date()</c> reports.</param>
    /// <returns>The function's return value as text, or <see langword="null" /> when it is not defined.</returns>
    /// <exception cref="PacScriptException">The script is invalid, over budget, or has no such function.</exception>
    public static string? Evaluate(
        string source,
        string entryPoint,
        Uri url,
        string host,
        IPacHostEnvironment environment,
        PacScriptLimits limits,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(entryPoint);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(limits);

        if (source.Length > limits.MaxScriptLength)
            throw new PacScriptException(
                $"Proxy auto-configuration script is {source.Length} characters, over the {limits.MaxScriptLength} limit.");

        var program = PacParser.Parse(source);
        var interpreter = new PacInterpreter(environment, limits, now);
        interpreter.Run(program);

        if (!interpreter.globals.TryGetValue(entryPoint, out var callable) || callable.Kind != JsKind.Function)
        {
            throw new PacScriptException(
                $"Proxy auto-configuration script does not define a '{entryPoint}' function.");
        }

        var result = interpreter.CallFunction(callable.Callable!,
            [JsValue.FromString(url.ToString()), JsValue.FromString(host)]);
        return result.Kind == JsKind.Undefined ? null : result.ToText();
    }

    private void Run(ProgramNode program)
    {
        scopes = [new Scope(null)];
        try
        {
            foreach (var statement in program.Body) Execute(statement);
        }
        catch (FlowSignalException)
        {
            // A top-level return/break/continue simply ends the script.
        }
    }

    private JsValue Execute(Node node)
    {
        Tick();
        switch (node)
        {
            case BlockNode block:
                ExecuteStatements(block.Body);
                return JsValue.Undefined;

            case ExprStatementNode expression:
                return Evaluate(expression.Expression);

            case VarDeclNode declaration:
                ExecuteDeclaration(declaration);
                return JsValue.Undefined;

            case FunctionDeclNode function:
                ExecuteFunctionDeclaration(function);
                return JsValue.Undefined;

            case ReturnNode returnNode:
                throw new FlowSignalException(FlowKind.Return,
                    returnNode.Value is null ? JsValue.Undefined : Evaluate(returnNode.Value));

            case IfNode branch:
                ExecuteIf(branch);
                return JsValue.Undefined;

            case WhileNode loop:
                ExecuteWhile(loop);
                return JsValue.Undefined;

            case ForNode forLoop:
                ExecuteFor(forLoop);
                return JsValue.Undefined;

            case BreakNode:
                throw new FlowSignalException(FlowKind.Break, JsValue.Undefined);

            case ContinueNode:
                throw new FlowSignalException(FlowKind.Continue, JsValue.Undefined);

            default:
                return Evaluate(node);
        }
    }

    private void ExecuteStatements(List<Node> statements)
    {
        foreach (var statement in statements) Execute(statement);
    }

    private void ExecuteDeclaration(VarDeclNode declaration)
    {
        var value = declaration.Initializer is null
            ? JsValue.Undefined
            : Evaluate(declaration.Initializer);
        Declare(declaration.Name, value);
    }

    private void ExecuteFunctionDeclaration(FunctionDeclNode function)
    {
        globals[function.Name] = JsValue.FromFunction(new JsScriptFunction(function, this));
    }

    private void ExecuteIf(IfNode branch)
    {
        if (Evaluate(branch.Condition).IsTruthy()) Execute(branch.Then);
        else if (branch.Otherwise is not null) Execute(branch.Otherwise);
    }

    private void ExecuteWhile(WhileNode loop)
    {
        while (Evaluate(loop.Condition).IsTruthy())
        {
            if (!ExecuteLoopBody(loop.Body)) break;
        }
    }

    private void ExecuteFor(ForNode forLoop)
    {
        if (forLoop.Initializer is not null) Execute(forLoop.Initializer);
        while (forLoop.Condition is null || Evaluate(forLoop.Condition).IsTruthy())
        {
            if (!ExecuteLoopBody(forLoop.Body)) break;
            if (forLoop.Increment is not null) Evaluate(forLoop.Increment);
        }
    }

    private bool ExecuteLoopBody(Node body)
    {
        try
        {
            Execute(body);
            return true;
        }
        catch (FlowSignalException signal) when (signal.Kind == FlowKind.Break)
        {
            return false;
        }
        catch (FlowSignalException signal) when (signal.Kind == FlowKind.Continue)
        {
            return true;
        }
    }

    private JsValue Evaluate(Node node)
    {
        Tick();
        switch (node)
        {
            case LiteralNode literal:
                return literal.Value;
            case IdentifierNode identifier:
                return Lookup(identifier.Name);
            case UnaryNode unary:
                return EvaluateUnary(unary);
            case BinaryNode binary:
                return EvaluateBinary(binary);
            case LogicalNode logical:
            {
                var left = Evaluate(logical.Left);
                if (logical.Op == "&&") return left.IsTruthy() ? Evaluate(logical.Right) : left;
                return left.IsTruthy() ? left : Evaluate(logical.Right);
            }

            case ConditionalNode conditional:
                return Evaluate(conditional.Condition).IsTruthy()
                    ? Evaluate(conditional.WhenTrue)
                    : Evaluate(conditional.WhenFalse);
            case AssignNode assignment:
                return EvaluateAssignment(assignment);
            case UpdateNode update:
                return EvaluateUpdate(update);
            case MemberNode member:
                return GetMember(Evaluate(member.Target), Evaluate(member.Name));
            case CallNode call:
                return EvaluateCall(call);
            case NewNode newNode:
                return EvaluateNew(newNode);
            case ArrayLiteralNode array:
                return EvaluateArrayLiteral(array);
            case ObjectLiteralNode objectLiteral:
                return EvaluateObjectLiteral(objectLiteral);

            case BlockNode or VarDeclNode or FunctionDeclNode or IfNode or ForNode or WhileNode or ReturnNode:
                return Execute(node);
            default:
                throw new PacScriptException($"Unsupported construct '{node.GetType().Name}'.");
        }
    }

    private JsValue EvaluateArrayLiteral(ArrayLiteralNode array)
    {
        var items = new List<JsValue>(array.Items.Count);
        foreach (var item in array.Items) items.Add(Evaluate(item));
        return JsValue.NewArray(items);
    }

    private JsValue EvaluateObjectLiteral(ObjectLiteralNode objectLiteral)
    {
        var created = JsValue.NewObject();
        foreach (var member in objectLiteral.Members)
            created.Properties![member.Key] = Evaluate(member.Value);
        return created;
    }

    private JsValue EvaluateUnary(UnaryNode node)
    {
        if (node.Op == "typeof")
        {
            // typeof on an undeclared name is the one place the language does not throw.
            var operand = node.Operand is IdentifierNode identifier
                ? TryLookup(identifier.Name) ?? JsValue.Undefined
                : Evaluate(node.Operand);
            return JsValue.FromString(operand.TypeName());
        }

        var value = Evaluate(node.Operand);
        return node.Op switch
        {
            "!" => JsValue.FromBoolean(!value.IsTruthy()),
            "-" => JsValue.FromNumber(-value.ToNumber()),
            "+" => JsValue.FromNumber(value.ToNumber()),
            _ => throw new PacScriptException($"Unsupported unary operator '{node.Op}'."),
        };
    }

    private JsValue EvaluateBinary(BinaryNode node)
    {
        var left = Evaluate(node.Left);
        var right = Evaluate(node.Right);

        switch (node.Op)
        {
            case "+":
                if (left.Kind == JsKind.String || right.Kind == JsKind.String)
                    return JsValue.FromString(left.ToText() + right.ToText());
                return JsValue.FromNumber(left.ToNumber() + right.ToNumber());
            case "-":
                return JsValue.FromNumber(left.ToNumber() - right.ToNumber());
            case "*":
                return JsValue.FromNumber(left.ToNumber() * right.ToNumber());
            case "/":
                return JsValue.FromNumber(left.ToNumber() / right.ToNumber());
            case "%":
            {
                var divisor = right.ToNumber();
                return JsValue.FromNumber(divisor == 0 ? double.NaN : left.ToNumber() % divisor);
            }

            case "===":
                return JsValue.FromBoolean(left.StrictEquals(right));
            case "!==":
                return JsValue.FromBoolean(!left.StrictEquals(right));
            case "==":
                return JsValue.FromBoolean(LooseEquals(left, right));
            case "!=":
                return JsValue.FromBoolean(!LooseEquals(left, right));
            case "<":
                return JsValue.FromBoolean(Compare(left, right) < 0);
            case ">":
                return JsValue.FromBoolean(Compare(left, right) > 0);
            case "<=":
                return JsValue.FromBoolean(Compare(left, right) <= 0);
            case ">=":
                return JsValue.FromBoolean(Compare(left, right) >= 0);
            default:
                throw new PacScriptException($"Unsupported binary operator '{node.Op}'.");
        }
    }

    private JsValue EvaluateAssignment(AssignNode node)
    {
        var incoming = Evaluate(node.Value);
        if (node.Op != "=")
        {
            var existing = ReadTarget(node.Target);
            if (node.Op == "+=")
            {
                incoming = existing.Kind == JsKind.String || incoming.Kind == JsKind.String
                    ? JsValue.FromString(existing.ToText() + incoming.ToText())
                    : JsValue.FromNumber(existing.ToNumber() + incoming.ToNumber());
            }
            else
            {
                incoming = JsValue.FromNumber(existing.ToNumber() - incoming.ToNumber());
            }
        }

        WriteTarget(node.Target, incoming);
        return incoming;
    }

    private JsValue EvaluateUpdate(UpdateNode node)
    {
        var existing = ReadTarget(node.Target);
        var updated = JsValue.FromNumber(existing.ToNumber() + (node.Op == "++" ? 1 : -1));
        WriteTarget(node.Target, updated);
        return node.Prefix ? updated : existing;
    }

    private JsValue ReadTarget(Node target) => target switch
    {
        IdentifierNode identifier => Lookup(identifier.Name),
        MemberNode member => GetMember(Evaluate(member.Target), Evaluate(member.Name)),
        _ => throw new PacScriptException("Assignment target is not a variable or property."),
    };

    private void WriteTarget(Node target, JsValue value)
    {
        switch (target)
        {
            case IdentifierNode identifier:
                Assign(identifier.Name, value);
                return;
            case MemberNode member:
            {
                var owner = Evaluate(member.Target);
                var name = Evaluate(member.Name).ToText();
                SetMember(owner, name, value);
                return;
            }

            default:
                throw new PacScriptException("Assignment target is not a variable or property.");
        }
    }

    private JsValue EvaluateCall(CallNode node)
    {
        JsValue[] arguments;
        JsFunction? function;
        if (node.Callee is MemberNode member)
        {
            var owner = Evaluate(member.Target);
            var name = Evaluate(member.Name).ToText();
            function = GetMember(owner, JsValue.FromString(name)).Callable;
            var bound = BindMethod(owner, name);
            if (bound is not null) function = bound;
        }
        else
        {
            function = Evaluate(node.Callee).Callable;
        }

        arguments = new JsValue[node.Arguments.Count];
        for (var i = 0; i < node.Arguments.Count; i++) arguments[i] = Evaluate(node.Arguments[i]);

        if (function is null) throw new PacScriptException("Attempted to call a value that is not a function.");
        return CallFunction(function, arguments);
    }

    private JsValue CallFunction(JsFunction function, JsValue[] arguments)
    {
        if (function is JsNativeFunction native) return native.Invoke(arguments);
        if (function is JsScriptFunction script)
        {
            depth++;
            if (depth > limits.MaxDepth)
                throw new PacScriptException(
                    $"Proxy auto-configuration script exceeded the call-depth limit of {limits.MaxDepth}.");

            var scope = new Scope(scopes.Count == 0 ? null : scopes[^1]);
            for (var i = 0; i < script.Declaration.Parameters.Count; i++)
            {
                scope.Values[script.Declaration.Parameters[i]] =
                    i < arguments.Length ? arguments[i] : JsValue.Undefined;
            }

            scopes.Add(scope);
            try
            {
                foreach (var statement in script.Declaration.Body.Body) Execute(statement);
                return JsValue.Undefined;
            }
            catch (FlowSignalException signal) when (signal.Kind == FlowKind.Return)
            {
                return signal.Value;
            }
            finally
            {
                scopes.RemoveAt(scopes.Count - 1);
                depth--;
            }
        }

        throw new PacScriptException("Attempted to call a value that is not a function.");
    }

    private JsValue EvaluateNew(NewNode node)
    {
        if (!node.TypeName.Equals("Date", StringComparison.Ordinal))
            throw new PacScriptException(
                $"The '{node.TypeName}' constructor is not available in the proxy auto-configuration sandbox.");

        // Every supplied argument expression is evaluated, as the language does, but only the first
        // value selects the instant. With no argument at all the clock supplies it.
        var instant = now;
        for (var i = 0; i < node.Arguments.Count; i++)
        {
            var argument = Evaluate(node.Arguments[i]);
            if (i == 0) instant = ResolveDateInstant(argument);
        }

        return JsValue.NewDate(new JsDate(instant));
    }

    /// <summary>Turns the first <c>new Date(...)</c> argument into an instant: a parsed string, epoch
    /// milliseconds, or the clock when the value is not a usable timestamp.</summary>
    private DateTimeOffset ResolveDateInstant(JsValue argument)
    {
        if (argument.Kind == JsKind.String &&
            DateTimeOffset.TryParse(argument.Text, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed;

        var milliseconds = argument.ToNumber();
        return double.IsNaN(milliseconds)
            ? now
            : DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds);
    }

    private static JsValue GetMember(JsValue target, JsValue name)
    {
        var key = name.ToText();

        if (target.Kind == JsKind.Array) return GetArrayMember(target, key);

        if (target.Kind == JsKind.String && key == "length")
            return JsValue.FromNumber(target.Text.Length);

        if (target.Kind == JsKind.Date && target.Date is not null)
            return GetDateMember(target.Date, key);

        if (target.Kind == JsKind.Object && target.Properties is not null &&
            target.Properties.TryGetValue(key, out var property))
        {
            return property;
        }

        return JsValue.Undefined;
    }

    private static JsValue GetArrayMember(JsValue target, string key)
    {
        var items = target.Items;
        if (items is null) return JsValue.Undefined;
        if (key == "length") return JsValue.FromNumber(items.Count);
        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            return index >= 0 && index < items.Count ? items[index] : JsValue.Undefined;
        return JsValue.Undefined;
    }

    private static JsValue GetDateMember(JsDate date, string key) => key switch
    {
        "getDay" or "getUTCDay" => JsValue.FromFunction(new JsNativeFunction(key, 0, _ => JsValue.FromNumber(date.Weekday))),
        "getMonth" or "getUTCMonth" => JsValue.FromFunction(new JsNativeFunction(key, 0, _ => JsValue.FromNumber(date.Month))),
        "getDate" or "getUTCDate" => JsValue.FromFunction(new JsNativeFunction(key, 0, _ => JsValue.FromNumber(date.Day))),
        "getFullYear" or "getUTCFullYear" => JsValue.FromFunction(new JsNativeFunction(key, 0, _ => JsValue.FromNumber(date.FullYear))),
        "getHours" or "getUTCHours" => JsValue.FromFunction(new JsNativeFunction(key, 0, _ => JsValue.FromNumber(date.Instant.Hour))),
        "getMinutes" or "getUTCMinutes" => JsValue.FromFunction(new JsNativeFunction(key, 0, _ => JsValue.FromNumber(date.Instant.Minute))),
        "getSeconds" or "getUTCSeconds" => JsValue.FromFunction(new JsNativeFunction(key, 0, _ => JsValue.FromNumber(date.Instant.Second))),
        "getTime" => JsValue.FromFunction(new JsNativeFunction(key, 0,
            _ => JsValue.FromNumber(date.Instant.ToUnixTimeMilliseconds()))),
        _ => JsValue.Undefined,
    };

    private static JsNativeFunction? BindMethod(JsValue owner, string name)
    {
        if (owner.Kind == JsKind.Array && name == "toString")
            return new JsNativeFunction(name, 0, _ => JsValue.FromString(owner.ToText()));

        if (owner.Kind == JsKind.String) return BindStringMethod(owner, name);

        if (owner.Kind == JsKind.Number && name == "toString")
            return new JsNativeFunction(name, 0, _ => JsValue.FromString(owner.ToText()));

        return null;
    }

    private static JsNativeFunction? BindStringMethod(JsValue owner, string name)
    {
        switch (name)
        {
            case "indexOf":
                return new JsNativeFunction(name, 1, arguments =>
                {
                    var needle = arguments.Length > 0 ? arguments[0].ToText() : string.Empty;
                    return JsValue.FromNumber(owner.Text.IndexOf(needle, StringComparison.Ordinal));
                });
            case "toLowerCase":
                return new JsNativeFunction(name, 0, _ => JsValue.FromString(owner.Text.ToLowerInvariant()));
            case "toUpperCase":
                return new JsNativeFunction(name, 0, _ => JsValue.FromString(owner.Text.ToUpperInvariant()));
            case "substring":
                return new JsNativeFunction(name, 2, arguments => Substring(owner.Text, arguments));
            case "toString":
                return new JsNativeFunction(name, 0, _ => JsValue.FromString(owner.Text));
            default:
                return null;
        }
    }

    private static JsValue Substring(string text, JsValue[] arguments)
    {
        var start = arguments.Length > 0 ? (int)arguments[0].ToNumber() : 0;
        var end = arguments.Length > 1 && !double.IsNaN(arguments[1].ToNumber())
            ? (int)arguments[1].ToNumber()
            : text.Length;
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, 0, text.Length);
        if (start > end) (start, end) = (end, start);
        return JsValue.FromString(text[start..end]);
    }

    private static void SetMember(JsValue target, string name, JsValue value)
    {
        if (target.Kind == JsKind.Array && target.Items is not null)
        {
            if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 0)
            {
                while (target.Items.Count <= index) target.Items.Add(JsValue.Undefined);
                target.Items[index] = value;
            }

            return;
        }

        if (target.Kind == JsKind.Object && target.Properties is not null) target.Properties[name] = value;
    }

    private void Declare(string name, JsValue value)
    {
        if (scopes.Count == 0) scopes = [new Scope(null)];
        scopes[^1].Values[name] = value;
    }

    private void Assign(string name, JsValue value)
    {
        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            if (!scopes[i].Values.ContainsKey(name)) continue;
            scopes[i].Values[name] = value;
            return;
        }

        // An implicit global, which is how a PAC script declares anything it forgot to declare.
        globals[name] = value;
    }

    private JsValue Lookup(string name)
    {
        var value = TryLookup(name);
        if (value is not null) return value;
        throw new PacScriptException($"'{name}' is not defined.");
    }

    private JsValue? TryLookup(string name)
    {
        for (var i = scopes.Count - 1; i >= 0; i--)
        {
            if (scopes[i].Values.TryGetValue(name, out var value)) return value;
        }

        return globals.TryGetValue(name, out var global) ? global : null;
    }

    private void Tick()
    {
        steps++;
        if (steps > limits.MaxSteps)
            throw new PacScriptException(
                $"Proxy auto-configuration script exceeded the step limit of {limits.MaxSteps}.");
    }

    private static bool LooseEquals(JsValue left, JsValue right)
    {
        if (left.Kind == right.Kind) return left.StrictEquals(right);
        if (left.Kind is JsKind.Null or JsKind.Undefined || right.Kind is JsKind.Null or JsKind.Undefined)
            return left.Kind is JsKind.Null or JsKind.Undefined && right.Kind is JsKind.Null or JsKind.Undefined;

        // Comparing both sides as text is what <c>==</c> does once either side is a string; the value
        // kinds reach text through their own coercion, so "7" == 7 and null == undefined both hold.
        if (left.Kind == JsKind.String || right.Kind == JsKind.String) return left.ToText() == right.ToText();
        return JsValue.NumbersEqual(left.ToNumber(), right.ToNumber());
    }

    private static int Compare(JsValue left, JsValue right)
    {
        if (left.Kind == JsKind.String && right.Kind == JsKind.String)
            return string.CompareOrdinal(left.Text, right.Text);

        var a = left.ToNumber();
        var b = right.ToNumber();
        if (double.IsNaN(a) || double.IsNaN(b)) return -1;
        return a.CompareTo(b);
    }

    private void RegisterHelpers()
    {
        RegisterDomainHelpers();
        RegisterAddressHelpers();
        RegisterResolverHelpers();
        RegisterRangeHelpers();

        AddNative("sortIpAddressList", 1, SortIpAddressList);
        AddNative("alert", 1, IgnoreAlert);
        AddNative("eval", 1, ForbidEval);

        // Numeric constants a script compares against, so `1 / 0 == Infinity` works rather than throwing
        // an undeclared-name fault.
        globals["Infinity"] = JsValue.FromNumber(double.PositiveInfinity);
        globals["NaN"] = JsValue.FromNumber(double.NaN);
    }

    private void RegisterDomainHelpers()
    {
        AddNative("isPlainHostName", 1, IsPlainHostName);
        AddNative("dnsDomainIs", 2, DnsDomainIs);
        AddNative("localHostOrDomainIs", 2, LocalHostOrDomainIs);
        AddNative("dnsDomainLevels", 1, DnsDomainLevels);
        AddNative("shExpMatch", 2, ShExpMatch);
    }

    private void RegisterAddressHelpers()
    {
        AddNative("isInNet", 3, IsInNet);
        AddNative("isInNetEx", 2, IsInNetEx);
        AddNative("convert_addr", 1, ConvertAddress);
    }

    private void RegisterResolverHelpers()
    {
        AddNative("isResolvable", 1, IsResolvable);
        AddNative("isResolvableEx", 1, IsResolvable);
        AddNative("dnsResolve", 1, DnsResolve);
        AddNative("dnsResolveEx", 1, DnsResolveEx);
        AddNative("myIpAddress", 0, MyIpAddress);
        AddNative("myIpAddressEx", 0, MyIpAddressEx);
    }

    private void RegisterRangeHelpers()
    {
        AddNative("weekdayRange", 3, WeekdayRange);
        AddNative("dateRange", 6, DateRange);
        AddNative("timeRange", 6, TimeRange);
    }

    private static JsValue IsPlainHostName(JsValue[] arguments) =>
        JsValue.FromBoolean(Arg(arguments, 0).ToText().IndexOf('.') < 0);

    private static JsValue DnsDomainIs(JsValue[] arguments)
    {
        var host = Arg(arguments, 0).ToText();
        var domain = Arg(arguments, 1).ToText();
        return JsValue.FromBoolean(domain.Length > 0 &&
                                   host.EndsWith(domain, StringComparison.OrdinalIgnoreCase));
    }

    private static JsValue LocalHostOrDomainIs(JsValue[] arguments)
    {
        var host = Arg(arguments, 0).ToText();
        var hostDom = Arg(arguments, 1).ToText();
        if (host.Equals(hostDom, StringComparison.OrdinalIgnoreCase)) return JsValue.True;
        return JsValue.FromBoolean(hostDom.StartsWith(host + ".", StringComparison.OrdinalIgnoreCase));
    }

    private static JsValue DnsDomainLevels(JsValue[] arguments)
    {
        var host = Arg(arguments, 0).ToText();
        var levels = 0;
        foreach (var c in host)
        {
            if (c == '.') levels++;
        }

        return JsValue.FromNumber(levels);
    }

    private static JsValue ShExpMatch(JsValue[] arguments) =>
        JsValue.FromBoolean(GlobMatch(Arg(arguments, 0).ToText(), Arg(arguments, 1).ToText()));

    private static JsValue IsInNet(JsValue[] arguments)
    {
        if (!TryAddress(Arg(arguments, 0).ToText(), out var address) ||
            !TryAddress(Arg(arguments, 1).ToText(), out var network) ||
            !TryAddress(Arg(arguments, 2).ToText(), out var mask))
        {
            return JsValue.False;
        }

        var left = address.GetAddressBytes();
        var right = network.GetAddressBytes();
        var other = mask.GetAddressBytes();

        if (left.Length != right.Length || left.Length != other.Length) return JsValue.False;

        for (var i = 0; i < left.Length; i++)
        {
            if ((left[i] & other[i]) != (right[i] & other[i])) return JsValue.False;
        }

        return JsValue.True;
    }

    private static JsValue IsInNetEx(JsValue[] arguments)
    {
        var address = Arg(arguments, 0).ToText().Trim();
        if (!TryAddress(address, out var candidate)) return JsValue.False;

        var normalized = Normalize(candidate);
        var prefixes = Arg(arguments, 1).ToText();
        foreach (var raw in prefixes.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryMatchPrefix(normalized, raw.Trim())) return JsValue.True;
        }

        return JsValue.False;
    }

    private static JsValue ConvertAddress(JsValue[] arguments)
    {
        if (!TryAddress(Arg(arguments, 0).ToText(), out var address)) return JsValue.FromNumber(0);
        var bytes = Normalize(address).GetAddressBytes();
        var value = 0d;
        foreach (var b in bytes) value = (value * 256) + b;
        return JsValue.FromNumber(value);
    }

    private JsValue IsResolvable(JsValue[] arguments) =>
        JsValue.FromBoolean(Resolve(Arg(arguments, 0).ToText()).Count > 0);

    private JsValue DnsResolve(JsValue[] arguments)
    {
        var addresses = Resolve(Arg(arguments, 0).ToText());
        return addresses.Count == 0 ? JsValue.False : JsValue.FromString(addresses[0].ToString());
    }

    private JsValue DnsResolveEx(JsValue[] arguments) =>
        JsValue.FromString(JoinAddresses(Resolve(Arg(arguments, 0).ToText())));

    private JsValue MyIpAddress(JsValue[] arguments)
    {
        _ = arguments;
        var local = environment.LocalAddresses;
        for (var i = 0; i < local.Count; i++)
        {
            if (local[i].AddressFamily == AddressFamily.InterNetwork)
                return JsValue.FromString(local[i].ToString());
        }

        return JsValue.FromString(local.Count > 0 ? local[0].ToString() : "127.0.0.1");
    }

    private JsValue MyIpAddressEx(JsValue[] arguments)
    {
        _ = arguments;
        return JsValue.FromString(JoinAddresses(environment.LocalAddresses));
    }

    private JsValue WeekdayRange(JsValue[] arguments) => JsValue.FromBoolean(IsWeekdayInRange(arguments));

    private JsValue DateRange(JsValue[] arguments) => JsValue.FromBoolean(IsDateInRange(arguments));

    private JsValue TimeRange(JsValue[] arguments) => JsValue.FromBoolean(IsTimeInRange(arguments));

    private static JsValue SortIpAddressList(JsValue[] arguments) =>
        JsValue.FromString(PacAddress.SortList(Arg(arguments, 0).ToText()));

    private static JsValue IgnoreAlert(JsValue[] arguments)
    {
        _ = arguments;
        return JsValue.Undefined;
    }

    private static JsValue ForbidEval(JsValue[] arguments)
    {
        _ = arguments;
        throw new PacScriptException(
            "eval is not available in the proxy auto-configuration sandbox.");
    }

    private void AddNative(string name, int arity, Func<JsValue[], JsValue> body) =>
        globals[name] = JsValue.FromFunction(new JsNativeFunction(name, arity, body));

    private static JsValue Arg(JsValue[] arguments, int index) =>
        index < arguments.Length ? arguments[index] : JsValue.Undefined;

    private IReadOnlyList<IPAddress> Resolve(string host) => environment.Resolve(host);

    private static string JoinAddresses(IReadOnlyList<IPAddress> addresses)
    {
        if (addresses.Count == 0) return string.Empty;

        var builder = new StringBuilder();
        for (var i = 0; i < addresses.Count; i++)
        {
            if (i > 0) builder.Append(';');
            builder.Append(addresses[i]);
        }

        return builder.ToString();
    }

    private static bool TryAddress(string text, out IPAddress address)
    {
        if (IPAddress.TryParse(text.Trim().Trim('[', ']'), out var parsed))
        {
            address = Normalize(parsed);
            return true;
        }

        address = IPAddress.None;
        return false;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool TryMatchPrefix(IPAddress candidate, string prefix)
    {
        var slash = prefix.IndexOf('/');
        if (slash < 0)
        {
            return TryAddress(prefix, out var single) && single.Equals(candidate);
        }

        if (!TryAddress(prefix[..slash], out var network)) return false;
        if (!int.TryParse(prefix[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var bits))
        {
            return false;
        }

        var networkBytes = network.GetAddressBytes();
        var candidateBytes = candidate.GetAddressBytes();
        if (networkBytes.Length != candidateBytes.Length) return false;
        if (bits < 0 || bits > networkBytes.Length * 8) return false;

        var fullBytes = bits / 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (networkBytes[i] != candidateBytes[i]) return false;
        }

        var remainder = bits % 8;
        if (remainder == 0) return true;

        var mask = (byte)(0xFF << (8 - remainder));
        return (networkBytes[fullBytes] & mask) == (candidateBytes[fullBytes] & mask);
    }

    /// <summary>Shell-style glob matching over the whole string, as <c>shExpMatch</c> specifies.</summary>
    internal static bool GlobMatch(string value, string pattern)
    {
        // Iterative two-pointer matcher: no recursion, so a pathological pattern cannot blow the stack.
        int v = 0, p = 0, star = -1, resume = 0;
        while (v < value.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == value[v]))
            {
                v++;
                p++;
                continue;
            }

            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                resume = v;
                continue;
            }

            if (star < 0) return false;
            p = star + 1;
            v = ++resume;
        }

        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private bool IsWeekdayInRange(JsValue[] arguments)
    {
        var (count, useGmt) = StripTimeZoneSuffix(arguments);
        if (count is < 1 or > 2) return false;

        var instant = useGmt ? now.ToUniversalTime() : now;
        var today = (int)instant.DayOfWeek;

        var first = WeekdayIndex(Arg(arguments, 0).ToText());
        if (first < 0) return false;
        if (count == 1) return today == first;

        var second = WeekdayIndex(Arg(arguments, 1).ToText());
        if (second < 0) return false;

        return first <= second ? today >= first && today <= second : today >= first || today <= second;
    }

    private bool IsDateInRange(JsValue[] arguments)
    {
        var (count, useGmt) = StripTimeZoneSuffix(arguments);
        var instant = useGmt ? now.ToUniversalTime() : now;

        // Each argument is a day (1-31), a month name, or a year (> 31). The sequence of kinds then
        // selects which of the documented forms was used.
        var kinds = new char[count];
        var values = new int[count];
        if (!TryClassifyDateArguments(arguments, count, kinds, values)) return false;

        var signature = new string(kinds);
        var day = instant.Day;
        var month = instant.Month - 1;
        var year = instant.Year;

        switch (signature)
        {
            case "D":
                return values[0] is >= 1 and <= 31 && day == values[0];
            case "DD":
                return day >= values[0] && day <= values[1];
            case "M":
                return month == values[0];
            case "MM":
                return InWrappedRange(month, values[0], values[1]);
            case "Y":
                return year == values[0];
            case "YY":
                return year >= values[0] && year <= values[1];
            case "DMDM":
                return InWrappedRange((month * 32) + day, (values[1] * 32) + values[0],
                    (values[3] * 32) + values[2]);
            case "DMY":
                return year == values[2] && month == values[1] && day == values[0];
            case "MYMY":
                return InWrappedRange((year * 12) + month, (values[1] * 12) + values[0],
                    (values[3] * 12) + values[2]);
            case "DMYDMY":
                return InWrappedRange(((year * 12) + month) * 32 + day,
                    ((values[2] * 12) + values[1]) * 32 + values[0],
                    ((values[5] * 12) + values[4]) * 32 + values[3]);
            default:
                return false;
        }
    }

    private static bool TryClassifyDateArguments(JsValue[] arguments, int count, char[] kinds, int[] values)
    {
        for (var i = 0; i < count; i++)
        {
            var argument = Arg(arguments, i);
            if (argument.Kind == JsKind.String)
            {
                var monthNumber = MonthIndex(argument.ToText());
                if (monthNumber < 0) return false;
                kinds[i] = 'M';
                values[i] = monthNumber;
                continue;
            }

            var number = (int)argument.ToNumber();
            if (number is > 31 and <= 9999)
            {
                kinds[i] = 'Y';
                values[i] = number;
            }
            else
            {
                kinds[i] = 'D';
                values[i] = number;
            }
        }

        return true;
    }

    private bool IsTimeInRange(JsValue[] arguments)
    {
        var (count, useGmt) = StripTimeZoneSuffix(arguments);
        var instant = useGmt ? now.ToUniversalTime() : now;
        var current = (instant.Hour * 3600) + (instant.Minute * 60) + instant.Second;

        static int Field(JsValue value) => double.IsNaN(value.ToNumber()) ? -1 : (int)value.ToNumber();

        if (count == 1)
        {
            var hour = Field(Arg(arguments, 0));
            return hour is >= 0 and < 24 && instant.Hour == hour;
        }

        // The documented forms are 2, 4, or 6 arguments (hour pairs, hour+minute pairs, or full triples).
        if (count is not (2 or 4 or 6)) return false;

        var half = count / 2;
        // 2 args: hours. 4 args: hours + minutes. 6 args: hours + minutes + seconds.
        var from = TimeSeconds(arguments, 0, half);
        var to = TimeSeconds(arguments, half, half);
        if (from < 0 || to < 0) return false;

        return InWrappedRange(current, from, to);
    }

    private static int TimeSeconds(JsValue[] arguments, int offset, int width)
    {
        var hour = (int)Arg(arguments, offset).ToNumber();
        var minute = width >= 2 ? (int)Arg(arguments, offset + 1).ToNumber() : 0;
        var second = width >= 3 ? (int)Arg(arguments, offset + 2).ToNumber() : 0;
        if (hour is < 0 or >= 24 || minute is < 0 or >= 60 || second is < 0 or >= 60) return -1;
        return (hour * 3600) + (minute * 60) + second;
    }

    /// <summary>Inclusive range that wraps when the start is after the end, e.g. Fri..Mon.</summary>
    private static bool InWrappedRange(int value, int from, int to) =>
        from <= to ? value >= from && value <= to : value >= from || value <= to;

    private static (int Count, bool UseGmt) StripTimeZoneSuffix(JsValue[] arguments)
    {
        var count = arguments.Length;
        if (count == 0) return (0, false);

        var last = arguments[count - 1];
        // "GMT" and "UTC" are accepted everywhere; "GMT"/"UTC" with an optional offset only where the
        // documented form allows it, which is uniformly the trailing string argument.
        if (last.Kind == JsKind.String &&
            (last.Text.Equals("GMT", StringComparison.OrdinalIgnoreCase) ||
             last.Text.Equals("UTC", StringComparison.OrdinalIgnoreCase)))
        {
            return (count - 1, true);
        }

        return (count, false);
    }

    private static int WeekdayIndex(string text)
    {
        var upper = text.ToUpperInvariant();
        for (var i = 0; i < Weekdays.Length; i++)
        {
            if (Weekdays[i].Equals(upper, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    private static int MonthIndex(string text)
    {
        var upper = text.ToUpperInvariant();
        for (var i = 0; i < Months.Length; i++)
        {
            if (Months[i].Equals(upper, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    public enum FlowKind
    {
        Return,
        Break,
        Continue,
    }

    public sealed class FlowSignalException : Exception
    {
        public FlowSignalException(FlowKind kind, JsValue value)
        {
            Kind = kind;
            Value = value;
        }

        public FlowKind Kind { get; }

        public JsValue Value { get; }
    }

    private sealed class Scope
    {
        public Scope(Scope? parent)
        {
            Parent = parent;
        }

        public Scope? Parent { get; }

        public Dictionary<string, JsValue> Values { get; } = new(StringComparer.Ordinal);
    }

    private sealed class JsScriptFunction : JsFunction
    {
        private readonly PacInterpreter interpreter;

        public JsScriptFunction(FunctionDeclNode declaration, PacInterpreter interpreter)
        {
            Declaration = declaration;
            this.interpreter = interpreter;
        }

        public FunctionDeclNode Declaration { get; }

        public int ParameterCount => Declaration.Parameters.Count;

        public string Name => Declaration.Name;
    }
}

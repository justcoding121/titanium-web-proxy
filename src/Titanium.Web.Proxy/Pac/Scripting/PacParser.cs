using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Pac.Scripting;

internal abstract class Node
{
}

internal sealed class ProgramNode : Node
{
    public ProgramNode(List<Node> body)
    {
        Body = body;
    }

    public List<Node> Body { get; }
}

internal sealed class BlockNode : Node
{
    public BlockNode(List<Node> body)
    {
        Body = body;
    }

    public List<Node> Body { get; }
}

internal sealed class VarDeclNode : Node
{
    public VarDeclNode(string name, Node? initializer)
    {
        Name = name;
        Initializer = initializer;
    }

    public string Name { get; }

    public Node? Initializer { get; }
}

internal sealed class FunctionDeclNode : Node
{
    public FunctionDeclNode(string name, List<string> parameters, BlockNode body)
    {
        Name = name;
        Parameters = parameters;
        Body = body;
    }

    public string Name { get; }

    public List<string> Parameters { get; }

    public BlockNode Body { get; }
}

internal sealed class ReturnNode : Node
{
    public ReturnNode(Node? value)
    {
        Value = value;
    }

    public Node? Value { get; }
}

internal sealed class IfNode : Node
{
    public IfNode(Node condition, Node then, Node? otherwise)
    {
        Condition = condition;
        Then = then;
        Otherwise = otherwise;
    }

    public Node Condition { get; }

    public Node Then { get; }

    public Node? Otherwise { get; }
}

internal sealed class WhileNode : Node
{
    public WhileNode(Node condition, Node body)
    {
        Condition = condition;
        Body = body;
    }

    public Node Condition { get; }

    public Node Body { get; }
}

internal sealed class ForNode : Node
{
    public ForNode(Node? initializer, Node? condition, Node? increment, Node body)
    {
        Initializer = initializer;
        Condition = condition;
        Increment = increment;
        Body = body;
    }

    public Node? Initializer { get; }

    public Node? Condition { get; }

    public Node? Increment { get; }

    public Node Body { get; }
}

internal sealed class BreakNode : Node
{
    public static BreakNode Instance { get; } = new();
}

internal sealed class ContinueNode : Node
{
    public static ContinueNode Instance { get; } = new();
}

internal sealed class ExprStatementNode : Node
{
    public ExprStatementNode(Node expression)
    {
        Expression = expression;
    }

    public Node Expression { get; }
}

internal sealed class LiteralNode : Node
{
    public LiteralNode(JsValue value)
    {
        Value = value;
    }

    public JsValue Value { get; }
}

internal sealed class IdentifierNode : Node
{
    public IdentifierNode(string name)
    {
        Name = name;
    }

    public string Name { get; }
}

internal sealed class UnaryNode : Node
{
    public UnaryNode(string op, Node operand)
    {
        Op = op;
        Operand = operand;
    }

    public string Op { get; }

    public Node Operand { get; }
}

internal sealed class BinaryNode : Node
{
    public BinaryNode(string op, Node left, Node right)
    {
        Op = op;
        Left = left;
        Right = right;
    }

    public string Op { get; }

    public Node Left { get; }

    public Node Right { get; }
}

internal sealed class LogicalNode : Node
{
    public LogicalNode(string op, Node left, Node right)
    {
        Op = op;
        Left = left;
        Right = right;
    }

    public string Op { get; }

    public Node Left { get; }

    public Node Right { get; }
}

internal sealed class ConditionalNode : Node
{
    public ConditionalNode(Node condition, Node whenTrue, Node whenFalse)
    {
        Condition = condition;
        WhenTrue = whenTrue;
        WhenFalse = whenFalse;
    }

    public Node Condition { get; }

    public Node WhenTrue { get; }

    public Node WhenFalse { get; }
}

internal sealed class CallNode : Node
{
    public CallNode(Node callee, List<Node> arguments)
    {
        Callee = callee;
        Arguments = arguments;
    }

    public Node Callee { get; }

    public List<Node> Arguments { get; }
}

internal sealed class MemberNode : Node
{
    public MemberNode(Node target, Node name)
    {
        Target = target;
        Name = name;
    }

    public Node Target { get; }

    public Node Name { get; }
}

internal sealed class NewNode : Node
{
    public NewNode(string typeName, List<Node> arguments)
    {
        TypeName = typeName;
        Arguments = arguments;
    }

    public string TypeName { get; }

    public List<Node> Arguments { get; }
}

internal sealed class ArrayLiteralNode : Node
{
    public ArrayLiteralNode(List<Node> items)
    {
        Items = items;
    }

    public List<Node> Items { get; }
}

internal sealed class ObjectLiteralNode : Node
{
    public ObjectLiteralNode(List<KeyValuePair<string, Node>> members)
    {
        Members = members;
    }

    public List<KeyValuePair<string, Node>> Members { get; }
}

internal sealed class AssignNode : Node
{
    public AssignNode(Node target, string op, Node value)
    {
        Target = target;
        Op = op;
        Value = value;
    }

    public Node Target { get; }

    public string Op { get; }

    public Node Value { get; }
}

internal sealed class UpdateNode : Node
{
    public UpdateNode(Node target, string op, bool prefix)
    {
        Target = target;
        Op = op;
        Prefix = prefix;
    }

    public Node Target { get; }

    public string Op { get; }

    public bool Prefix { get; }
}

/// <summary>
///     Recursive-descent parser for the expression and statement subset used by proxy
///     auto-configuration scripts. Grammar coverage is deliberately narrow (no objects, no
///     <c>switch</c>, no regular expressions), which keeps the interpreter small enough to audit.
/// </summary>
internal sealed class PacParser
{
    private readonly List<Token> tokens;
    private int index;

    private PacParser(List<Token> tokens)
    {
        this.tokens = tokens;
    }

    public static ProgramNode Parse(string source)
    {
        var parser = new PacParser(new PacLexer(source).Tokenize());
        var body = parser.ParseStatements(terminator: null);
        parser.Expect(TokKind.End);
        return new ProgramNode(body);
    }

    private Token Current => tokens[index];

    private Token Peek(int offset)
    {
        var at = index + offset;
        return at < tokens.Count ? tokens[at] : tokens[^1];
    }

    private bool Match(string punctuator)
    {
        if (Current.Kind != TokKind.Punctuator || Current.Text != punctuator) return false;
        index++;
        return true;
    }

    private bool MatchKeyword(string keyword)
    {
        if (Current.Kind != TokKind.Keyword || Current.Text != keyword) return false;
        index++;
        return true;
    }

    private void Expect(string text)
    {
        if (Current.Kind is not (TokKind.Punctuator or TokKind.Keyword) || Current.Text != text)
            throw new PacScriptException($"Expected '{text}' but found '{Current}' at offset {Current.Position}.");
        index++;
    }

    private Token Expect(TokKind kind)
    {
        if (Current.Kind != kind)
            throw new PacScriptException($"Expected {kind} but found '{Current}' at offset {Current.Position}.");
        return tokens[index++];
    }

    private List<Node> ParseStatements(string? terminator)
    {
        var body = new List<Node>();
        while (true)
        {
            if (Current.Kind == TokKind.End) break;
            if (terminator is not null && Current.Kind == TokKind.Punctuator && Current.Text == terminator) break;
            var statement = ParseStatement();
            if (statement is not null) body.Add(statement);
        }

        return body;
    }

    private Node? ParseStatement()
    {
        if (Match(";")) return null;

        if (Current.Kind == TokKind.Keyword)
        {
            switch (Current.Text)
            {
                case "var":
                case "let":
                case "const":
                    return ParseVarDecl(requireSemicolon: true);
                case "function":
                    return ParseFunctionDecl();
                case "return":
                {
                    index++;
                    Node? value = null;
                    if (!IsStatementEnd()) value = ParseExpression();
                    ConsumeSemicolon();
                    return new ReturnNode(value);
                }

                case "if":
                    return ParseIf();
                case "while":
                    return ParseWhile();
                case "for":
                    return ParseFor();
                case "break":
                    index++;
                    ConsumeSemicolon();
                    return BreakNode.Instance;
                case "continue":
                    index++;
                    ConsumeSemicolon();
                    return ContinueNode.Instance;
            }
        }

        if (Current.Kind == TokKind.Punctuator && Current.Text == "{") return ParseBlock();

        var expression = ParseExpression();
        ConsumeSemicolon();
        return new ExprStatementNode(expression);
    }

    private bool IsStatementEnd() =>
        Current.Kind == TokKind.End ||
        (Current.Kind == TokKind.Punctuator && Current.Text is ";" or "}");

    private void ConsumeSemicolon()
    {
        if (Match(";")) return;
        if (IsStatementEnd()) return;
        throw new PacScriptException($"Expected ';' but found '{Current}' at offset {Current.Position}.");
    }

    private BlockNode ParseBlock()
    {
        Expect("{");
        var body = ParseStatements("}");
        Expect("}");
        return new BlockNode(body);
    }

    private Node ParseVarDecl(bool requireSemicolon)
    {
        index++; // var / let / const
        var declarations = new List<Node>();
        while (true)
        {
            var name = Expect(TokKind.Identifier).Text;
            Node? initializer = null;
            if (Match("=")) initializer = ParseAssignment();
            declarations.Add(new VarDeclNode(name, initializer));

            if (!Match(",")) break;
        }

        if (requireSemicolon) ConsumeSemicolon();

        // One declarator is the common case and needs no wrapper node.
        return declarations.Count == 1 ? declarations[0] : new BlockNode(declarations);
    }

    private Node ParseFunctionDecl()
    {
        index++; // function
        var name = Expect(TokKind.Identifier).Text;
        Expect("(");
        var parameters = new List<string>();
        if (!Match(")"))
        {
            while (true)
            {
                parameters.Add(Expect(TokKind.Identifier).Text);
                if (Match(")")) break;
                Expect(",");
            }
        }

        var body = ParseBlock();
        return new FunctionDeclNode(name, parameters, body);
    }

    private Node ParseIf()
    {
        index++; // if
        Expect("(");
        var condition = ParseExpression();
        Expect(")");
        var then = ParseStatement() ?? new BlockNode([]);

        Node? otherwise = null;
        if (MatchKeyword("else")) otherwise = ParseStatement() ?? new BlockNode([]);

        return new IfNode(condition, then, otherwise);
    }

    private Node ParseWhile()
    {
        index++; // while
        Expect("(");
        var condition = ParseExpression();
        Expect(")");
        var body = ParseStatement() ?? new BlockNode([]);
        return new WhileNode(condition, body);
    }

    private Node ParseFor()
    {
        index++; // for
        Expect("(");

        Node? initializer = null;
        if (!Match(";"))
        {
            if (Current.Kind == TokKind.Keyword && Current.Text is "var" or "let" or "const")
                initializer = ParseVarDecl(requireSemicolon: false);
            else
                initializer = new ExprStatementNode(ParseExpression());
            Expect(";");
        }

        Node? condition = null;
        if (!Match(";"))
        {
            condition = ParseExpression();
            Expect(";");
        }

        Node? increment = null;
        if (!Match(")"))
        {
            increment = ParseExpression();
            Expect(")");
        }

        var body = ParseStatement() ?? new BlockNode([]);
        return new ForNode(initializer, condition, increment, body);
    }

    private Node ParseExpression() => ParseAssignment();

    private Node ParseAssignment()
    {
        var left = ParseConditional();

        if (Current.Kind != TokKind.Punctuator) return left;

        switch (Current.Text)
        {
            case "=":
            case "+=":
            case "-=":
            {
                var op = Current.Text;
                index++;
                var value = ParseAssignment();
                return new AssignNode(left, op, value);
            }

            default:
                return left;
        }
    }

    private Node ParseConditional()
    {
        var condition = ParseLogicalOr();
        if (!Match("?")) return condition;

        var whenTrue = ParseAssignment();
        Expect(":");
        var whenFalse = ParseAssignment();
        return new ConditionalNode(condition, whenTrue, whenFalse);
    }

    private Node ParseLogicalOr()
    {
        var left = ParseLogicalAnd();
        while (Current.Kind == TokKind.Punctuator && Current.Text == "||")
        {
            index++;
            left = new LogicalNode("||", left, ParseLogicalAnd());
        }

        return left;
    }

    private Node ParseLogicalAnd()
    {
        var left = ParseEquality();
        while (Current.Kind == TokKind.Punctuator && Current.Text == "&&")
        {
            index++;
            left = new LogicalNode("&&", left, ParseEquality());
        }

        return left;
    }

    private Node ParseEquality()
    {
        var left = ParseRelational();
        while (Current.Kind == TokKind.Punctuator)
        {
            var op = Current.Text;
            if (op is not ("===" or "!==" or "==" or "!=")) break;
            index++;
            left = new BinaryNode(op, left, ParseRelational());
        }

        return left;
    }

    private Node ParseRelational()
    {
        var left = ParseAdditive();
        while (Current.Kind == TokKind.Punctuator)
        {
            var op = Current.Text;
            if (op is not ("<" or ">" or "<=" or ">=")) break;
            index++;
            left = new BinaryNode(op, left, ParseAdditive());
        }

        return left;
    }

    private Node ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (Current.Kind == TokKind.Punctuator && Current.Text is "+" or "-")
        {
            var op = Current.Text;
            index++;
            left = new BinaryNode(op, left, ParseMultiplicative());
        }

        return left;
    }

    private Node ParseMultiplicative()
    {
        var left = ParseUnary();
        while (Current.Kind == TokKind.Punctuator && Current.Text is "*" or "/" or "%")
        {
            var op = Current.Text;
            index++;
            left = new BinaryNode(op, left, ParseUnary());
        }

        return left;
    }

    private Node ParseUnary()
    {
        if (Current.Kind == TokKind.Punctuator)
        {
            if (Current.Text is "!" or "-" or "+")
            {
                var op = Current.Text;
                index++;
                return new UnaryNode(op, ParseUnary());
            }

            if (Current.Text is "++" or "--")
            {
                var op = Current.Text;
                index++;
                return new UpdateNode(ParseUnary(), op, prefix: true);
            }
        }

        if (Current.Kind == TokKind.Keyword && Current.Text == "typeof")
        {
            index++;
            return new UnaryNode("typeof", ParseUnary());
        }

        var operand = ParsePostfix();

        if (Current.Kind == TokKind.Punctuator && Current.Text is "++" or "--")
        {
            var op = Current.Text;
            index++;
            return new UpdateNode(operand, op, prefix: false);
        }

        return operand;
    }

    private Node ParsePostfix()
    {
        var target = ParsePrimary();

        while (true)
        {
            if (Match("."))
            {
                var name = Expect(TokKind.Identifier).Text;
                target = new MemberNode(target, new LiteralNode(JsValue.FromString(name)));
                continue;
            }

            if (Match("["))
            {
                var name = ParseExpression();
                Expect("]");
                target = new MemberNode(target, name);
                continue;
            }

            if (Match("("))
            {
                var arguments = new List<Node>();
                if (!Match(")"))
                {
                    while (true)
                    {
                        arguments.Add(ParseAssignment());
                        if (Match(")")) break;
                        Expect(",");
                    }
                }

                target = new CallNode(target, arguments);
                continue;
            }

            return target;
        }
    }

    private Node ParsePrimary()
    {
        var token = Current;
        switch (token.Kind)
        {
            case TokKind.Number:
                index++;
                return new LiteralNode(JsValue.FromNumber(token.Number));
            case TokKind.String:
                index++;
                return new LiteralNode(JsValue.FromString(token.Text));
            case TokKind.Identifier:
                index++;
                return new IdentifierNode(token.Text);
            case TokKind.Keyword:
                switch (token.Text)
                {
                    case "true":
                        index++;
                        return new LiteralNode(JsValue.True);
                    case "false":
                        index++;
                        return new LiteralNode(JsValue.False);
                    case "null":
                        index++;
                        return new LiteralNode(JsValue.Null);
                    case "undefined":
                        index++;
                        return new LiteralNode(JsValue.Undefined);
                    case "new":
                        index++;
                        return ParseNew();
                    case "function":
                        throw new PacScriptException(
                            $"Function expressions are not supported (offset {token.Position}).");
                }

                throw new PacScriptException($"Unexpected keyword '{token.Text}' at offset {token.Position}.");
            case TokKind.Punctuator when token.Text == "(":
                index++;
                var inner = ParseExpression();
                Expect(")");
                return inner;
            case TokKind.Punctuator when token.Text == "[":
            {
                index++;
                var items = new List<Node>();
                if (!Match("]"))
                {
                    while (true)
                    {
                        items.Add(ParseAssignment());
                        if (Match("]")) break;
                        Expect(",");
                    }
                }

                return new ArrayLiteralNode(items);
            }

            case TokKind.Punctuator when token.Text == "{":
            {
                index++;
                var members = new List<KeyValuePair<string, Node>>();
                if (!Match("}"))
                {
                    while (true)
                    {
                        // A member name may be a bare identifier, a keyword used as a name, or a string.
                        var nameToken = Current;
                        string memberName;
                        if (nameToken.Kind is TokKind.Identifier or TokKind.Keyword)
                        {
                            index++;
                            memberName = nameToken.Text;
                        }
                        else if (nameToken.Kind == TokKind.String)
                        {
                            index++;
                            memberName = nameToken.Text;
                        }
                        else
                        {
                            throw new PacScriptException(
                                $"Expected an object member name but found '{nameToken}' at offset {nameToken.Position}.");
                        }

                        Expect(":");
                        members.Add(new KeyValuePair<string, Node>(memberName, ParseAssignment()));
                        if (Match("}")) break;
                        Expect(",");
                    }
                }

                return new ObjectLiteralNode(members);
            }

            default:
                throw new PacScriptException($"Unexpected token '{token}' at offset {token.Position}.");
        }
    }

    private Node ParseNew()
    {
        var typeName = Expect(TokKind.Identifier).Text;
        var arguments = new List<Node>();
        if (Match("("))
        {
            if (!Match(")"))
            {
                while (true)
                {
                    arguments.Add(ParseAssignment());
                    if (Match(")")) break;
                    Expect(",");
                }
            }
        }

        return new NewNode(typeName, arguments);
    }
}

using System.Globalization;
using System.Text;

namespace BraidDB.Query;

internal readonly record struct TextSpan(int Start, int Length)
{
    public int End => Start + Length;
}

internal enum TokenKind
{
    End,
    Identifier,
    String,
    Integer,
    Float,
    Parameter,
    Symbol
}

internal readonly record struct Token(TokenKind Kind, string Text, object? Value, TextSpan Span)
{
    public bool IsSymbol(string symbol) => Kind == TokenKind.Symbol && Text == symbol;
    public bool IsKeyword(string keyword) => Kind == TokenKind.Identifier && string.Equals(Text, keyword, StringComparison.OrdinalIgnoreCase);
}

internal sealed class TextLexer
{
    private readonly string _text;
    private readonly int _maxTokens;
    private readonly List<Token> _tokens = [];
    private int _position;
    private int _line = 1;
    private int _column = 1;

    private TextLexer(string text, int maxTokens)
    {
        _text = text;
        _maxTokens = maxTokens;
    }

    public static List<Token> Tokenize(string text, int maxTokens)
    {
        var lexer = new TextLexer(text, maxTokens);
        lexer.Run();
        return lexer._tokens;
    }

    private void Run()
    {
        while (_position < _text.Length)
        {
            SkipWhitespaceAndComments();
            if (_position >= _text.Length) break;
            var start = _position;
            var c = _text[_position];
            if (c == '(' || c == ')' || c == '[' || c == ']' || c == '{' || c == '}' || c == ':' || c == ','
                || c == '.' || c == ';' || c == '|' || c == '*' || c == '+' || c == '-' || c == '/' || c == '%'
                || c == '=' || c == '<' || c == '>' || c == '!')
            {
                AddSymbolToken(start);
                continue;
            }

            if (c is '\'' or '"') { AddStringToken(start, c); continue; }
            if (c == '$') { AddParameterToken(start); continue; }
            if (char.IsDigit(c)) { AddNumberToken(start); continue; }
            if (char.IsLetter(c) || c == '_' || c == '`') { AddIdentifierToken(start); continue; }
            throw Error(start, $"Unexpected character '{c}'.");
        }

        _tokens.Add(new Token(TokenKind.End, string.Empty, null, new TextSpan(_text.Length, 0)));
    }

    private void AddSymbolToken(int start)
    {
        var c = _text[_position];
        if (c == '.')
        {
            if (Peek(1) == '.') { Advance(); Advance(); Add(TokenKind.Symbol, "..", null, start); return; }
        }
        else if (c == '<')
        {
            if (Peek(1) == '=') { Advance(); Advance(); Add(TokenKind.Symbol, "<=", null, start); return; }
            if (Peek(1) == '>') { Advance(); Advance(); Add(TokenKind.Symbol, "<>", null, start); return; }
            if (Peek(1) == '-') { Advance(); Advance(); Add(TokenKind.Symbol, "<-", null, start); return; }
        }
        else if (c == '>')
        {
            if (Peek(1) == '=') { Advance(); Advance(); Add(TokenKind.Symbol, ">=", null, start); return; }
        }
        else if (c == '-')
        {
            if (Peek(1) == '>') { Advance(); Advance(); Add(TokenKind.Symbol, "->", null, start); return; }
        }
        else if (c == '!')
        {
            if (Peek(1) == '=') { Advance(); Advance(); Add(TokenKind.Symbol, "!=", null, start); return; }
        }

        Advance();
        Add(TokenKind.Symbol, c.ToString(CultureInfo.InvariantCulture), null, start);
    }

    private void AddStringToken(int start, char quote)
    {
        Advance();
        var builder = new StringBuilder();
        while (_position < _text.Length)
        {
            var c = _text[_position];
            if (c == quote)
            {
                Advance();
                if (_position < _text.Length && _text[_position] == quote)
                {
                    builder.Append(quote);
                    Advance();
                    continue;
                }

                Add(TokenKind.String, _text[start.._position], builder.ToString(), start);
                return;
            }

            if (c == '\\')
            {
                Advance();
                if (_position >= _text.Length) throw Error(_position, "Unterminated string escape.");
                var escaped = _text[_position];
                builder.Append(escaped switch
                {
                    '\\' => '\\',
                    '\'' => '\'',
                    '"' => '"',
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    _ => throw Error(_position, $"Unsupported string escape '\\{escaped}'.")
                });
                Advance();
                continue;
            }

            if (c is '\r' or '\n') throw Error(_position, "String literals must not contain unescaped newlines.");
            builder.Append(c);
            Advance();
        }

        throw Error(start, "Unterminated string literal.");
    }

    private void AddParameterToken(int start)
    {
        Advance();
        if (_position >= _text.Length) throw Error(start, "Parameter name is missing after '$'.");
        var nameStart = _position;
        if (_text[_position] == '`')
        {
            Advance();
            var builder = new StringBuilder();
            while (_position < _text.Length && _text[_position] != '`')
            {
                builder.Append(_text[_position]);
                Advance();
            }

            if (_position >= _text.Length) throw Error(start, "Unterminated escaped parameter name.");
            Advance();
            if (builder.Length == 0) throw Error(start, "Parameter name must not be empty.");
            Add(TokenKind.Parameter, builder.ToString(), null, start);
            return;
        }

        while (_position < _text.Length && (char.IsLetterOrDigit(_text[_position]) || _text[_position] == '_')) Advance();
        if (_position == nameStart) throw Error(start, "Parameter name must start with a letter or underscore.");
        Add(TokenKind.Parameter, _text[nameStart.._position], null, start);
    }

    private void AddNumberToken(int start)
    {
        while (_position < _text.Length && char.IsDigit(_text[_position])) Advance();
        var isFloat = false;
        if (_position + 1 < _text.Length && _text[_position] == '.' && char.IsDigit(_text[_position + 1]))
        {
            isFloat = true;
            Advance();
            while (_position < _text.Length && char.IsDigit(_text[_position])) Advance();
        }

        if (_position < _text.Length && (_text[_position] == 'e' || _text[_position] == 'E'))
        {
            isFloat = true;
            Advance();
            if (_position < _text.Length && (_text[_position] == '+' || _text[_position] == '-')) Advance();
            if (_position >= _text.Length || !char.IsDigit(_text[_position])) throw Error(_position, "Invalid numeric exponent.");
            while (_position < _text.Length && char.IsDigit(_text[_position])) Advance();
        }

        var raw = _text[start.._position];
        if (isFloat)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                throw Error(start, $"Invalid floating-point literal '{raw}'.");
            Add(TokenKind.Float, raw, number, start);
            return;
        }

        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var integer))
            throw Error(start, $"Integer literal '{raw}' exceeds the signed 64-bit range.");
        Add(TokenKind.Integer, raw, integer, start);
    }

    private void AddIdentifierToken(int start)
    {
        if (_text[_position] == '`')
        {
            Advance();
            var builder = new StringBuilder();
            while (_position < _text.Length && _text[_position] != '`')
            {
                builder.Append(_text[_position]);
                Advance();
            }

            if (_position >= _text.Length) throw Error(start, "Unterminated escaped identifier.");
            Advance();
            if (builder.Length == 0) throw Error(start, "Escaped identifier must not be empty.");
            Add(TokenKind.Identifier, builder.ToString(), null, start);
            return;
        }

        while (_position < _text.Length && (char.IsLetterOrDigit(_text[_position]) || _text[_position] == '_')) Advance();
        var raw = _text[start.._position];
        Add(TokenKind.Identifier, raw, null, start);
    }

    private void SkipWhitespaceAndComments()
    {
        while (_position < _text.Length)
        {
            var c = _text[_position];
            if (char.IsWhiteSpace(c)) { Advance(); continue; }
            if (c == '/' && Peek(1) == '/')
            {
                while (_position < _text.Length && _text[_position] != '\n') Advance();
                continue;
            }

            if (c == '/' && Peek(1) == '*')
            {
                var start = _position;
                Advance();
                Advance();
                var closed = false;
                while (_position < _text.Length)
                {
                    if (_text[_position] == '*' && Peek(1) == '/') { Advance(); Advance(); closed = true; break; }
                    Advance();
                }

                if (!closed) throw Error(start, "Unterminated block comment.");
                continue;
            }

            break;
        }
    }

    private char Peek(int offset) => _position + offset < _text.Length ? _text[_position + offset] : '\0';

    private void Advance()
    {
        if (_position < _text.Length && _text[_position] == '\n') { _line++; _column = 1; }
        else _column++;
        _position++;
    }

    private void Add(TokenKind kind, string text, object? value, int start)
    {
        if (_tokens.Count >= _maxTokens) throw new QueryLimitException("BRAID-QUERY-102", $"Query exceeds the maximum token count ({_maxTokens}).");
        var span = new TextSpan(start, _position - start);
        _tokens.Add(new Token(kind, text, value, span));
    }

    private static QuerySyntaxException Error(int position, string message) => new("BRAID-QUERY-101", message, position);
}

internal enum PatternDirection
{
    Out,
    In,
    Both
}

internal enum PatternSearch
{
    None,
    AnyShortest,
    AllShortest
}

internal enum BinaryOperator
{
    Or,
    And,
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo,
    In,
    StartsWith,
    EndsWith,
    Contains
}

internal abstract class QExpr
{
    protected QExpr(TextSpan span) => Span = span;
    public TextSpan Span { get; }
}

internal sealed class LiteralExpr : QExpr
{
    public LiteralExpr(TextSpan span, object? value) : base(span) => Value = value;
    public object? Value { get; }
}

internal sealed class ParameterExpr : QExpr
{
    public ParameterExpr(TextSpan span, string name) : base(span) => Name = name;
    public string Name { get; }
}

internal sealed class VariableExpr : QExpr
{
    public VariableExpr(TextSpan span, string name) : base(span) => Name = name;
    public string Name { get; }
}

internal sealed class PropertyExpr : QExpr
{
    public PropertyExpr(TextSpan span, QExpr target, string property) : base(span)
    {
        Target = target;
        Property = property;
    }

    public QExpr Target { get; }
    public string Property { get; }
}

internal sealed class IndexExpr : QExpr
{
    public IndexExpr(TextSpan span, QExpr target, QExpr index) : base(span)
    {
        Target = target;
        Index = index;
    }

    public QExpr Target { get; }
    public QExpr Index { get; }
}

internal enum UnaryOperator
{
    Not,
    Negate
}

internal sealed class UnaryExpr : QExpr
{
    public UnaryExpr(TextSpan span, UnaryOperator op, QExpr operand) : base(span)
    {
        Operator = op;
        Operand = operand;
    }

    public UnaryOperator Operator { get; }
    public QExpr Operand { get; }
}

internal sealed class BinaryExpr : QExpr
{
    public BinaryExpr(TextSpan span, BinaryOperator op, QExpr left, QExpr right) : base(span)
    {
        Operator = op;
        Left = left;
        Right = right;
    }

    public BinaryOperator Operator { get; }
    public QExpr Left { get; }
    public QExpr Right { get; }
}

internal sealed class IsNullExpr : QExpr
{
    public IsNullExpr(TextSpan span, QExpr operand, bool negated) : base(span)
    {
        Operand = operand;
        Negated = negated;
    }

    public QExpr Operand { get; }
    public bool Negated { get; }
}

internal sealed class StarExpr : QExpr
{
    public StarExpr(TextSpan span) : base(span)
    {
    }
}

internal sealed class FunctionCallExpr : QExpr
{
    public FunctionCallExpr(TextSpan span, string name, IReadOnlyList<QExpr> arguments, bool distinct) : base(span)
    {
        Name = name;
        Arguments = arguments;
        Distinct = distinct;
    }

    public string Name { get; }
    public IReadOnlyList<QExpr> Arguments { get; }
    public bool Distinct { get; }
}

internal sealed class ListExpr : QExpr
{
    public ListExpr(TextSpan span, IReadOnlyList<QExpr> items) : base(span) => Items = items;
    public IReadOnlyList<QExpr> Items { get; }
}

internal sealed class CaseExpr : QExpr
{
    public CaseExpr(TextSpan span, QExpr? operand, IReadOnlyList<(QExpr When, QExpr Then)> branches, QExpr? elseExpr) : base(span)
    {
        Operand = operand;
        Branches = branches;
        Else = elseExpr;
    }

    public QExpr? Operand { get; }
    public IReadOnlyList<(QExpr When, QExpr Then)> Branches { get; }
    public QExpr? Else { get; }
}

internal sealed class LabelTest
{
    public LabelTest(IReadOnlyList<string> alternatives) => Alternatives = alternatives;
    public IReadOnlyList<string> Alternatives { get; }
}

internal sealed class Quantifier
{
    public Quantifier(int? min, int? max)
    {
        Min = min;
        Max = max;
    }

    public int? Min { get; }
    public int? Max { get; }
}

internal sealed class NodePattern
{
    public NodePattern(string? variable, IReadOnlyList<LabelTest> labels, IReadOnlyDictionary<string, QExpr> properties, QExpr? where, TextSpan span)
    {
        Variable = variable;
        Labels = labels;
        Properties = properties;
        Where = where;
        Span = span;
    }

    public string? Variable { get; }
    public IReadOnlyList<LabelTest> Labels { get; }
    public IReadOnlyDictionary<string, QExpr> Properties { get; }
    public QExpr? Where { get; }
    public TextSpan Span { get; }
}

internal sealed class RelationshipPattern
{
    public RelationshipPattern(
        string? variable,
        PatternDirection direction,
        IReadOnlyList<LabelTest> types,
        Quantifier? quantifier,
        PathMode? mode,
        IReadOnlyDictionary<string, QExpr> properties,
        QExpr? where,
        TextSpan span)
    {
        Variable = variable;
        Direction = direction;
        Types = types;
        Quantifier = quantifier;
        Mode = mode;
        Properties = properties;
        Where = where;
        Span = span;
    }

    public string? Variable { get; }
    public PatternDirection Direction { get; }
    public IReadOnlyList<LabelTest> Types { get; }
    public Quantifier? Quantifier { get; }
    public PathMode? Mode { get; }
    public IReadOnlyDictionary<string, QExpr> Properties { get; }
    public QExpr? Where { get; }
    public TextSpan Span { get; }
}

internal sealed class PatternPart
{
    public PatternPart(NodePattern start, IReadOnlyList<(RelationshipPattern Relationship, NodePattern Node)> steps)
    {
        Start = start;
        Steps = steps;
    }

    public NodePattern Start { get; }
    public IReadOnlyList<(RelationshipPattern Relationship, NodePattern Node)> Steps { get; }
}

internal sealed class GraphPattern
{
    public GraphPattern(string? pathVariable, PatternPart part, TextSpan span)
    {
        PathVariable = pathVariable;
        Part = part;
        Span = span;
    }

    public string? PathVariable { get; }
    public PatternPart Part { get; }
    public TextSpan Span { get; }
}

internal abstract class SetItem
{
}

internal sealed class SetPropertyItem : SetItem
{
    public SetPropertyItem(string variable, string property, QExpr value)
    {
        Variable = variable;
        Property = property;
        Value = value;
    }

    public string Variable { get; }
    public string Property { get; }
    public QExpr Value { get; }
}

internal sealed class SetLabelItem : SetItem
{
    public SetLabelItem(string variable, string label)
    {
        Variable = variable;
        Label = label;
    }

    public string Variable { get; }
    public string Label { get; }
}

internal abstract class RemoveItem
{
}

internal sealed class RemovePropertyItem : RemoveItem
{
    public RemovePropertyItem(string variable, string property)
    {
        Variable = variable;
        Property = property;
    }

    public string Variable { get; }
    public string Property { get; }
}

internal sealed class RemoveLabelItem : RemoveItem
{
    public RemoveLabelItem(string variable, string label)
    {
        Variable = variable;
        Label = label;
    }

    public string Variable { get; }
    public string Label { get; }
}

internal abstract class QClause
{
}

internal sealed class MatchClause : QClause
{
    public MatchClause(bool optional, IReadOnlyList<GraphPattern> patterns, QExpr? where, PatternSearch search, PathMode defaultMode)
    {
        Optional = optional;
        Patterns = patterns;
        Where = where;
        Search = search;
        DefaultMode = defaultMode;
    }

    public bool Optional { get; }
    public IReadOnlyList<GraphPattern> Patterns { get; }
    public QExpr? Where { get; }
    public PatternSearch Search { get; }
    public PathMode DefaultMode { get; }
}

internal sealed class InsertClause : QClause
{
    public InsertClause(string keyword, IReadOnlyList<GraphPattern> patterns)
    {
        Keyword = keyword;
        Patterns = patterns;
    }

    public string Keyword { get; }
    public IReadOnlyList<GraphPattern> Patterns { get; }
}

internal sealed class SetClause : QClause
{
    public SetClause(IReadOnlyList<SetItem> items) => Items = items;
    public IReadOnlyList<SetItem> Items { get; }
}

internal sealed class RemoveClause : QClause
{
    public RemoveClause(IReadOnlyList<RemoveItem> items) => Items = items;
    public IReadOnlyList<RemoveItem> Items { get; }
}

internal sealed class DeleteClause : QClause
{
    public DeleteClause(bool detach, IReadOnlyList<string> variables)
    {
        Detach = detach;
        Variables = variables;
    }

    public bool Detach { get; }
    public IReadOnlyList<string> Variables { get; }
}

internal sealed class ReturnItem
{
    public ReturnItem(QExpr expression, string alias, string fallbackName)
    {
        Expression = expression;
        Alias = alias;
        FallbackName = fallbackName;
    }

    public QExpr Expression { get; }
    public string Alias { get; }
    public string FallbackName { get; }
}

internal sealed class OrderItem
{
    public OrderItem(QExpr expression, bool descending, bool? nullsFirst)
    {
        Expression = expression;
        Descending = descending;
        NullsFirst = nullsFirst;
    }

    public QExpr Expression { get; }
    public bool Descending { get; }
    public bool? NullsFirst { get; }
}

internal sealed class ReturnClause : QClause
{
    public ReturnClause(
        bool distinct,
        bool star,
        IReadOnlyList<ReturnItem> items,
        IReadOnlyList<QExpr> groupBy,
        IReadOnlyList<OrderItem> orderBy,
        QExpr? skip,
        QExpr? limit)
    {
        Distinct = distinct;
        Star = star;
        Items = items;
        GroupBy = groupBy;
        OrderBy = orderBy;
        Skip = skip;
        Limit = limit;
    }

    public bool Distinct { get; }
    public bool Star { get; }
    public IReadOnlyList<ReturnItem> Items { get; }
    public IReadOnlyList<QExpr> GroupBy { get; }
    public IReadOnlyList<OrderItem> OrderBy { get; }
    public QExpr? Skip { get; }
    public QExpr? Limit { get; }
}

internal sealed class QueryStatement
{
    public QueryStatement(IReadOnlyList<QClause> clauses) => Clauses = clauses;
    public IReadOnlyList<QClause> Clauses { get; }
    public bool IsWrite => Clauses.Any(clause => clause is InsertClause or SetClause or RemoveClause or DeleteClause);
}

internal sealed class QueryParser
{
    private readonly List<Token> _tokens;
    private readonly int _maxDepth;
    private readonly int _maxPatterns;
    private int _index;
    private int _depth;
    private int _patternCount;

    private QueryParser(List<Token> tokens, int maxDepth, int maxPatterns)
    {
        _tokens = tokens;
        _maxDepth = maxDepth;
        _maxPatterns = maxPatterns;
    }

    public static QueryStatement Parse(string text, QueryExecutionOptions options)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        if (text.Length == 0 || string.IsNullOrWhiteSpace(text)) throw new QuerySyntaxException("BRAID-QUERY-101", "Query text must not be empty.", 0);
        if (text.Length > options.MaxQueryLength)
            throw new QueryLimitException("BRAID-QUERY-102", $"Query text length {text.Length} exceeds configured limit {options.MaxQueryLength}.");
        var tokens = TextLexer.Tokenize(text, options.MaxTokens);
        var parser = new QueryParser(tokens, options.MaxAstDepth, options.MaxPatterns);
        return parser.ParseStatement();
    }

    private Token Current => _tokens[Math.Min(_index, _tokens.Count - 1)];
    private Token Peek(int offset) => _tokens[Math.Min(_index + offset, _tokens.Count - 1)];

    private QueryStatement ParseStatement()
    {
        var clauses = new List<QClause>();
        var returnSeen = false;
        while (Current.Kind != TokenKind.End && !Current.IsSymbol(";"))
        {
            if (returnSeen) throw Syntax(Current.Span.Start, "RETURN must be the final clause.");
            if (Current.IsKeyword("OPTIONAL"))
            {
                Advance();
                if (MatchSymbol("{")) clauses.Add(ParseOptionalBlock());
                else { ExpectKeyword("MATCH"); clauses.Add(ParseMatch(optional: true)); }
                continue;
            }

            if (Current.IsKeyword("MATCH"))
            {
                Advance();
                clauses.Add(ParseMatch(optional: false));
                continue;
            }

            if (Current.IsKeyword("INSERT") || Current.IsKeyword("CREATE"))
            {
                var keyword = Current.Text.ToUpperInvariant();
                Advance();
                clauses.Add(new InsertClause(keyword, ParsePatterns()));
                continue;
            }

            if (Current.IsKeyword("SET"))
            {
                Advance();
                clauses.Add(ParseSet());
                continue;
            }

            if (Current.IsKeyword("REMOVE"))
            {
                Advance();
                clauses.Add(ParseRemove());
                continue;
            }

            if (Current.IsKeyword("DELETE") || Current.IsKeyword("DETACH") || Current.IsKeyword("NODETACH"))
            {
                clauses.Add(ParseDelete());
                continue;
            }

            if (Current.IsKeyword("RETURN"))
            {
                Advance();
                clauses.Add(ParseReturn());
                returnSeen = true;
                continue;
            }

            if (Current.IsKeyword("WHERE") || Current.IsKeyword("FILTER"))
                throw Syntax(Current.Span.Start, "WHERE/FILTER must follow a MATCH clause.");
            throw Unsupported(Current);
        }

        if (MatchSymbol(";"))
        {
            if (Current.Kind != TokenKind.End) throw Syntax(Current.Span.Start, "Only one statement per query text is supported in v1.0.");
        }
        else if (Current.Kind != TokenKind.End)
        {
            throw Syntax(Current.Span.Start, $"Unexpected token '{Current.Text}'.");
        }

        if (clauses.Count == 0) throw Syntax(0, "Query contains no clauses.");
        return new QueryStatement(clauses);
    }

    private MatchClause ParseMatch(bool optional)
    {
        var search = PatternSearch.None;
        var mode = PathMode.Trail;
        var flagsParsed = 0;
        while (flagsParsed < 2)
        {
            if (Current.IsKeyword("TRAIL")) { mode = PathMode.Trail; Advance(); flagsParsed++; }
            else if (Current.IsKeyword("WALK")) { mode = PathMode.Walk; Advance(); flagsParsed++; }
            else if (Current.IsKeyword("ANY") && Peek(1).IsKeyword("SHORTEST")) { search = PatternSearch.AnyShortest; Advance(); Advance(); flagsParsed++; }
            else if (Current.IsKeyword("ALL") && Peek(1).IsKeyword("SHORTEST")) { search = PatternSearch.AllShortest; Advance(); Advance(); flagsParsed++; }
            else break;
        }

        var patterns = ParsePatterns();
        var where = ParseOptionalWhere();
        return new MatchClause(optional, patterns, where, search, mode);
    }

    private MatchClause ParseOptionalBlock()
    {
        ExpectKeyword("MATCH");
        var search = PatternSearch.None;
        var mode = PathMode.Trail;
        if (Current.IsKeyword("TRAIL")) { mode = PathMode.Trail; Advance(); }
        else if (Current.IsKeyword("WALK")) { mode = PathMode.Walk; Advance(); }
        else if (Current.IsKeyword("ANY") && Peek(1).IsKeyword("SHORTEST")) { search = PatternSearch.AnyShortest; Advance(); Advance(); }
        else if (Current.IsKeyword("ALL") && Peek(1).IsKeyword("SHORTEST")) { search = PatternSearch.AllShortest; Advance(); Advance(); }
        if (Current.IsKeyword("TRAIL")) { mode = PathMode.Trail; Advance(); }
        else if (Current.IsKeyword("WALK")) { mode = PathMode.Walk; Advance(); }
        var patterns = ParsePatterns();
        var where = ParseOptionalWhere();
        ExpectSymbol("}");
        return new MatchClause(optional: true, patterns, where, search, mode);
    }

    private QExpr? ParseOptionalWhere()
    {
        if (Current.IsKeyword("WHERE") || Current.IsKeyword("FILTER"))
        {
            Advance();
            return ParseExpression();
        }

        return null;
    }

    private IReadOnlyList<GraphPattern> ParsePatterns()
    {
        var patterns = new List<GraphPattern>();
        do
        {
            if (++_patternCount > _maxPatterns)
                throw new QueryLimitException("BRAID-QUERY-102", $"Query exceeds the maximum pattern count ({_maxPatterns}).");
            patterns.Add(ParsePattern());
        }
        while (MatchSymbol(","));
        return patterns;
    }

    private GraphPattern ParsePattern()
    {
        EnterDepth();
        try
        {
            var start = Current.Span.Start;
            string? pathVariable = null;
            if (Current.Kind == TokenKind.Identifier && Peek(1).IsSymbol("=") && !IsClauseKeyword(Current.Text))
            {
                pathVariable = Current.Text;
                Advance();
                Advance();
            }

            var first = ParseNodePattern();
            var steps = new List<(RelationshipPattern, NodePattern)>();
            while (Current.IsSymbol("-") || Current.IsSymbol("<-") || Current.IsSymbol("->"))
            {
                var relationship = ParseRelationshipPattern();
                var node = ParseNodePattern();
                steps.Add((relationship, node));
            }

            return new GraphPattern(pathVariable, new PatternPart(first, steps), new TextSpan(start, Current.Span.Start - start));
        }
        finally
        {
            _depth--;
        }
    }

    private NodePattern ParseNodePattern()
    {
        EnterDepth();
        try
        {
            var open = ExpectSymbol("(");
            string? variable = null;
            if (Current.Kind == TokenKind.Identifier && !Current.IsKeyword("WHERE"))
            {
                variable = Current.Text;
                Advance();
            }

            var labels = ParseLabelTests();
            var properties = Current.IsSymbol("{") ? ParsePropertyMap() : new Dictionary<string, QExpr>(StringComparer.Ordinal);
            QExpr? where = null;
            if (Current.IsKeyword("WHERE")) { Advance(); where = ParseExpression(); }
            var close = ExpectSymbol(")");
            return new NodePattern(variable, labels, properties, where, new TextSpan(open.Span.Start, close.Span.End - open.Span.Start));
        }
        finally
        {
            _depth--;
        }
    }

    private RelationshipPattern ParseRelationshipPattern()
    {
        EnterDepth();
        try
        {
            var start = Current.Span.Start;
            var leftArrow = false;
            var rightArrow = false;
            string? variable = null;
            var types = new List<LabelTest>();
            Quantifier? quantifier = null;
            PathMode? mode = null;
            var properties = new Dictionary<string, QExpr>(StringComparer.Ordinal);
            QExpr? where = null;
            if (Current.IsSymbol("<-")) { leftArrow = true; Advance(); }
            else if (Current.IsSymbol("-")) { Advance(); }
            else if (Current.IsSymbol("->")) { rightArrow = true; Advance(); }
            else throw Syntax(Current.Span.Start, "Expected relationship pattern.");

            if (MatchSymbol("["))
            {
                if (Current.Kind == TokenKind.Identifier && !IsRelKeyword(Current)) { variable = Current.Text; Advance(); }
                if (Current.IsSymbol(":")) types.AddRange(ParseLabelTests());
                if (Current.IsSymbol("*") || Current.IsSymbol("+")
                    || (Current.IsSymbol("{") && (Peek(1).Kind == TokenKind.Integer || Peek(1).IsSymbol(","))))
                    quantifier = ParseQuantifier();
                while (Current.IsKeyword("TRAIL") || Current.IsKeyword("WALK"))
                {
                    mode = Current.IsKeyword("TRAIL") ? PathMode.Trail : PathMode.Walk;
                    Advance();
                }

                if (Current.IsKeyword("WHERE")) { Advance(); where = ParseExpression(); }
                if (Current.IsSymbol("{")) properties = ParsePropertyMap();
                if (Current.IsKeyword("WHERE") && where is null) { Advance(); where = ParseExpression(); }
                ExpectSymbol("]");
                if (Current.IsSymbol("->")) { rightArrow = true; Advance(); }
                else if (Current.IsSymbol("-")) { Advance(); }
                else if (Current.IsSymbol(">")) { rightArrow = true; Advance(); }
                else throw Syntax(Current.Span.Start, "Expected '->' or '-' after relationship details.");
            }
            else
            {
                if (Current.IsSymbol("->")) { rightArrow = true; Advance(); }
                else if (Current.IsSymbol("-")) Advance();
            }

            if (leftArrow && rightArrow) throw Syntax(start, "A relationship pattern cannot point in both directions.");
            var direction = leftArrow ? PatternDirection.In : rightArrow ? PatternDirection.Out : PatternDirection.Both;
            return new RelationshipPattern(variable, direction, types, quantifier, mode, properties, where, new TextSpan(start, Current.Span.Start - start));
        }
        finally
        {
            _depth--;
        }
    }

    private Quantifier ParseQuantifier()
    {
        if (MatchSymbol("*"))
        {
            if (Current.Kind == TokenKind.Integer)
            {
                var min = (int)ExpectRangeInteger();
                int? max = min;
                if (MatchSymbol("..") || MatchSymbol("."))
                {
                    if (Current.Kind == TokenKind.Integer) max = (int)ExpectRangeInteger();
                    else max = null;
                }

                return new Quantifier(min, max);
            }

            return new Quantifier(1, null);
        }

        if (MatchSymbol("+")) return new Quantifier(1, null);
        ExpectSymbol("{");
        int? lower = null;
        int? upper = null;
        if (Current.Kind == TokenKind.Integer)
        {
            lower = (int)ExpectRangeInteger();
            if (MatchSymbol(","))
            {
                if (Current.Kind == TokenKind.Integer) upper = (int)ExpectRangeInteger();
            }
            else
            {
                upper = lower;
            }
        }
        else if (MatchSymbol(","))
        {
            upper = (int)ExpectRangeInteger();
        }
        else
        {
            throw Syntax(Current.Span.Start, "Quantifier braces require a bound.");
        }

        ExpectSymbol("}");
        return new Quantifier(lower, upper);
    }

    private long ExpectRangeInteger()
    {
        var token = Current;
        if (token.Kind != TokenKind.Integer) throw Syntax(token.Span.Start, "Expected a non-negative integer quantifier bound.");
        Advance();
        var value = (long)token.Value!;
        if (value > 1_000_000) throw new QueryLimitException("BRAID-QUERY-102", "Quantifier bound exceeds the supported maximum.");
        return value;
    }

    private List<LabelTest> ParseLabelTests()
    {
        var labels = new List<LabelTest>();
        while (MatchSymbol(":"))
        {
            var alternatives = new List<string> { ExpectIdentifier() };
            while (MatchSymbol("|")) alternatives.Add(ExpectIdentifier());
            labels.Add(new LabelTest(alternatives));
        }

        return labels;
    }

    private Dictionary<string, QExpr> ParsePropertyMap()
    {
        ExpectSymbol("{");
        var map = new Dictionary<string, QExpr>(StringComparer.Ordinal);
        if (MatchSymbol("}")) return map;
        do
        {
            var key = Current.Kind is TokenKind.Identifier or TokenKind.String ? Current.Text : throw Syntax(Current.Span.Start, "Expected a property name in the map.");
            if (Current.Kind == TokenKind.String) key = (string)Current.Value!;
            Advance();
            ExpectSymbol(":");
            var value = ParseExpression();
            if (!map.TryAdd(key, value)) throw Syntax(Current.Span.Start, $"Duplicate property '{key}' in map.");
        }
        while (MatchSymbol(","));
        ExpectSymbol("}");
        return map;
    }

    private SetClause ParseSet()
    {
        var items = new List<SetItem>();
        do
        {
            var variable = ExpectIdentifier();
            if (MatchSymbol("."))
            {
                var property = ExpectIdentifier();
                ExpectSymbol("=");
                items.Add(new SetPropertyItem(variable, property, ParseExpression()));
            }
            else if (MatchSymbol(":"))
            {
                items.Add(new SetLabelItem(variable, ExpectIdentifier()));
            }
            else
            {
                throw Syntax(Current.Span.Start, "SET expects 'variable.property = expression' or 'variable:Label'.");
            }
        }
        while (MatchSymbol(","));
        return new SetClause(items);
    }

    private RemoveClause ParseRemove()
    {
        var items = new List<RemoveItem>();
        do
        {
            var variable = ExpectIdentifier();
            if (MatchSymbol("."))
            {
                items.Add(new RemovePropertyItem(variable, ExpectIdentifier()));
            }
            else if (MatchSymbol(":"))
            {
                items.Add(new RemoveLabelItem(variable, ExpectIdentifier()));
            }
            else
            {
                throw Syntax(Current.Span.Start, "REMOVE expects 'variable.property' or 'variable:Label'.");
            }
        }
        while (MatchSymbol(","));
        return new RemoveClause(items);
    }

    private DeleteClause ParseDelete()
    {
        var detach = false;
        if (Current.IsKeyword("DETACH")) { detach = true; Advance(); }
        else if (Current.IsKeyword("NODETACH")) { Advance(); }
        ExpectKeyword("DELETE");
        var variables = new List<string> { ExpectIdentifier() };
        while (MatchSymbol(",")) variables.Add(ExpectIdentifier());
        return new DeleteClause(detach, variables);
    }

    private ReturnClause ParseReturn()
    {
        var distinct = false;
        if (Current.IsKeyword("DISTINCT")) { distinct = true; Advance(); }
        var star = false;
        var items = new List<ReturnItem>();
        if (MatchSymbol("*"))
        {
            star = true;
        }
        else
        {
            do
            {
                var expressionStart = Current.Span.Start;
                var expression = ParseExpression();
                var fallback = expressionStart.ToString(CultureInfo.InvariantCulture) + ":" + (Current.Span.Start - expressionStart).ToString(CultureInfo.InvariantCulture);
                string alias;
                if (Current.IsKeyword("AS"))
                {
                    Advance();
                    alias = ExpectIdentifier();
                }
                else
                {
                    alias = expression is VariableExpr variable ? variable.Name : expression is PropertyExpr property && property.Target is VariableExpr target ? target.Name + "." + property.Property : "col" + (items.Count + 1).ToString(CultureInfo.InvariantCulture);
                }

                items.Add(new ReturnItem(expression, alias, fallback));
            }
            while (MatchSymbol(","));
        }

        var groupBy = new List<QExpr>();
        if (Current.IsKeyword("GROUP") && Peek(1).IsKeyword("BY"))
        {
            Advance();
            Advance();
            do { groupBy.Add(ParseExpression()); }
            while (MatchSymbol(","));
        }

        var orderBy = new List<OrderItem>();
        if (Current.IsKeyword("ORDER") && Peek(1).IsKeyword("BY"))
        {
            Advance();
            Advance();
            do
            {
                var expression = ParseExpression();
                var descending = false;
                if (Current.IsKeyword("ASC")) Advance();
                else if (Current.IsKeyword("DESC")) { descending = true; Advance(); }
                bool? nullsFirst = null;
                if (Current.IsKeyword("NULLS"))
                {
                    Advance();
                    if (Current.IsKeyword("FIRST")) { nullsFirst = true; Advance(); }
                    else if (Current.IsKeyword("LAST")) { nullsFirst = false; Advance(); }
                    else throw Syntax(Current.Span.Start, "Expected FIRST or LAST after NULLS.");
                }

                orderBy.Add(new OrderItem(expression, descending, nullsFirst));
            }
            while (MatchSymbol(","));
        }

        QExpr? skip = null;
        QExpr? limit = null;
        while (Current.IsKeyword("OFFSET") || Current.IsKeyword("SKIP") || Current.IsKeyword("LIMIT"))
        {
            if (Current.IsKeyword("LIMIT"))
            {
                if (limit is not null) throw Syntax(Current.Span.Start, "LIMIT specified more than once.");
                Advance();
                limit = ParseExpression();
            }
            else
            {
                if (skip is not null) throw Syntax(Current.Span.Start, "OFFSET/SKIP specified more than once.");
                Advance();
                skip = ParseExpression();
            }
        }

        return new ReturnClause(distinct, star, items, groupBy, orderBy, skip, limit);
    }

    private QExpr ParseExpression() => ParseOr();

    private QExpr ParseOr()
    {
        var left = ParseAnd();
        while (Current.IsKeyword("OR"))
        {
            var op = Current;
            Advance();
            var right = ParseAnd();
            left = new BinaryExpr(Combine(left, op), BinaryOperator.Or, left, right);
        }

        return left;
    }

    private QExpr ParseAnd()
    {
        var left = ParseNot();
        while (Current.IsKeyword("AND"))
        {
            var op = Current;
            Advance();
            var right = ParseNot();
            left = new BinaryExpr(Combine(left, op), BinaryOperator.And, left, right);
        }

        return left;
    }

    private QExpr ParseNot()
    {
        if (Current.IsKeyword("NOT"))
        {
            var token = Current;
            Advance();
            var operand = ParseNot();
            return new UnaryExpr(new TextSpan(token.Span.Start, operand.Span.End - token.Span.Start), UnaryOperator.Not, operand);
        }

        return ParseComparison();
    }

    private QExpr ParseComparison()
    {
        var left = ParseAdditive();
        while (true)
        {
            var token = Current;
            if (Current.IsKeyword("IS"))
            {
                Advance();
                var negated = false;
                if (Current.IsKeyword("NOT")) { negated = true; Advance(); }
                ExpectKeyword("NULL");
                left = new IsNullExpr(Combine(left, token), left, negated);
                continue;
            }

            if (Current.IsKeyword("IN")) { Advance(); left = new BinaryExpr(Combine(left, Current), BinaryOperator.In, left, ParseAdditive()); continue; }
            if (Current.IsKeyword("NOT") && Peek(1).IsKeyword("IN"))
            {
                Advance();
                Advance();
                var right = ParseAdditive();
                var inner = new BinaryExpr(Combine(left, token), BinaryOperator.In, left, right);
                left = new UnaryExpr(Combine(left, token), UnaryOperator.Not, inner);
                continue;
            }

            if (Current.IsKeyword("STARTS") && Peek(1).IsKeyword("WITH"))
            {
                Advance(); Advance();
                left = new BinaryExpr(Combine(left, Current), BinaryOperator.StartsWith, left, ParseAdditive());
                continue;
            }

            if (Current.IsKeyword("ENDS") && Peek(1).IsKeyword("WITH"))
            {
                Advance(); Advance();
                left = new BinaryExpr(Combine(left, Current), BinaryOperator.EndsWith, left, ParseAdditive());
                continue;
            }

            if (Current.IsKeyword("CONTAINS"))
            {
                Advance();
                left = new BinaryExpr(Combine(left, Current), BinaryOperator.Contains, left, ParseAdditive());
                continue;
            }

            BinaryOperator? op = Current.Kind == TokenKind.Symbol ? Current.Text switch
            {
                "=" => BinaryOperator.Equal,
                "<>" or "!=" => BinaryOperator.NotEqual,
                "<" => BinaryOperator.LessThan,
                "<=" => BinaryOperator.LessThanOrEqual,
                ">" => BinaryOperator.GreaterThan,
                ">=" => BinaryOperator.GreaterThanOrEqual,
                _ => null
            } : null;
            if (op is null) break;
            Advance();
            left = new BinaryExpr(Combine(left, Current), op.Value, left, ParseAdditive());
        }

        return left;
    }

    private QExpr ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (Current.IsSymbol("+") || Current.IsSymbol("-"))
        {
            var op = Current.IsSymbol("+") ? BinaryOperator.Add : BinaryOperator.Subtract;
            Advance();
            left = new BinaryExpr(Combine(left, Current), op, left, ParseMultiplicative());
        }

        return left;
    }

    private QExpr ParseMultiplicative()
    {
        var left = ParseUnary();
        while (Current.IsSymbol("*") || Current.IsSymbol("/") || Current.IsSymbol("%"))
        {
            var op = Current.IsSymbol("*") ? BinaryOperator.Multiply : Current.IsSymbol("/") ? BinaryOperator.Divide : BinaryOperator.Modulo;
            Advance();
            left = new BinaryExpr(Combine(left, Current), op, left, ParseUnary());
        }

        return left;
    }

    private QExpr ParseUnary()
    {
        if (Current.IsSymbol("-"))
        {
            var token = Current;
            Advance();
            var operand = ParseUnary();
            return new UnaryExpr(new TextSpan(token.Span.Start, operand.Span.End - token.Span.Start), UnaryOperator.Negate, operand);
        }

        return ParsePostfix();
    }

    private QExpr ParsePostfix()
    {
        var expression = ParsePrimary();
        while (true)
        {
            if (MatchSymbol("."))
            {
                var property = ExpectIdentifier();
                expression = new PropertyExpr(new TextSpan(expression.Span.Start, Current.Span.Start - expression.Span.Start), expression, property);
            }
            else if (MatchSymbol("["))
            {
                var index = ParseExpression();
                var close = ExpectSymbol("]");
                expression = new IndexExpr(new TextSpan(expression.Span.Start, close.Span.End - expression.Span.Start), expression, index);
            }
            else
            {
                break;
            }
        }

        return expression;
    }

    private QExpr ParsePrimary()
    {
        var token = Current;
        if (MatchSymbol("("))
        {
            var inner = ParseExpression();
            ExpectSymbol(")");
            return inner;
        }

        if (token.Kind == TokenKind.Integer) { Advance(); return new LiteralExpr(token.Span, token.Value); }
        if (token.Kind == TokenKind.Float) { Advance(); return new LiteralExpr(token.Span, token.Value); }
        if (token.Kind == TokenKind.String) { Advance(); return new LiteralExpr(token.Span, token.Value); }
        if (token.Kind == TokenKind.Parameter) { Advance(); return new ParameterExpr(token.Span, token.Text); }
        if (token.IsKeyword("NULL")) { Advance(); return new LiteralExpr(token.Span, null); }
        if (token.IsKeyword("TRUE")) { Advance(); return new LiteralExpr(token.Span, true); }
        if (token.IsKeyword("FALSE")) { Advance(); return new LiteralExpr(token.Span, false); }
        if (token.IsKeyword("CASE")) return ParseCase();
        if (token.Kind == TokenKind.Identifier)
        {
            Advance();
            if (Current.IsSymbol("("))
            {
                Advance();
                var distinct = false;
                if (Current.IsKeyword("DISTINCT")) { distinct = true; Advance(); }
                var args = new List<QExpr>();
                if (Current.IsSymbol("*"))
                {
                    var star = Current;
                    Advance();
                    if (distinct) throw Syntax(star.Span.Start, "DISTINCT cannot be combined with '*'.");
                    args.Add(new StarExpr(star.Span));
                }
                else if (!Current.IsSymbol(")"))
                {
                    do { args.Add(ParseExpression()); }
                    while (MatchSymbol(","));
                }

                var close = ExpectSymbol(")");
                return new FunctionCallExpr(new TextSpan(token.Span.Start, close.Span.End - token.Span.Start), token.Text, args, distinct);
            }

            return new VariableExpr(token.Span, token.Text);
        }

        if (Current.IsSymbol("["))
        {
            Advance();
            var items = new List<QExpr>();
            if (!Current.IsSymbol("]"))
            {
                do { items.Add(ParseExpression()); }
                while (MatchSymbol(","));
            }

            var close = ExpectSymbol("]");
            return new ListExpr(new TextSpan(token.Span.Start, close.Span.End - token.Span.Start), items);
        }

        throw Syntax(token.Span.Start, $"Unexpected token '{token.Text}' in expression.");
    }

    private QExpr ParseCase()
    {
        var start = Current.Span.Start;
        ExpectKeyword("CASE");
        QExpr? operand = null;
        if (!Current.IsKeyword("WHEN")) operand = ParseExpression();
        var branches = new List<(QExpr When, QExpr Then)>();
        while (Current.IsKeyword("WHEN"))
        {
            Advance();
            var when = ParseExpression();
            ExpectKeyword("THEN");
            var then = ParseExpression();
            branches.Add((when, then));
        }

        if (branches.Count == 0) throw Syntax(Current.Span.Start, "CASE requires at least one WHEN branch.");
        QExpr? elseExpr = null;
        if (Current.IsKeyword("ELSE"))
        {
            Advance();
            elseExpr = ParseExpression();
        }

        var end = Current;
        ExpectKeyword("END");
        return new CaseExpr(new TextSpan(start, end.Span.End - start), operand, branches, elseExpr);
    }

    private TextSpan Combine(QExpr left, Token current) => new(left.Span.Start, Math.Max(left.Span.End, current.Span.End) - left.Span.Start);

    private void EnterDepth()
    {
        _depth++;
        if (_depth > _maxDepth) throw new QueryLimitException("BRAID-QUERY-102", $"Query nesting depth exceeds configured limit {_maxDepth}.");
    }

    private Token ExpectSymbol(string symbol)
    {
        if (!Current.IsSymbol(symbol)) throw Syntax(Current.Span.Start, $"Expected '{symbol}' but found '{Current.Text}'.");
        var token = Current;
        Advance();
        return token;
    }

    private void ExpectKeyword(string keyword)
    {
        if (!Current.IsKeyword(keyword)) throw Syntax(Current.Span.Start, $"Expected '{keyword}' but found '{Current.Text}'.");
        Advance();
    }

    private string ExpectIdentifier()
    {
        if (Current.Kind != TokenKind.Identifier) throw Syntax(Current.Span.Start, $"Expected an identifier but found '{Current.Text}'.");
        var text = Current.Text;
        Advance();
        return text;
    }

    private bool MatchSymbol(string symbol)
    {
        if (!Current.IsSymbol(symbol)) return false;
        Advance();
        return true;
    }

    private void Advance() => _index++;

    private bool IsClauseKeyword(string text)
        => text.Equals("MATCH", StringComparison.OrdinalIgnoreCase) || text.Equals("RETURN", StringComparison.OrdinalIgnoreCase)
            || text.Equals("OPTIONAL", StringComparison.OrdinalIgnoreCase) || text.Equals("CREATE", StringComparison.OrdinalIgnoreCase)
            || text.Equals("INSERT", StringComparison.OrdinalIgnoreCase) || text.Equals("SET", StringComparison.OrdinalIgnoreCase)
            || text.Equals("REMOVE", StringComparison.OrdinalIgnoreCase) || text.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
            || text.Equals("WHERE", StringComparison.OrdinalIgnoreCase) || text.Equals("DETACH", StringComparison.OrdinalIgnoreCase);

    private bool IsRelKeyword(Token token)
        => token.IsKeyword("WHERE") || token.IsKeyword("TRAIL") || token.IsKeyword("WALK");

    private QuerySyntaxException Syntax(int position, string message) => new("BRAID-QUERY-101", message, position);

    private QuerySyntaxException Unsupported(Token token)
    {
        if (token.Kind == TokenKind.Identifier)
        {
            var upper = token.Text.ToUpperInvariant();
            if (upper is "MERGE" or "CALL" or "UNION" or "INTERSECT" or "EXCEPT" or "WITH" or "LET" or "FOR" or "NEXT" or "USE" or "START")
                return new QuerySyntaxException("BRAID-QUERY-101", $"Clause '{upper}' is not supported in the v1.0 text subset.", token.Span.Start);
        }

        return Syntax(token.Span.Start, $"Unexpected token '{token.Text}'.");
    }
}


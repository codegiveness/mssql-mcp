using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace mssql_mcp.Core;

/// <summary>
/// Bounds the work ScriptDom's full parse can do, before it runs. The parser backtracks on
/// nested parentheses in table-source position when the nesting is unbalanced or otherwise
/// erroneous: per statement, its cost grows about tenfold for every eight extra levels
/// (depth 16 ≈ 8 ms, depth 24 ≈ 80 ms, depth 32 ≈ 0.9 s), and error recovery at each statement
/// or batch boundary pays that cost again. Balanced, valid nesting stays cheap.
/// The parser and its visitors also recurse once or more for each level of the syntax tree, so a
/// long chain (<c>1+1+1…</c>) or nested <c>CASE</c> can overflow the stack, which ends the process.
/// Tokenizing is linear, so these checks are cheap.
/// </summary>
/// <remarks>
/// Three limits apply. <see cref="MaxChainLength"/> bounds the depth of the syntax tree and works
/// together with <see cref="RunWithParserStack"/>: the costliest syntax, nested <c>CASE</c>,
/// overflows the 64 MB stack at about 37,000 levels, and an 8 MB stack at about 4,600.
/// <see cref="MaxParenthesisDepth"/> caps the deepest nesting. The nesting
/// cost caps total work across the whole input: every local nesting peak (where depth stops
/// rising, including an unclosed peak at the end) deeper than <see cref="FreeDepth"/> adds
/// 2^((peak − FreeDepth) × 5 / 12), which follows the measured tenfold-per-eight-levels growth.
/// One depth-32 peak uses the whole <see cref="MaxNestingCost"/>; about ten depth-24 peaks
/// (≈ 0.8 s) fit, while repeated deep statements are refused. Charging peaks rather than every
/// parenthesis keeps many deep but cheap expressions (wide reports, nested REPLACE calls)
/// within budget. Peaks at depth <see cref="FreeDepth"/> or less cost nothing.
/// </remarks>
public static class SqlNestingLimit
{
    /// <summary>Deepest parenthesis nesting the Guard and the statement classifier will parse.</summary>
    public const int MaxParenthesisDepth = 32;

    /// <summary>
    /// Most operators and nesting keywords (<c>CASE</c>, <c>UNION</c>, <c>JOIN</c>, <c>IF</c>, <c>BEGIN</c>)
    /// that may add up to one path through the syntax tree.
    /// </summary>
    public const int MaxChainLength = 10_000;

    private const int ParserStackBytes = 64 * 1024 * 1024;

    /// <summary>Nesting depth up to which peaks add no cost.</summary>
    public const int FreeDepth = 8;

    /// <summary>Total nesting cost allowed for one input: exactly one depth-32 peak.</summary>
    public const double MaxNestingCost = 1024;

    /// <summary>
    /// Returns a rejection detail when <paramref name="sql"/> exceeds a limit, or
    /// <see langword="null"/> when the parser may run. Only parenthesis tokens count, not
    /// parentheses inside literals, comments or quoted identifiers.
    /// </summary>
    public static string? FindViolation(string sql)
    {
        (int maxDepth, double cost, int chain) = Scan(sql);
        if (maxDepth > MaxParenthesisDepth)
        {
            return $"Parenthesis nesting depth {maxDepth} exceeds the limit of {MaxParenthesisDepth}.";
        }
        if (chain > MaxChainLength)
        {
            return $"A chain of about {chain} operators or nested keywords (such as AND, OR, +, CASE, UNION, JOIN, IF, BEGIN) exceeds the limit of {MaxChainLength}. Use an IN list, or split the SQL.";
        }
        return cost > MaxNestingCost
            ? $"Deeply nested parentheses exceed the parser work budget ({cost:F0} > {MaxNestingCost:F0})."
            : null;
    }

    /// <summary>Returns the deepest parenthesis nesting and the total nesting cost.</summary>
    public static (int MaxDepth, double Cost) Measure(string sql)
    {
        (int maxDepth, double cost, _) = Scan(sql);
        return (maxDepth, cost);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a thread whose stack is large enough to parse and visit any SQL that
    /// <see cref="FindViolation"/> lets through. Default stacks differ by platform and can be as small as 1 MB.
    /// </summary>
    internal static T RunWithParserStack<T>(Func<T> work)
    {
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        Thread thread = new(
            () =>
            {
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
            },
            ParserStackBytes)
        {
            IsBackground = true,
        };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    private static (int MaxDepth, double Cost, int Chain) Scan(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        TSql160Parser parser = new(initialQuotedIdentifiers: false);
        using StringReader reader = new(sql);
        int depth = 0;
        int maxDepth = 0;
        bool rising = false;
        double cost = 0;
        List<ChainLevel> levels = [default];
        TSqlTokenType previous = TSqlTokenType.None;
        foreach (TSqlParserToken token in parser.GetTokenStream(reader, out _))
        {
            if (token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment)
            {
                continue;
            }
            CollectionsMarshal.AsSpan(levels)[^1].Count(token, previous);
            previous = token.TokenType;
            if (token.TokenType == TSqlTokenType.LeftParenthesis)
            {
                levels.Add(default);
                depth++;
                maxDepth = Math.Max(maxDepth, depth);
                rising = true;
            }
            else if (token.TokenType == TSqlTokenType.RightParenthesis && depth > 0)
            {
                if (rising)
                {
                    cost += PeakCost(depth);
                    rising = false;
                }
                depth--;
                CloseLevel(levels);
            }
        }
        if (rising)
        {
            cost += PeakCost(depth);
        }
        while (levels.Count > 1)
        {
            CloseLevel(levels);
        }
        return (maxDepth, cost, levels[0].Length);
    }

    private static void CloseLevel(List<ChainLevel> levels)
    {
        int length = levels[^1].Length;
        levels.RemoveAt(levels.Count - 1);
        CollectionsMarshal.AsSpan(levels)[^1].AddInner(length);
    }

    // Multiplying before dividing keeps the depth-32 peak at exactly 2^10.
    private static double PeakCost(int peak) =>
        peak <= FreeDepth ? 0 : Math.Pow(2, (peak - FreeDepth) * 5.0 / 12.0);

    /// <summary>
    /// Counts, between one pair of parentheses, the tokens that can make the syntax tree deeper. The result
    /// is never less than the longest chain. Operators in different list items, queries or statements are
    /// siblings, so a separator starts a new operator chain. Set operations, joins and blocks can continue
    /// after a separator, so their count starts again only with a new batch.
    /// </summary>
    private struct ChainLevel
    {
        private int _blocks;
        private int _operators;
        private int _inner;
        private int _longest;
        private int _earlierBatches;

        public readonly int Length => Math.Max(_earlierBatches, _blocks + Math.Max(_longest, _operators + _inner));

        public void AddInner(int length) => _inner = Math.Max(_inner, length);

        public void Count(TSqlParserToken token, TSqlTokenType previous)
        {
            switch (token.TokenType)
            {
                case TSqlTokenType.Comma:
                case TSqlTokenType.Semicolon:
                case TSqlTokenType.Select:
                    _longest = Math.Max(_longest, _operators + _inner);
                    _operators = 0;
                    _inner = 0;
                    break;
                case TSqlTokenType.Go:
                    _earlierBatches = Length;
                    _longest = 0;
                    _blocks = 0;
                    _operators = 0;
                    _inner = 0;
                    break;
                case TSqlTokenType.Union:
                case TSqlTokenType.Except:
                case TSqlTokenType.Intersect:
                case TSqlTokenType.Join:
                case TSqlTokenType.Pivot:
                case TSqlTokenType.Unpivot:
                case TSqlTokenType.Begin:
                case TSqlTokenType.If:
                case TSqlTokenType.While:
                case TSqlTokenType.LeftCurly:
                case TSqlTokenType.Identifier when token.Text.Equals("APPLY", StringComparison.OrdinalIgnoreCase):
                    _blocks++;
                    break;
                case TSqlTokenType.Plus:
                case TSqlTokenType.Minus:
                case TSqlTokenType.Star:
                case TSqlTokenType.Divide:
                case TSqlTokenType.PercentSign:
                case TSqlTokenType.Ampersand:
                case TSqlTokenType.VerticalLine:
                case TSqlTokenType.Circumflex:
                case TSqlTokenType.Tilde:
                case TSqlTokenType.LeftShift:
                case TSqlTokenType.RightShift:
                case TSqlTokenType.Concat:
                case TSqlTokenType.And:
                case TSqlTokenType.Or:
                case TSqlTokenType.Not:
                case TSqlTokenType.Dot when previous == TSqlTokenType.RightParenthesis:
                case TSqlTokenType.Identifier when token.Text.Equals("AT", StringComparison.OrdinalIgnoreCase):
                    _operators++;
                    break;
                // A level of CASE takes far more stack than a level of an operator chain.
                case TSqlTokenType.Case:
                    _operators += 2;
                    break;
                default:
                    break;
            }
        }
    }
}

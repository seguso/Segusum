using Antlr4.Runtime;
using Segusum.Scripting.Core;
using static Segusum.Scripting.Antlr.Generated.SegGrammarParser;

namespace Segusum.Scripting.Antlr;

/// <summary>Experimental line-oriented compatibility boundary. This is not
/// a replacement lexer and does not consult the handwritten parser or AST.
/// It preserves original token offsets, folds structural whitespace and
/// turns narrative payloads into opaque tokens before ANTLR prediction.
/// </summary>
internal static class LogicalTokenFramer
{
    private static bool IsWord(int type) => type == ID || (type >= WORLD && type <= WAS_SEEN_AT_LEAST_ONCE);

    private static bool IsBinary(int type) => type is AND or OR or NOT or EQ or NE or GT or GE or LT or LE
        or PLUS or MINUS or STAR or SLASH or PERCENT;

    private static bool IsExplicitStatement(int type) => type is
        WORLD or STATE or DEF or COMBINE or USE or PICKUP or TALK_HERE or CANCEL_TEXT_INPUT
        or SUBMIT_TEXT_INPUT or ROOM_CHANGED or BEFORE_ROOM_CHANGE or AFTER_ACTION_EXECUTED
        or BEFORE_ACTION_EXECUTED or START_GAME or ADD or VAR or NEXT or IF or ELIF or ELSE
        or END or RET or FOR or NAMED_CUTSCENE or CALL or MAKES_NO_SENSE or PREVENT_ROOM_CHANGE
        or MARK_HAPPENED_ONCE or MARK_HAPPENED or FINISH_GAME or DO_NOT_ADVANCE_TIME or TEXT_INPUT;

    public static List<IToken> Frame(DslSource source, IReadOnlyList<DslToken> input, CancellationToken ct, bool profile = true)
    {
        var result = new List<IToken>(Math.Min(input.Count, Math.Max(16, input.Count / 2)));
        var logical = new List<IToken>();
        int parens = 0, brackets = 0;
        bool namedHeader = false;
        int rawCount = 0;
        DslToken? pendingBreak = null;

        void Append(DslToken token, int type)
        {
            if (logical.Count == 0) namedHeader = type == NAMED_CUTSCENE;
            if (type == LPAREN) parens++;
            if (type == RPAREN) parens--;
            if (type == LBRACKET) brackets++;
            if (type == RBRACKET) brackets--;
            if (type == COLON && parens == 0 && brackets == 0) namedHeader = false;
            logical.Add(AntlrFrontend.Adapt(token, type));
        }

        void Flush(DslToken boundary)
        {
            if (logical.Count == 0) return;
            result.AddRange(logical);
            result.Add(new CommonToken(NL, "\n")
            {
                StartIndex = boundary.Span.Start, StopIndex = boundary.Kind == DslTokenKind.NewLine ? boundary.Span.Start + boundary.Span.Length - 1 : boundary.Span.Start - 1,
                Line = boundary.Span.Line, Column = boundary.Span.Column - 1
            });
            logical.Clear();
            parens = brackets = 0;
            namedHeader = false;
            pendingBreak = null;
        }

        // Raw statements own their entire physical line, including embedded
        // semicolons, parentheses, keywords, and the optional insta suffix.
        // Do not infer a dialogue from a colon in a declaration/condition.
        int RawMarker(int start, int head)
        {
            if (head == NAR || head == NAR_ROOM)
                return input[start + 1].Kind == DslTokenKind.Colon ? start + 1 : start;
            if (head == NAR_IMG)
            {
                for (int j = start + 1; input[j].Kind is not (DslTokenKind.NewLine or DslTokenKind.EndOfFile); j++)
                    if (input[j].Kind == DslTokenKind.Colon) return j;
                return -1;
            }
            return IsWord(head) && !IsExplicitStatement(head) && input[start + 1].Kind == DslTokenKind.Colon ? start + 1 : -1;
        }

        for (int i = 0; i < input.Count;)
        {
            ct.ThrowIfCancellationRequested();
            var token = input[i];
            int type = AntlrFrontend.TokenType(token);
            if (type == TokenConstants.EOF)
            {
                Flush(pendingBreak ?? token);
                result.Add(AntlrFrontend.Adapt(token, type));
                break;
            }
            if (type == NL)
            {
                // Leave the decision until the next real token. This
                // collapses blank/comment-only lines and supports operators
                // at the start of a continuation line.
                if (logical.Count > 0) pendingBreak ??= token;
                i++;
                continue;
            }

            if (pendingBreak != null)
            {
                bool continuation = parens > 0 || brackets > 0 || namedHeader ||
                    IsBinary(type) || (logical.Count > 0 &&
                        (IsBinary(logical[logical.Count - 1].Type) || logical[logical.Count - 1].Type == ASSIGN));
                // Generic type names may end in '>' or '?', so only a
                // following operator / open delimiter unambiguously extends
                // a completed type-bearing declaration. A header colon
                // always ends a line-oriented block header.
                if (!continuation) Flush(pendingBreak.Value);
                pendingBreak = null;
            }

            if (type == SEMI && parens <= 0 && brackets <= 0 && !namedHeader)
            {
                Flush(token);
                i++;
                continue;
            }
            if (type == SEMI && brackets > 0)
            {
                // List literals accept newline/semicolon separators.
                i++;
                continue;
            }

            if (logical.Count == 0)
            {
                int marker = RawMarker(i, type);
                if (marker >= 0)
                {
                    for (; i <= marker; i++) Append(input[i], AntlrFrontend.TokenType(input[i]));
                    int start = input[marker].Span.Start + input[marker].Span.Length;
                    int end = source.Text.IndexOf('\n', start);
                    if (end < 0) end = source.Text.Length;
                    var markerToken = input[marker];
                    logical.Add(new CommonToken(RAW_TEXT, source.Text.Substring(start, end - start))
                    {
                        StartIndex = start, StopIndex = end - 1, Line = markerToken.Span.Line,
                        Column = markerToken.Span.Column - 1 + markerToken.Span.Length
                    });
                    rawCount++;
                    while (input[i].Kind is not (DslTokenKind.NewLine or DslTokenKind.EndOfFile)) i++;
                    Flush(input[i]);
                    if (input[i].Kind == DslTokenKind.NewLine) i++;
                    continue;
                }
            }

            Append(token, type);
            i++;
        }
        if (profile) Console.Error.WriteLine($"antlrFrame originalTokens={input.Count} normalizedTokens={result.Count} rawPayloads={rawCount}");
        return result;
    }
}

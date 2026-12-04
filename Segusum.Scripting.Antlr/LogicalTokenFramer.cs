using Antlr4.Runtime;
using Segusum.Scripting.Core;
using static Segusum.Scripting.Antlr.Generated.SegGrammarParser;

namespace Segusum.Scripting.Antlr;

/// <summary>Experimental line-oriented compatibility boundary. This is not
/// a replacement lexer and does not consult the handwritten parser or AST.
/// It preserves original token offsets, folds structural whitespace and
/// turns narrative payloads into opaque tokens before ANTLR prediction.
/// </summary>
// The original lexer determines the first narrative token and physical
// terminator, which are significant for the legacy AST's raw-text spans.
internal sealed class RawPayloadToken : CommonToken
{
    public SourceSpan FirstSpan { get; }
    public SourceSpan BoundarySpan { get; }

    public RawPayloadToken(int payloadStart, int payloadEnd, string text, SourceSpan marker,
        SourceSpan first, SourceSpan boundary) : base(RAW_TEXT, text)
    {
        // Initialize directly from the constructor arguments. CommonToken
        // has inherited start/stop fields; do not shadow them with primary
        // constructor parameters and read them later in a method.
        StartIndex = payloadStart;
        StopIndex = payloadEnd - 1;
        Line = marker.Line;
        Column = marker.Column - 1 + marker.Length;
        FirstSpan = first;
        BoundarySpan = boundary;
    }
}

internal static class LogicalTokenFramer
{
    private static int FindInstaMarker(string text, int start, int end)
    {
        bool quoted = false;
        for (int i = start; i + 5 < end; i++)
        {
            if (text[i] == '"' && (i == start || text[i - 1] != '\\')) quoted = !quoted;
            if (!quoted && string.CompareOrdinal(text, i, "insta:", 0, 6) == 0 &&
                (i == start || !char.IsLetterOrDigit(text[i - 1]) && text[i - 1] != '_')) return i;
        }
        return -1;
    }

    private static bool IsWord(int type) => type == ID || (type >= WORLD && type <= WAS_SEEN_AT_LEAST_ONCE);

    private static bool IsBinary(int type) => type is AND or OR or NOT or EQ or NE or GT or GE or LT or LE
        or PLUS or MINUS or STAR or SLASH or PERCENT;

    private static bool IsExplicitStatement(int type) => type is
        WORLD or STATE or DEF or COMBINE or USE or PICKUP or TALK_HERE or CANCEL_TEXT_INPUT
        or SUBMIT_TEXT_INPUT or ROOM_CHANGED or BEFORE_ROOM_CHANGE or AFTER_ACTION_EXECUTED
        or BEFORE_ACTION_EXECUTED or START_GAME or ADD or VAR or NEXT or IF or ELIF or ELSE
        or END or RET or FOR or NAMED_CUTSCENE or CALL or MAKES_NO_SENSE or PREVENT_ROOM_CHANGE
        or MARK_HAPPENED_ONCE or MARK_HAPPENED or FINISH_GAME or DO_NOT_ADVANCE_TIME or TEXT_INPUT;

    public static List<IToken> Frame(DslSource source, IReadOnlyList<DslToken> input,
        IReadOnlyList<IToken>? eager, CancellationToken ct, bool profile = true)
    {
        var result = new List<IToken>(Math.Min(input.Count, Math.Max(16, input.Count / 2)));
        var logical = new List<IToken>();
        int parens = 0, brackets = 0;
        bool namedHeader = false;
        int rawCount = 0;
        int pendingBreak = -1;

        int TypeAt(int index) => eager != null ? eager[index].Type : AntlrFrontend.TokenType(input[index]);
        IToken MaterializeAt(int index, int type) => eager != null ? eager[index] : AntlrFrontend.Materialize(input[index], type);

        void Append(int index, int type)
        {
            var token = MaterializeAt(index, type);
            if (logical.Count == 0) namedHeader = type == NAMED_CUTSCENE;
            if (type == LPAREN) parens++;
            if (type == RPAREN) parens--;
            if (type == LBRACKET) brackets++;
            if (type == RBRACKET) brackets--;
            if (type == COLON && parens == 0 && brackets == 0) namedHeader = false;
            logical.Add(token);
        }

        void Flush(int boundaryIndex)
        {
            if (logical.Count == 0) return;
            var boundary = input[boundaryIndex];
            var span = boundary.Span;
            result.AddRange(logical);
            result.Add(new CommonToken(NL, "\n")
            {
                StartIndex = span.Start,
                StopIndex = boundary.Kind == DslTokenKind.NewLine ? span.Start + span.Length - 1 : span.Start - 1,
                Line = span.Line, Column = span.Column - 1
            });
            logical.Clear();
            parens = brackets = 0;
            namedHeader = false;
            pendingBreak = -1;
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
            int type = TypeAt(i);
            if (type == TokenConstants.EOF)
            {
                Flush(pendingBreak >= 0 ? pendingBreak : i);
                result.Add(MaterializeAt(i, type));
                break;
            }
            if (type == NL)
            {
                // Leave the decision until the next real token. This
                // collapses blank/comment-only lines and supports operators
                // at the start of a continuation line.
                if (logical.Count > 0 && pendingBreak < 0) pendingBreak = i;
                i++;
                continue;
            }

            if (pendingBreak >= 0)
            {
                bool continuation = parens > 0 || brackets > 0 || namedHeader ||
                    IsBinary(type) || (logical.Count > 0 &&
                        (IsBinary(logical[logical.Count - 1].Type) || logical[logical.Count - 1].Type == ASSIGN));
                // Generic type names may end in '>' or '?', so only a
                // following operator / open delimiter unambiguously extends
                // a completed type-bearing declaration. A header colon
                // always ends a line-oriented block header.
                if (!continuation) Flush(pendingBreak);
                pendingBreak = -1;
            }

            if (type == SEMI && parens <= 0 && brackets <= 0 && !namedHeader)
            {
                Flush(i);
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
                    for (; i <= marker; i++) Append(i, TypeAt(i));
                    var markerSpan = input[marker].Span;
                    int start = markerSpan.Start + markerSpan.Length;
                    int end = source.Text.IndexOf('\n', start);
                    if (end < 0) end = source.Text.Length;
                    int first = i;
                    int boundary = i;
                    while (input[boundary].Kind is not (DslTokenKind.NewLine or DslTokenKind.EndOfFile))
                    {
                        if ((boundary & 255) == 0) ct.ThrowIfCancellationRequested();
                        boundary++;
                    }
                    // Only dialogue supports insta; narrative commands retain
                    // the entire line verbatim. Keep the legacy quote rule.
                    int insta = type is NAR or NAR_ROOM or NAR_IMG
                        ? -1 : FindInstaMarker(source.Text, start, end);
                    int payloadEnd = insta < 0 ? end : insta;
                    var payload = new RawPayloadToken(start, payloadEnd,
                        source.Text.Substring(start, payloadEnd - start), markerSpan,
                        input[first].Span, input[boundary].Span);
                    logical.Add(payload);
                    rawCount++;
                    if (insta >= 0)
                    {
                        while (i < boundary && input[i].Span.Start < insta) i++;
                        if (i >= boundary || input[i].Span.Start != insta || input[i].Text != "insta")
                            throw new InvalidOperationException("Dialogue insta marker is not a lexer token at " + insta);
                        logical.Add(AntlrFrontend.Materialize(input[i++], INSTA));
                        while (i < boundary) { Append(i, TypeAt(i)); i++; }
                    }
                    i = boundary;
                    Flush(i);
                    if (input[i].Kind == DslTokenKind.NewLine) i++;
                    continue;
                }
            }

            Append(i, type);
            i++;
        }
        if (profile) Console.Error.WriteLine($"antlrFrame originalTokens={input.Count} normalizedTokens={result.Count} rawPayloads={rawCount}");
        return result;
    }
}

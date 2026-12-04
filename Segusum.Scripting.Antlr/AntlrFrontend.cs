using Antlr4.Runtime;
using Segusum.Scripting.Core;
using Segusum.Scripting.Antlr.Generated;

namespace Segusum.Scripting.Antlr;

/// <summary>Experimental parse-tree frontend; the production parser remains
/// unchanged. The old lexer is the token/UTF-16 compatibility boundary.</summary>
public static class AntlrFrontend
{
    private static readonly Dictionary<string, int> Vocabulary = new(StringComparer.Ordinal)
    {
        ["world"] = SegGrammarParser.WORLD,
        ["state"] = SegGrammarParser.STATE,
        ["def"] = SegGrammarParser.DEF,
        ["ret"] = SegGrammarParser.RET,
        ["combine"] = SegGrammarParser.COMBINE,
        ["with"] = SegGrammarParser.WITH,
        ["use"] = SegGrammarParser.USE,
        ["here"] = SegGrammarParser.HERE,
        ["for"] = SegGrammarParser.FOR,
        ["pickup"] = SegGrammarParser.PICKUP,
        ["talk-here"] = SegGrammarParser.TALK_HERE,
        ["cancel-text-input"] = SegGrammarParser.CANCEL_TEXT_INPUT,
        ["submit-text-input"] = SegGrammarParser.SUBMIT_TEXT_INPUT,
        ["room-changed"] = SegGrammarParser.ROOM_CHANGED,
        ["before-room-change"] = SegGrammarParser.BEFORE_ROOM_CHANGE,
        ["after-action-executed"] = SegGrammarParser.AFTER_ACTION_EXECUTED,
        ["before-action-executed"] = SegGrammarParser.BEFORE_ACTION_EXECUTED,
        ["start-game"] = SegGrammarParser.START_GAME,
        ["add"] = SegGrammarParser.ADD,
        ["var"] = SegGrammarParser.VAR,
        ["new-cycle"] = SegGrammarParser.NEW_CYCLE,
        ["next"] = SegGrammarParser.NEXT,
        ["phrase"] = SegGrammarParser.PHRASE,
        ["exp"] = SegGrammarParser.EXP,
        ["possible-when"] = SegGrammarParser.POSSIBLE_WHEN,
        ["important"] = SegGrammarParser.IMPORTANT,
        ["once"] = SegGrammarParser.ONCE,
        ["forever"] = SegGrammarParser.FOREVER,
        ["when"] = SegGrammarParser.WHEN,
        ["end"] = SegGrammarParser.END,
        ["if"] = SegGrammarParser.IF,
        ["elif"] = SegGrammarParser.ELIF,
        ["else"] = SegGrammarParser.ELSE,
        ["then"] = SegGrammarParser.THEN,
        ["in"] = SegGrammarParser.IN,
        ["nar"] = SegGrammarParser.NAR,
        ["nar-room"] = SegGrammarParser.NAR_ROOM,
        ["nar-img"] = SegGrammarParser.NAR_IMG,
        ["size"] = SegGrammarParser.SIZE,
        ["show-in-text"] = SegGrammarParser.SHOW_IN_TEXT,
        ["call"] = SegGrammarParser.CALL,
        ["makes-no-sense"] = SegGrammarParser.MAKES_NO_SENSE,
        ["prevent-room-change"] = SegGrammarParser.PREVENT_ROOM_CHANGE,
        ["mark-happened-once"] = SegGrammarParser.MARK_HAPPENED_ONCE,
        ["mark-happened"] = SegGrammarParser.MARK_HAPPENED,
        ["finish-game"] = SegGrammarParser.FINISH_GAME,
        ["do-not-advance-time"] = SegGrammarParser.DO_NOT_ADVANCE_TIME,
        ["named-cutscene"] = SegGrammarParser.NAMED_CUTSCENE,
        ["text-input"] = SegGrammarParser.TEXT_INPUT,
        ["and"] = SegGrammarParser.AND,
        ["or"] = SegGrammarParser.OR,
        ["not"] = SegGrammarParser.NOT,
        ["exists"] = SegGrammarParser.EXISTS,
        ["from"] = SegGrammarParser.FROM,
        ["where"] = SegGrammarParser.WHERE,
        ["select"] = SegGrammarParser.SELECT,
        ["true"] = SegGrammarParser.TRUE,
        ["false"] = SegGrammarParser.FALSE,
        ["null"] = SegGrammarParser.NULL,
        ["ref"] = SegGrammarParser.REF,
        ["this"] = SegGrammarParser.THIS,
        ["not-seen-recently"] = SegGrammarParser.NOT_SEEN_RECENTLY,
        ["was-seen-at-least-once"] = SegGrammarParser.WAS_SEEN_AT_LEAST_ONCE,
        ["\n"] = SegGrammarParser.NL,
        [";"] = SegGrammarParser.SEMI,
        [":"] = SegGrammarParser.COLON,
        [","] = SegGrammarParser.COMMA,
        ["("] = SegGrammarParser.LPAREN,
        [")"] = SegGrammarParser.RPAREN,
        ["["] = SegGrammarParser.LBRACKET,
        ["]"] = SegGrammarParser.RBRACKET,
        ["."] = SegGrammarParser.DOT,
        ["="] = SegGrammarParser.ASSIGN,
        ["+="] = SegGrammarParser.PLUS_ASSIGN,
        ["-="] = SegGrammarParser.MINUS_ASSIGN,
        ["++"] = SegGrammarParser.INC,
        ["=="] = SegGrammarParser.EQ,
        ["!="] = SegGrammarParser.NE,
        [">="] = SegGrammarParser.GE,
        ["<="] = SegGrammarParser.LE,
        [">"] = SegGrammarParser.GT,
        ["<"] = SegGrammarParser.LT,
        ["+"] = SegGrammarParser.PLUS,
        ["-"] = SegGrammarParser.MINUS,
        ["*"] = SegGrammarParser.STAR,
        ["/"] = SegGrammarParser.SLASH,
        ["%"] = SegGrammarParser.PERCENT,
        ["?"] = SegGrammarParser.QUESTION,
    };

    public sealed record SyntaxIssue(int Line, int Column, int Offset, string Token, string Message);
    public sealed record ParseResult(SegGrammarParser.DocumentContext Tree,
        IReadOnlyList<DslDiagnostic> LexerDiagnostics, IReadOnlyList<SyntaxIssue> SyntaxDiagnostics,
        int TokenCount);

    public static ParseResult Parse(DslSource source, CancellationToken cancellationToken = default)
    {
        var lexerDiagnostics = new List<DslDiagnostic>();
        var tokens = DslLexer.Lex(source, lexerDiagnostics, cancellationToken);
        var adapted = new List<IToken>(tokens.Count);
        foreach (var token in tokens)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kind = token.Kind switch
            {
                DslTokenKind.EndOfFile => TokenConstants.EOF,
                DslTokenKind.String => SegGrammarParser.STRING,
                DslTokenKind.Number => SegGrammarParser.NUMBER,
                _ => Vocabulary.TryGetValue(token.Text, out int type) ? type :
                    token.Kind == DslTokenKind.Identifier ? SegGrammarParser.ID : SegGrammarParser.OTHER
            };
            adapted.Add(new CommonToken(kind, token.Text)
            {
                StartIndex = token.Span.Start,
                StopIndex = token.Span.Start + token.Span.Length - 1,
                Line = token.Span.Line,
                Column = token.Span.Column - 1
            });
        }
        var stream = new CommonTokenStream(new ListTokenSource(adapted, source.Path));
        var parser = new SegGrammarParser(stream);
        var syntaxDiagnostics = new List<SyntaxIssue>();
        parser.RemoveErrorListeners();
        parser.AddErrorListener(new ErrorCollector(syntaxDiagnostics));
        var tree = parser.document();
        cancellationToken.ThrowIfCancellationRequested();
        return new ParseResult(tree, lexerDiagnostics, syntaxDiagnostics, adapted.Count);
    }

    private sealed class ErrorCollector(List<SyntaxIssue> issues) : BaseErrorListener
    {
        public override void SyntaxError(TextWriter output, IRecognizer recognizer, IToken offendingSymbol,
            int line, int charPositionInLine, string msg, RecognitionException e)
        {
            issues.Add(new SyntaxIssue(line, charPositionInLine + 1,
                offendingSymbol?.StartIndex ?? -1, offendingSymbol?.Text ?? "", msg));
        }
    }
}

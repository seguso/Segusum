using Antlr4.Runtime;

namespace Segusum.Scripting.Antlr;

/// <summary>
/// The compatibility adapter supplies text and UTF-16 offsets directly,
/// not an ANTLR lexer-backed character stream. CommonToken.TokenSource can
/// therefore be null. The default runtime recovery dereferences that source
/// while inserting a missing token. Preserve recovery, using the active
/// stream's token factory and the current token's optional character stream.
/// </summary>
internal sealed class FramedTokenErrorStrategy : DefaultErrorStrategy
{
    protected override IToken ConstructToken(ITokenSource tokenSource, int expectedTokenType,
        string tokenText, IToken current)
        => tokenSource.TokenFactory.Create(Tuple.Create(tokenSource, current.InputStream),
            expectedTokenType, tokenText, TokenConstants.DefaultChannel, -1, -1,
            current.Line, current.Column);
}

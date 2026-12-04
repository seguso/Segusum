grammar SegGrammar;

// Tranche 7: grammar prototype. The compatibility token adapter supplies
// UTF-16 offsets and the exact existing lexer contract; the generated lexer
// is not used by the smoke runner. Contextual keywords remain legal names.

@parser::members {
    private bool IsWord(int type) {
        return type == ID || (type >= WORLD && type <= WAS_SEEN_AT_LEAST_ONCE);
    }

    private bool ArgumentStart(bool selectBoundary) {
        int type = TokenStream.LA(1);
        if (type == NUMBER || type == STRING || type == LPAREN || type == LBRACKET) return true;
        if (!IsWord(type)) return false;
        return type != AND && type != OR && type != IF && type != THEN &&
            type != ELSE && type != ELIF && type != END && type != WHEN &&
            type != WITH && type != FOR && type != HERE &&
            (!selectBoundary || type != SELECT);
    }

    private bool NamedArgumentStart() {
        int next = TokenStream.LA(3);
        return IsWord(TokenStream.LA(1)) && TokenStream.LA(2) == COLON &&
            next != NL && next != TokenConstants.EOF;
    }

    private bool GenericStatementStart() {
        switch (TokenStream.LA(1)) {
            case END: case ELIF: case ELSE:
            case IF: case RET: case VAR: case FOR: case NEXT: case ADD:
            case NAR: case NAR_ROOM: case NAR_IMG: case CALL:
            case MAKES_NO_SENSE: case PREVENT_ROOM_CHANGE:
            case MARK_HAPPENED_ONCE: case MARK_HAPPENED: case FINISH_GAME:
            case DO_NOT_ADVANCE_TIME: case NAMED_CUTSCENE: case TEXT_INPUT:
                return false;
            default: return IsWord(TokenStream.LA(1));
        }
    }

    private bool HandlerStatementStart() {
        int type = TokenStream.LA(1);
        return type != PHRASE && type != EXP && type != POSSIBLE_WHEN;
    }

    private bool CycleStatementStart() { return TokenStream.LA(1) != WHEN; }
}

// The entry point consumes the complete document, not a prefix.
document : separators WORLD word separators (declaration separators)* EOF ;
declaration
    : stateDeclaration
    | functionDeclaration
    | handlerDeclaration
    | eventDeclaration
    | cycleDeclaration
    | topLevelAdd
    | NEXT expression[true, false]
    ;
stateDeclaration : STATE word COLON word ASSIGN expression[true, false] ;
functionDeclaration : DEF word (parameter COMMA?)* (RET typeName)? COLON body END ;
parameter : {TokenStream.LA(1) != RET}? word COLON typeName ;
typeName : word (LT typeName (COMMA typeName)* GT)? (LBRACKET RBRACKET)* QUESTION? ;
handlerDeclaration : handlerHeader COLON separators (handlerItem separators)* END ;
handlerHeader
    : COMBINE word WITH word
    | USE word (FOR word | HERE)
    | (PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED) word
    ;
handlerItem
    : PHRASE expression[true, false]
    | EXP expression[true, false]
    | POSSIBLE_WHEN expression[true, false]
    | {HandlerStatementStart()}? statement
    ;
eventDeclaration : (BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME) COLON body END ;
cycleDeclaration : VAR word ASSIGN NEW_CYCLE ;
cycleHeader : ADD word word IMPORTANT? (ONCE | FOREVER)? ;
topLevelAdd : cycleHeader separators (topLevelCycleItem separators)* END ;
topLevelCycleItem : WHEN expression[true, false] | {CycleStatementStart()}? statement ;
// Nested add chains can omit END before the next sibling ADD. Only the
// last element of such a chain consumes END, as in the handwritten parser.
nestedAdd : cycleHeader separators (nestedCycleItem separators)* (END | {TokenStream.LA(1) == ADD}?) ;
nestedCycleItem : WHEN expression[true, false] | {CycleStatementStart()}? nonAddStatement ;
body : separators (statement separators)* ;
statement : nestedAdd | nonAddStatement ;
nonAddStatement
    : ifStatement
    | RET ({TokenStream.LA(1) != NL && TokenStream.LA(1) != SEMI && TokenStream.LA(1) != TokenConstants.EOF}? expression[true, false])?
    | VAR word (COLON typeName)? ASSIGN expression[true, false]
    | FOR word IN expression[true, false] COLON body END
    | NEXT expression[true, false]
    | (MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | FINISH_GAME | DO_NOT_ADVANCE_TIME)
    | (MARK_HAPPENED_ONCE | MARK_HAPPENED | TEXT_INPUT) expression[true, false]
    | namedCutscene
    | (NAR | NAR_ROOM) COLON? rawLine
    | NAR_IMG simpleAtom (SIZE word | SHOW_IN_TEXT)* COLON rawLine
    | {GenericStatementStart()}? genericStatement
    ;
ifStatement : IF expression[true, false] COLON body (ELIF expression[true, false] COLON body)* (ELSE COLON body)? END ;
namedCutscene : NAMED_CUTSCENE word NL* simpleAtom (NL* (listValue[false] | simpleAtom))* NL* COLON body END ;
genericStatement
    : word (COLON rawLine
           | INC
           | (ASSIGN | PLUS_ASSIGN | MINUS_ASSIGN) expression[true, false]
           | DOT word (ASSIGN expression[true, false] | arguments[false])
           | arguments[false])
    ;
// The text is sliced from the original source by the future AST builder,
// not reconstructed from tokens (spaces, quotes and punctuation matter).
// The dialogue insta: suffix is intentionally retained in this raw context.
rawLine : (~NL)* (NL | {TokenStream.LA(1) == TokenConstants.EOF}?) ;
simpleAtom : STRING | NUMBER | word ;
separators : (NL | SEMI)* ;

// Expression precedence mirrors the Pratt parser. A newline can continue
// an expression only before a binary operator or when a prefix is required.
expression[bool calls, bool selectBoundary] : orExpr[$calls, $selectBoundary] ;
orExpr[bool calls, bool selectBoundary]
    : andExpr[$calls, $selectBoundary] (NL* OR andExpr[$calls, $selectBoundary])*
    ;
andExpr[bool calls, bool selectBoundary]
    : notExpr[$calls, $selectBoundary] (NL* AND notExpr[$calls, $selectBoundary])*
    ;
// The old parser also accepts NOT as a binary precedence-3 token.
// Preserve recognition; semantic equivalence is checked in tranche 8/9.
notExpr[bool calls, bool selectBoundary]
    : comparison[$calls, $selectBoundary] (NL* NOT comparison[$calls, $selectBoundary])*
    ;
comparison[bool calls, bool selectBoundary]
    : additive[$calls, $selectBoundary] (NL* (EQ | NE | GT | GE | LT | LE) additive[$calls, $selectBoundary])*
    ;
additive[bool calls, bool selectBoundary]
    : multiplicative[$calls, $selectBoundary] (NL* (PLUS | MINUS) multiplicative[$calls, $selectBoundary])*
    ;
multiplicative[bool calls, bool selectBoundary]
    : prefix[$calls, $selectBoundary] (NL* (STAR | SLASH | PERCENT) prefix[$calls, $selectBoundary])*
    ;
prefix[bool calls, bool selectBoundary]
    : NL* (NOT comparison[$calls, $selectBoundary]
          | IF expression[$calls, $selectBoundary] THEN expression[$calls, $selectBoundary] ELSE expression[$calls, $selectBoundary]
          | EXISTS LBRACKET separators FROM collection word separators WHERE expression[$calls, $selectBoundary] separators RBRACKET
          | LPAREN expression[true, $selectBoundary] RPAREN memberSuffix[$calls, $selectBoundary]*
          | listValue[$selectBoundary] memberSuffix[$calls, $selectBoundary]*
          | (STRING | NUMBER | TRUE | FALSE | NULL | NEW_CYCLE)
          | REF word
          | THIS memberSuffix[$calls, $selectBoundary]*
          | expressionName (NOT_SEEN_RECENTLY prefix[$calls, $selectBoundary]
                           | WAS_SEEN_AT_LEAST_ONCE
                           | memberSuffix[$calls, $selectBoundary]+
                           | {$calls && ArgumentStart($selectBoundary)}? argument[$selectBoundary] arguments[$selectBoundary])?)
    ;
memberSuffix[bool calls, bool selectBoundary] : DOT word ({$calls && ArgumentStart($selectBoundary)}? argument[$selectBoundary] arguments[$selectBoundary])? ;
arguments[bool selectBoundary] : ({ArgumentStart($selectBoundary)}? argument[$selectBoundary])* ;
argument[bool selectBoundary]
    : {NamedArgumentStart()}? word COLON expression[false, $selectBoundary]
    | {!NamedArgumentStart()}? prefix[false, $selectBoundary]
    ;
listValue[bool selectBoundary]
    : LBRACKET separators (FROM collection word separators WHERE expression[true, true] separators SELECT expression[true, true] separators
                         | (expression[true, $selectBoundary] separators (COMMA separators (expression[true, $selectBoundary] separators)? )*)?)
      RBRACKET
    ;
collection : simpleAtom (DOT word)* ;

word : ID | WORLD | STATE | DEF | RET | COMBINE | WITH | USE | HERE | FOR | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | ADD | VAR | NEW_CYCLE | NEXT | PHRASE | EXP | POSSIBLE_WHEN | IMPORTANT | ONCE | FOREVER | WHEN | END | IF | ELIF | ELSE | THEN | IN | NAR | NAR_ROOM | NAR_IMG | SIZE | SHOW_IN_TEXT | CALL | MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | MARK_HAPPENED_ONCE | MARK_HAPPENED | FINISH_GAME | DO_NOT_ADVANCE_TIME | NAMED_CUTSCENE | TEXT_INPUT | AND | OR | NOT | EXISTS | FROM | WHERE | SELECT | TRUE | FALSE | NULL | REF | THIS | NOT_SEEN_RECENTLY | WAS_SEEN_AT_LEAST_ONCE ;
expressionName : ID | WORLD | STATE | DEF | RET | COMBINE | WITH | USE | HERE | FOR | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | ADD | VAR | NEXT | PHRASE | EXP | POSSIBLE_WHEN | IMPORTANT | ONCE | FOREVER | WHEN | END | ELIF | ELSE | THEN | IN | NAR | NAR_ROOM | NAR_IMG | SIZE | SHOW_IN_TEXT | CALL | MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | MARK_HAPPENED_ONCE | MARK_HAPPENED | FINISH_GAME | DO_NOT_ADVANCE_TIME | NAMED_CUTSCENE | TEXT_INPUT | AND | OR | FROM | WHERE | SELECT | NOT_SEEN_RECENTLY | WAS_SEEN_AT_LEAST_ONCE ;

// Token names are also the contract for the compatibility adapter.
WORLD : 'world' ;
STATE : 'state' ;
DEF : 'def' ;
RET : 'ret' ;
COMBINE : 'combine' ;
WITH : 'with' ;
USE : 'use' ;
HERE : 'here' ;
FOR : 'for' ;
PICKUP : 'pickup' ;
TALK_HERE : 'talk-here' ;
CANCEL_TEXT_INPUT : 'cancel-text-input' ;
SUBMIT_TEXT_INPUT : 'submit-text-input' ;
ROOM_CHANGED : 'room-changed' ;
BEFORE_ROOM_CHANGE : 'before-room-change' ;
AFTER_ACTION_EXECUTED : 'after-action-executed' ;
BEFORE_ACTION_EXECUTED : 'before-action-executed' ;
START_GAME : 'start-game' ;
ADD : 'add' ;
VAR : 'var' ;
NEW_CYCLE : 'new-cycle' ;
NEXT : 'next' ;
PHRASE : 'phrase' ;
EXP : 'exp' ;
POSSIBLE_WHEN : 'possible-when' ;
IMPORTANT : 'important' ;
ONCE : 'once' ;
FOREVER : 'forever' ;
WHEN : 'when' ;
END : 'end' ;
IF : 'if' ;
ELIF : 'elif' ;
ELSE : 'else' ;
THEN : 'then' ;
IN : 'in' ;
NAR : 'nar' ;
NAR_ROOM : 'nar-room' ;
NAR_IMG : 'nar-img' ;
SIZE : 'size' ;
SHOW_IN_TEXT : 'show-in-text' ;
CALL : 'call' ;
MAKES_NO_SENSE : 'makes-no-sense' ;
PREVENT_ROOM_CHANGE : 'prevent-room-change' ;
MARK_HAPPENED_ONCE : 'mark-happened-once' ;
MARK_HAPPENED : 'mark-happened' ;
FINISH_GAME : 'finish-game' ;
DO_NOT_ADVANCE_TIME : 'do-not-advance-time' ;
NAMED_CUTSCENE : 'named-cutscene' ;
TEXT_INPUT : 'text-input' ;
AND : 'and' ;
OR : 'or' ;
NOT : 'not' ;
EXISTS : 'exists' ;
FROM : 'from' ;
WHERE : 'where' ;
SELECT : 'select' ;
TRUE : 'true' ;
FALSE : 'false' ;
NULL : 'null' ;
REF : 'ref' ;
THIS : 'this' ;
NOT_SEEN_RECENTLY : 'not-seen-recently' ;
WAS_SEEN_AT_LEAST_ONCE : 'was-seen-at-least-once' ;
NL : '\n' ;
SEMI : ';' ;
COLON : ':' ;
COMMA : ',' ;
LPAREN : '(' ;
RPAREN : ')' ;
LBRACKET : '[' ;
RBRACKET : ']' ;
DOT : '.' ;
ASSIGN : '=' ;
PLUS_ASSIGN : '+=' ;
MINUS_ASSIGN : '-=' ;
INC : '++' ;
EQ : '==' ;
NE : '!=' ;
GE : '>=' ;
LE : '<=' ;
GT : '>' ;
LT : '<' ;
PLUS : '+' ;
MINUS : '-' ;
STAR : '*' ;
SLASH : '/' ;
PERCENT : '%' ;
QUESTION : '?' ;
STRING : '"' ('\\' . | ~["\\])* '"' ;
NUMBER : [\p{Nd}] [\p{Nd}.]* ;
ID : [\p{L}_] [\p{L}\p{Nd}_-]* ;
WS : [ \t\r]+ -> skip ;
LINE_COMMENT : ('#' | '//') ~[\n]* -> skip ;
BLOCK_COMMENT : '/*' .*? '*/' -> skip ;
OTHER : . ;

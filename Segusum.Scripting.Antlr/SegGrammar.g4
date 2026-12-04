grammar SegGrammar;

// Experimental 7c: deterministic framing before ANTLR. The adapter emits
// a single NL per logical statement boundary, merges continued expressions,
// and collapses narrative payloads to RAW_TEXT. Original UTF-16 offsets stay
// attached to the tokens. No changes to production lexer/parser or author files.
@parser::members {
    private bool NamedArgumentStart() {
        int type = TokenStream.LA(1);
        return (type == ID || (type >= WORLD && type <= WAS_SEEN_AT_LEAST_ONCE))
            && TokenStream.LA(2) == COLON
            && TokenStream.LA(3) != NL && TokenStream.LA(3) != TokenConstants.EOF;
    }
    private bool NotSelectBoundary(bool selectBoundary) {
        return !selectBoundary || TokenStream.LA(1) != SELECT;
    }
}

// One owner per line boundary. A body's FIRST set cannot include its END,
// ELIF or ELSE. The grammar contains no competing nullable separator rules.
document : NL? WORLD word NL declaration* EOF ;
declaration
    : STATE word COLON word ASSIGN expression[true, false] NL
    | functionDeclaration
    | handlerDeclaration
    | eventDeclaration
    | VAR word ASSIGN NEW_CYCLE NL
    | topLevelAdd
    | NEXT expression[true, false] NL
    ;
functionDeclaration : DEF word (parameter COMMA?)* (RET typeName)? COLON NL body END NL ;
parameter : parameterName COLON typeName ;
typeName : word (LT typeName (COMMA typeName)* GT)? (LBRACKET RBRACKET)* QUESTION? ;
handlerDeclaration : handlerHeader COLON NL handlerItem* END NL ;
handlerHeader
    : COMBINE word WITH word
    | USE word (FOR word | HERE)
    | (PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED) word
    ;
handlerItem
    : PHRASE expression[true, false] NL
    | EXP expression[true, false] NL
    | POSSIBLE_WHEN expression[true, false] NL
    | WHEN genericTail NL
    | commonStatement
    | nestedAddChain
    ;
eventDeclaration : (BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME) COLON NL body END NL ;
cycleHeader : ADD word word IMPORTANT? (ONCE | FOREVER)? NL ;
topLevelAdd : cycleHeader topLevelCycleItem* END NL ;
topLevelCycleItem
    : WHEN expression[true, false] NL
    | clauseGenericStatement
    | commonStatement
    | nestedAddChain
    ;
// The entire implicit sibling chain owns exactly one final END.
// Explicitly ended sibling adds are separate chains.
nestedAddChain : nestedAddElement+ END NL ;
nestedAddElement : cycleHeader nestedCycleItem* ;
nestedCycleItem
    : WHEN expression[true, false] NL
    | clauseGenericStatement
    | commonStatement
    ;
body : statement* ;
statement : commonStatement | nestedAddChain | clauseGenericStatement | WHEN genericTail NL ;
clauseGenericStatement : (PHRASE | EXP | POSSIBLE_WHEN) genericTail NL ;
commonStatement
    : ifStatement
    | RET expression[true, false]? NL
    | VAR word (COLON typeName)? ASSIGN expression[true, false] NL
    | FOR word IN expression[true, false] COLON NL body END NL
    | NEXT expression[true, false] NL
    | (MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | FINISH_GAME | DO_NOT_ADVANCE_TIME) NL
    | (MARK_HAPPENED_ONCE | MARK_HAPPENED | TEXT_INPUT) expression[true, false] NL
    | namedCutscene
    | (NAR | NAR_ROOM) COLON? RAW_TEXT NL
    | NAR_IMG simpleAtom (SIZE word | SHOW_IN_TEXT)* COLON RAW_TEXT NL
    | statementName genericTail NL
    ;
ifStatement : IF expression[true, false] COLON NL body (ELIF expression[true, false] COLON NL body)* (ELSE COLON NL body)? END NL ;
namedCutscene : NAMED_CUTSCENE word simpleAtom (listValue[false] | simpleAtom)* COLON NL body END NL ;
genericTail
    : COLON RAW_TEXT (INSTA COLON expression[true, false])?
    | INC
    | (ASSIGN | PLUS_ASSIGN | MINUS_ASSIGN) expression[true, false]
    | DOT word (ASSIGN expression[true, false] | arguments[false])
    | arguments[false]
    ;
simpleAtom : STRING | NUMBER | word ;

// No optional newlines in expressions: the framing pass resolves line
// continuations and whitespace inside list/parenthesis delimiters.
expression[bool calls, bool selectBoundary] : orExpr[$calls, $selectBoundary] ;
orExpr[bool calls, bool selectBoundary] : andExpr[$calls, $selectBoundary] (OR andExpr[$calls, $selectBoundary])* ;
andExpr[bool calls, bool selectBoundary] : notExpr[$calls, $selectBoundary] (AND notExpr[$calls, $selectBoundary])* ;
notExpr[bool calls, bool selectBoundary] : comparison[$calls, $selectBoundary] (NOT comparison[$calls, $selectBoundary])* ;
comparison[bool calls, bool selectBoundary] : additive[$calls, $selectBoundary] ((EQ | NE | GT | GE | LT | LE) additive[$calls, $selectBoundary])* ;
additive[bool calls, bool selectBoundary] : multiplicative[$calls, $selectBoundary] ((PLUS | MINUS) multiplicative[$calls, $selectBoundary])* ;
multiplicative[bool calls, bool selectBoundary] : prefix[$calls, $selectBoundary] ((STAR | SLASH | PERCENT) prefix[$calls, $selectBoundary])* ;
prefix[bool calls, bool selectBoundary]
    : NOT comparison[$calls, $selectBoundary]
    | IF expression[$calls, $selectBoundary] THEN expression[$calls, $selectBoundary] ELSE expression[$calls, $selectBoundary]
    | EXISTS LBRACKET FROM collection word WHERE expression[$calls, $selectBoundary] RBRACKET
    | LPAREN expression[true, $selectBoundary] RPAREN memberSuffix[$calls, $selectBoundary]*
    | listValue[$selectBoundary] memberSuffix[$calls, $selectBoundary]*
    | (STRING | NUMBER | TRUE | FALSE | NULL | NEW_CYCLE)
    | REF word
    | THIS memberSuffix[$calls, $selectBoundary]*
    | expressionName (NOT_SEEN_RECENTLY prefix[$calls, $selectBoundary]
                     | WAS_SEEN_AT_LEAST_ONCE
                     | memberSuffix[$calls, $selectBoundary]+
                     | {$calls}? nonemptyArguments[$selectBoundary])?
    ;
memberSuffix[bool calls, bool selectBoundary] : DOT word ({$calls}? nonemptyArguments[$selectBoundary])? ;
arguments[bool selectBoundary] : nonemptyArguments[$selectBoundary]? ;
nonemptyArguments[bool selectBoundary] : argument[$selectBoundary]+ ;
// Positional arguments cannot start with a block/boolean separator. NOT
// remains a valid prefix argument, as in the old parser. SELECT is a
// boundary only within list comprehensions.
argument[bool selectBoundary]
    : {NotSelectBoundary($selectBoundary) && NamedArgumentStart()}? argumentName COLON expression[false, $selectBoundary]
    | {NotSelectBoundary($selectBoundary) && !NamedArgumentStart()}? argumentAtom[$selectBoundary]
    ;
argumentAtom[bool selectBoundary]
    : NOT comparison[false, $selectBoundary]
    | EXISTS LBRACKET FROM collection word WHERE expression[false, $selectBoundary] RBRACKET
    | LPAREN expression[true, $selectBoundary] RPAREN memberSuffix[false, $selectBoundary]*
    | listValue[$selectBoundary] memberSuffix[false, $selectBoundary]*
    | (STRING | NUMBER | TRUE | FALSE | NULL | NEW_CYCLE)
    | REF word
    | THIS memberSuffix[false, $selectBoundary]*
    | expressionName (NOT_SEEN_RECENTLY prefix[false, $selectBoundary] | WAS_SEEN_AT_LEAST_ONCE | memberSuffix[false, $selectBoundary]+)?
    ;
listValue[bool selectBoundary]
    : LBRACKET (FROM collection word WHERE expression[true, true] SELECT expression[true, true]
               | (expression[true, $selectBoundary] (COMMA expression[true, $selectBoundary])* COMMA?)?) RBRACKET
    ;
collection : simpleAtom (DOT word)* ;

word : ID | WORLD | STATE | DEF | RET | COMBINE | WITH | USE | HERE | FOR | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | ADD | VAR | NEW_CYCLE | NEXT | PHRASE | EXP | POSSIBLE_WHEN | IMPORTANT | ONCE | FOREVER | WHEN | END | IF | ELIF | ELSE | THEN | IN | NAR | NAR_ROOM | NAR_IMG | SIZE | SHOW_IN_TEXT | CALL | MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | MARK_HAPPENED_ONCE | MARK_HAPPENED | FINISH_GAME | DO_NOT_ADVANCE_TIME | NAMED_CUTSCENE | TEXT_INPUT | AND | OR | NOT | EXISTS | FROM | WHERE | SELECT | TRUE | FALSE | NULL | REF | THIS | NOT_SEEN_RECENTLY | WAS_SEEN_AT_LEAST_ONCE ;
parameterName : ID | WORLD | STATE | DEF | COMBINE | WITH | USE | HERE | FOR | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | ADD | VAR | NEW_CYCLE | NEXT | PHRASE | EXP | POSSIBLE_WHEN | IMPORTANT | ONCE | FOREVER | WHEN | END | IF | ELIF | ELSE | THEN | IN | NAR | NAR_ROOM | NAR_IMG | SIZE | SHOW_IN_TEXT | CALL | MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | MARK_HAPPENED_ONCE | MARK_HAPPENED | FINISH_GAME | DO_NOT_ADVANCE_TIME | NAMED_CUTSCENE | TEXT_INPUT | AND | OR | NOT | EXISTS | FROM | WHERE | SELECT | TRUE | FALSE | NULL | REF | THIS | NOT_SEEN_RECENTLY | WAS_SEEN_AT_LEAST_ONCE ;
statementName : ID | WORLD | STATE | DEF | COMBINE | WITH | USE | HERE | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | NEW_CYCLE | IMPORTANT | ONCE | FOREVER | THEN | IN | SIZE | SHOW_IN_TEXT | AND | OR | NOT | EXISTS | FROM | WHERE | SELECT | TRUE | FALSE | NULL | REF | THIS | NOT_SEEN_RECENTLY | WAS_SEEN_AT_LEAST_ONCE ;
expressionName : ID | WORLD | STATE | DEF | RET | COMBINE | USE | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | ADD | VAR | NEXT | PHRASE | EXP | POSSIBLE_WHEN | IMPORTANT | ONCE | FOREVER | IN | NAR | NAR_ROOM | NAR_IMG | SIZE | SHOW_IN_TEXT | CALL | MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | MARK_HAPPENED_ONCE | MARK_HAPPENED | FINISH_GAME | DO_NOT_ADVANCE_TIME | NAMED_CUTSCENE | TEXT_INPUT | FROM | WHERE | SELECT ;
argumentName : ID | WORLD | STATE | DEF | RET | COMBINE | USE | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | ADD | VAR | NEW_CYCLE | NEXT | PHRASE | EXP | POSSIBLE_WHEN | IMPORTANT | ONCE | FOREVER | IN | NAR | NAR_ROOM | NAR_IMG | SIZE | SHOW_IN_TEXT | CALL | MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | MARK_HAPPENED_ONCE | MARK_HAPPENED | FINISH_GAME | DO_NOT_ADVANCE_TIME | NAMED_CUTSCENE | TEXT_INPUT | NOT | EXISTS | FROM | WHERE | SELECT | TRUE | FALSE | NULL | REF | THIS | NOT_SEEN_RECENTLY | WAS_SEEN_AT_LEAST_ONCE ;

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
// Synthetic token emitted only by the compatibility adapter.
RAW_TEXT : '\u0001' ;
INSTA : '\u0002' ;
OTHER : . ;

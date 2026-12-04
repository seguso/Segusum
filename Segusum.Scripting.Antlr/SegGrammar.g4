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
}

// One owner per line boundary. A body's FIRST set cannot include its END,
// ELIF or ELSE. The grammar contains no competing nullable separator rules.
document : NL? WORLD word NL declaration* EOF ;
declaration
    : STATE word COLON word ASSIGN expression[true] NL
    | functionDeclaration
    | handlerDeclaration
    | eventDeclaration
    | VAR word ASSIGN NEW_CYCLE NL
    | topLevelAdd
    | NEXT expression[true] NL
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
    : PHRASE expression[true] NL
    | EXP expression[true] NL
    | POSSIBLE_WHEN expression[true] NL
    | WHEN genericTail NL
    | commonStatement
    | nestedAddChain
    ;
eventDeclaration : (BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME) COLON NL body END NL ;
cycleHeader : ADD word word IMPORTANT? (ONCE | FOREVER)? NL ;
topLevelAdd : cycleHeader topLevelCycleItem* END NL ;
topLevelCycleItem
    : WHEN expression[true] NL
    | clauseGenericStatement
    | commonStatement
    | nestedAddChain
    ;
// The entire implicit sibling chain owns exactly one final END.
// Explicitly ended sibling adds are separate chains.
nestedAddChain : nestedAddElement+ END NL ;
nestedAddElement : cycleHeader nestedCycleItem* ;
nestedCycleItem
    : WHEN expression[true] NL
    | clauseGenericStatement
    | commonStatement
    ;
body : statement* ;
statement : commonStatement | nestedAddChain | clauseGenericStatement | WHEN genericTail NL ;
clauseGenericStatement : (PHRASE | EXP | POSSIBLE_WHEN) genericTail NL ;
commonStatement
    : ifStatement
    | RET expression[true]? NL
    | VAR word (COLON typeName)? ASSIGN expression[true] NL
    | FOR word IN expression[true] COLON NL body END NL
    | NEXT expression[true] NL
    | (MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | FINISH_GAME | DO_NOT_ADVANCE_TIME) NL
    | (MARK_HAPPENED_ONCE | MARK_HAPPENED | TEXT_INPUT) expression[true] NL
    | namedCutscene
    | (NAR | NAR_ROOM) COLON? RAW_TEXT NL
    | NAR_IMG simpleAtom (SIZE word | SHOW_IN_TEXT)* COLON RAW_TEXT NL
    | statementName genericTail NL
    ;
ifStatement : IF expression[true] COLON NL body (ELIF expression[true] COLON NL body)* (ELSE COLON NL body)? END NL ;
namedCutscene : NAMED_CUTSCENE word simpleAtom (listValue | simpleAtom)* COLON NL body END NL ;
genericTail
    : COLON RAW_TEXT (INSTA COLON expression[true])?
    | INC
    | (ASSIGN | PLUS_ASSIGN | MINUS_ASSIGN) expression[true]
    | DOT word (ASSIGN expression[true] | arguments)
    | arguments
    ;
simpleAtom : STRING | NUMBER | word ;

// No optional newlines in expressions: the framing pass resolves line
// continuations and whitespace inside list/parenthesis delimiters.
expression[bool calls] : orExpr[$calls] ;
orExpr[bool calls] : andExpr[$calls] (OR andExpr[$calls])* ;
andExpr[bool calls] : notExpr[$calls] (AND notExpr[$calls])* ;
notExpr[bool calls] : comparison[$calls] (NOT comparison[$calls])* ;
comparison[bool calls] : additive[$calls] ((EQ | NE | GT | GE | LT | LE) additive[$calls])* ;
additive[bool calls] : multiplicative[$calls] ((PLUS | MINUS) multiplicative[$calls])* ;
multiplicative[bool calls] : prefix[$calls] ((STAR | SLASH | PERCENT) prefix[$calls])* ;
prefix[bool calls]
    : NOT comparison[$calls]
    | IF expression[$calls] THEN expression[$calls] ELSE expression[$calls]
    | EXISTS LBRACKET FROM collection word WHERE expression[$calls] RBRACKET
    | LPAREN expression[true] RPAREN memberSuffix[$calls]*
    | listValue memberSuffix[$calls]*
    | (STRING | NUMBER | TRUE | FALSE | NULL | NEW_CYCLE)
    | REF word
    | THIS memberSuffix[$calls]*
    | expressionName (NOT_SEEN_RECENTLY prefix[$calls]
                     | WAS_SEEN_AT_LEAST_ONCE
                     | memberSuffix[$calls]+
                     | {$calls}? nonemptyArguments)?
    ;
memberSuffix[bool calls] : DOT word ({$calls}? nonemptyArguments)? ;
arguments : nonemptyArguments? ;
nonemptyArguments : argument+ ;
// Positional arguments cannot start with a block/boolean separator. NOT
// remains a valid prefix argument. A list comprehension has an explicit
// parenthesized WHERE predicate; SELECT no longer needs a propagated flag.
argument
    : {NamedArgumentStart()}? argumentName COLON expression[false]
    | {!NamedArgumentStart()}? argumentAtom
    ;
argumentAtom
    : NOT comparison[false]
    | EXISTS LBRACKET FROM collection word WHERE expression[false] RBRACKET
    | LPAREN expression[true] RPAREN memberSuffix[false]*
    | listValue memberSuffix[false]*
    | (STRING | NUMBER | TRUE | FALSE | NULL | NEW_CYCLE)
    | REF word
    | THIS memberSuffix[false]*
    | expressionName (NOT_SEEN_RECENTLY prefix[false] | WAS_SEEN_AT_LEAST_ONCE | memberSuffix[false]+)?
    ;
listValue
    : LBRACKET (FROM collection word WHERE LPAREN expression[true] RPAREN SELECT expression[true]
               | {TokenStream.LA(1) != FROM}? (expression[true] (COMMA expression[true])* COMMA?)?) RBRACKET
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

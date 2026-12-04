grammar ExplicitCalls;

// Experimental 8f: explicitly delimited calls; independent syntax probe.
// Deterministic framing before ANTLR. The adapter emits
// a single NL per logical statement boundary, merges continued expressions,
// and collapses narrative payloads to RAW_TEXT. Original UTF-16 offsets stay
// attached to the tokens. No changes to production lexer/parser or author files.
// One owner per line boundary. A body's FIRST set cannot include its END,
// ELIF or ELSE. The grammar contains no competing nullable separator rules.
document : NL? WORLD word NL declaration* EOF ;
declaration
    : STATE word COLON word ASSIGN rootExpression NL
    | functionDeclaration
    | handlerDeclaration
    | eventDeclaration
    | VAR word ASSIGN NEW_CYCLE NL
    | topLevelAdd
    | NEXT argumentValue NL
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
    : PHRASE argumentValue NL
    | EXP argumentValue NL
    | POSSIBLE_WHEN argumentValue NL
    | WHEN argumentValue NL
    | commonStatement
    | nestedAddChain
    ;
eventDeclaration : (BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME) COLON NL body END NL ;
cycleHeader : ADD word word IMPORTANT? (ONCE | FOREVER)? NL ;
topLevelAdd : cycleHeader topLevelCycleItem* END NL ;
topLevelCycleItem
    : WHEN argumentValue NL
    | clauseGenericStatement
    | commonStatement
    | nestedAddChain
    ;
// The entire implicit sibling chain owns exactly one final END.
// Explicitly ended sibling adds are separate chains.
nestedAddChain : nestedAddElement+ END NL ;
nestedAddElement : cycleHeader nestedCycleItem* ;
nestedCycleItem
    : WHEN argumentValue NL
    | clauseGenericStatement
    | commonStatement
    ;
body : statement* ;
statement : commonStatement | nestedAddChain | clauseGenericStatement | WHEN argumentValue NL ;
clauseGenericStatement : (PHRASE | EXP | POSSIBLE_WHEN) argumentValue NL ;
commonStatement
    : ifStatement
    | RET argumentValue? NL
    | VAR word (COLON typeName)? ASSIGN rootExpression NL
    | FOR word IN argumentValue COLON NL body END NL
    | NEXT argumentValue NL
    | (MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | FINISH_GAME | DO_NOT_ADVANCE_TIME) NL
    | (MARK_HAPPENED_ONCE | MARK_HAPPENED | TEXT_INPUT) argumentValue NL
    | namedCutscene
    | (NAR | NAR_ROOM) COLON? RAW_TEXT NL
    | NAR_IMG simpleAtom (SIZE word | SHOW_IN_TEXT)* COLON RAW_TEXT NL
    | memberAssignment NL
    | invocation NL
    | rootInvocation NL
    | statementName genericTail NL
    ;
ifStatement : IF argumentValue COLON NL body (ELIF argumentValue COLON NL body)* (ELSE COLON NL body)? END NL ;
namedCutscene : NAMED_CUTSCENE word argumentValue+ COLON NL body END NL ;
genericTail
    : COLON RAW_TEXT (INSTA COLON argumentValue)?
    | INC
    | (ASSIGN | PLUS_ASSIGN | MINUS_ASSIGN) rootExpression
    ;
// A member assignment has an explicit receiver, including a call result.
memberAssignment : memberAssignmentTarget ASSIGN rootExpression ;
memberAssignmentTarget : (statementName | THIS | invocation | groupedExpression | listValue) memberSuffix+ ;
simpleAtom : STRING | NUMBER | word ;

// No optional newlines in expressions: the framing pass resolves line
// continuations and whitespace inside list/parenthesis delimiters.
// Only an assignment RHS (or the explicit WHERE delimiter) opens a
// root expression context. Keywords and calls consume arguments instead.
// Ordinary arithmetic/logical precedence is retained within an expression.
rootExpression : valueInvocation | expression ;
valueInvocation : callTarget bareArguments ;
// Bare names/members are values; a parenthesized lone name/member is a
// zero-argument invocation.
expression : orExpr ;
orExpr : andExpr (OR andExpr)* ;
andExpr : notExpr (AND notExpr)* ;
notExpr : comparison (NOT comparison)* ;
comparison : additive ((EQ | NE | GT | GE | LT | LE) additive)* ;
additive : multiplicative ((PLUS | MINUS) multiplicative)* ;
multiplicative : prefix ((STAR | SLASH | PERCENT) prefix)* ;
prefix
    : NOT comparison
    | IF argumentValue THEN argumentValue ELSE argumentValue
    | EXISTS LBRACKET FROM collection word WHERE argumentValue RBRACKET
    | expressionName NOT_SEEN_RECENTLY prefix
    | expressionName WAS_SEEN_AT_LEAST_ONCE
    | atom
    ;
atom
    : (invocation | groupedExpression | listValue | THIS | expressionName) memberSuffix*
    | STRING | NUMBER | TRUE | FALSE | NULL | NEW_CYCLE
    | REF word
    ;
groupedExpression : LPAREN expression RPAREN ;
invocation : LPAREN callTarget callArgument* RPAREN ;
// A standalone statement has a known end (NL). No surrounding parentheses
// are necessary. Empty () denotes zero arguments, never a positional value.
rootInvocation : rootCallTarget bareArguments ;
bareArguments : LPAREN RPAREN | callArgument+ ;
rootCallTarget : statementName memberSuffix* | THIS memberSuffix+ | (invocation | groupedExpression | listValue) memberSuffix+ ;
callTarget
    : expressionName memberSuffix*
    | THIS memberSuffix+
    | (invocation | groupedExpression | listValue) memberSuffix+
    ;
memberSuffix : DOT word ;
// Named arguments take an atom or an explicitly grouped expression.
callArgument : argumentName ASSIGN argumentValue | argumentValue ;
argumentValue : atom ;
listValue
    : LBRACKET (FROM collection word WHERE LPAREN rootExpression RPAREN SELECT argumentValue
               | {TokenStream.LA(1) != FROM}? (expression (COMMA expression)* COMMA?)?) RBRACKET
    ;
collection : argumentValue ;

word : ID | WORLD | STATE | DEF | RET | COMBINE | WITH | USE | HERE | FOR | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | ADD | VAR | NEW_CYCLE | NEXT | PHRASE | EXP | POSSIBLE_WHEN | IMPORTANT | ONCE | FOREVER | WHEN | END | IF | ELIF | ELSE | THEN | IN | NAR | NAR_ROOM | NAR_IMG | SIZE | SHOW_IN_TEXT | CALL | MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | MARK_HAPPENED_ONCE | MARK_HAPPENED | FINISH_GAME | DO_NOT_ADVANCE_TIME | NAMED_CUTSCENE | TEXT_INPUT | AND | OR | NOT | EXISTS | FROM | WHERE | SELECT | TRUE | FALSE | NULL | REF | THIS | NOT_SEEN_RECENTLY | WAS_SEEN_AT_LEAST_ONCE ;
parameterName : ID | WORLD | STATE | DEF | COMBINE | WITH | USE | HERE | FOR | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | ADD | VAR | NEW_CYCLE | NEXT | PHRASE | EXP | POSSIBLE_WHEN | IMPORTANT | ONCE | FOREVER | WHEN | END | IF | ELIF | ELSE | THEN | IN | NAR | NAR_ROOM | NAR_IMG | SIZE | SHOW_IN_TEXT | CALL | MAKES_NO_SENSE | PREVENT_ROOM_CHANGE | MARK_HAPPENED_ONCE | MARK_HAPPENED | FINISH_GAME | DO_NOT_ADVANCE_TIME | NAMED_CUTSCENE | TEXT_INPUT | AND | OR | NOT | EXISTS | FROM | WHERE | SELECT | TRUE | FALSE | NULL | REF | THIS | NOT_SEEN_RECENTLY | WAS_SEEN_AT_LEAST_ONCE ;
statementName : ID | WORLD | STATE | DEF | COMBINE | WITH | USE | HERE | PICKUP | TALK_HERE | CANCEL_TEXT_INPUT | SUBMIT_TEXT_INPUT | ROOM_CHANGED | BEFORE_ROOM_CHANGE | AFTER_ACTION_EXECUTED | BEFORE_ACTION_EXECUTED | START_GAME | NEW_CYCLE | IMPORTANT | ONCE | FOREVER | IN | SIZE | SHOW_IN_TEXT | FROM | WHERE | SELECT ;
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

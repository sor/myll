parser grammar MyllParser;

options { tokenVocab = MyllLexer; }

comment		:	COMMENT;

prog		:	module?
				dialectDecl?
				imports*
			//	rule?
			//	defines?
				decl*
				EOF;

module		:	MODULE id SEMI;

dialectDecl	:	DIALECT id SEMI;

imports		:	IMPORT importName (COMMA importName)* COMMA? SEMI;
importName	:	namedImport
			|	systemImport
			|	localImport;
namedImport	: id;
systemImport:	LT (~GT)+ GT;
localImport	:	STRING_LIT;

//rule		:	RULE typespecNested SEMI;
// which DEFINEs can be passed directly from the compiler, all others will be discarded
//defines	:	DEFINE idExprs SEMI;
//				define RULE=myll::magic, DEBUG=1, ASSERTS=1, FINAL=0;


attribBlk	:	LBRACK	attrib (COMMA attrib)* COMMA? RBRACK;
attrib		:	attribId
				(	'=' idOrLit
				|	'(' idOrLit (COMMA idOrLit)* COMMA? ')'
			//	|	'(' idOrLitx+=~')' (COMMA idOrLitx+=~')')* COMMA? ')'
				)?;
attribId	:	id | CONST | MUTABLE | FALL | DEFAULT | DELETE;


// DECLs

decl		:	defDecl		| attribBlk ( defDecl		| LCURLY decl*			RCURLY | COLON );
attrUsing	:	defUsing	| attribBlk ( defUsing		| LCURLY attrUsing*		RCURLY | COLON );
attrAlias	:	defAlias	| attribBlk ( defAlias		| LCURLY attrAlias*		RCURLY | COLON );
attrConvert	:	defConvert	| attribBlk ( defConvert	| LCURLY attrConvert*	RCURLY | COLON );
attrCtor	:	defCtor		| attribBlk ( defCtor		| LCURLY attrCtor*		RCURLY | COLON );
attrOp		:	defOp		| attribBlk ( defOp			| LCURLY attrOp*		RCURLY | COLON );
attrFunc	:	defFunc		| attribBlk ( defFunc		| LCURLY attrFunc*		RCURLY | COLON );
attrVar		:	defVar		| attribBlk ( defVar		| LCURLY attrVar*		RCURLY | COLON );

defDecl		:	declNamespace
			|	declUsing
			|	declAlias
			|	declAspect	// TODO
			|	declConcept	// TODO
			|	declEnum
			|	declStruct
			|	declConvert
			|	declCtor
			|	declDtor
			|	declOp
			|	declFunc
			|	declVar
			;

attrNamespace:	attribBlk ( defNamespace
							| LCURLY	attrNamespace*	RCURLY
							| COLON );
declNamespace:	NAMESPACE	( defNamespace
							| LCURLY	attrNamespace*	RCURLY );
declUsing	:	USING		( defUsing		| LCURLY attrUsing*		RCURLY	);
declAlias	:	ALIAS		( defAlias		| LCURLY attrAlias*		RCURLY	);
declAspect	:	ASPECT		( defAspect										);
declConcept	:	CONCEPT		( defConcept									);
declEnum	:	ENUM		( defEnum										);
declStruct	:	kindOfStruct( defStruct											);
declConvert	:	CONVERT		( defConvert	| LCURLY attrConvert*	RCURLY	);
declCtor	:	CTOR		( defCtor		| LCURLY attrCtor*		RCURLY	);
declDtor	:	DTOR		( defDtor										);
declOp		:	OPERATOR	( defOp			| LCURLY attrOp*		RCURLY	);
declFunc	:	kindOfFunc	( defFunc		| LCURLY attrFunc*		RCURLY	);
declVar		:	kindOfVar	( defVar		| LCURLY attrVar*		RCURLY	);

/* next rework?
declVar		:	kindOfVar				( defAttrVar	);
defAttrVar	:	defVar					| LCURLY attrVar*	RCURLY;
attrVar		:	attribBlk? defAttrVar	| attribBlk  COLON;
*/

defNamespace:	id (SCOPE id)*
				(	SEMI
				|	COLON
				|	LCURLY	decl*		RCURLY);

defUsing	:	typespecsNested SEMI;
defAlias	:	id	(tplParams	|	tplSpec)?	ASSIGN	typespec	SEMI;	// TODO: needs COMMA multiple support

defAspect	:	id	tplParams?;		// TODO
defConcept	:	id	tplParams?		// TODO
				(COLON	typespecsNested)?
					LCURLY	decl*		RCURLY;
defEnum		:	id
				(COLON		bases=typespecBasic)?	// TODO: enum inheritance
				(
					LCURLY	idExprs?		RCURLY
				| 	SEMI
				);
baseSpec	:	attribBlk?	typespecNested ;
baseSpecs	:	baseSpec (COMMA baseSpec)* COMMA? ;

defStruct	:	typeId		(tplParams	|	tplSpec)?
				(COLON		bases=baseSpecs)?
				(REQUIRES 	reqs=typespecsNested)?	// TODO: should this rather be "expr" instead of typespecsNested?
				(
					LCURLY	decl*		RCURLY	SEMI?
				|	SEMI
				);

// convert is implicit by default?
// ctor    is explicit by default?
defConvert	:	(	tplParams?	RARROW		to=typespec	// convert -> TYPE	- convert to TYPE	- operator TYPE
				|	tplParams?	LARROW		from=typespec	id?			// convert <- TYPE	- convert from TYPE	- ctor( TYPE )
				)
				funcBody;
defCtor		:	(	kindOfPassing	(LT	tplType=typespec	GT)?	id?	initList?
				|	CONVERT			tplParams?	LARROW?	typespec	id?	// ctor convert <- T / ctor convert T
				|	(tplParams	|	tplSpec)?	funcTypeDef?	initList?
				)
				// (REQUIRES	typespecsNested)?  ?
				funcBody;
defDtor		:	(LPAREN RPAREN)?
				funcBody;
defOp		:	(	kindOfPassing	(LT	tplType=typespec	GT)?	ASSIGN		id?		// operator copy = other; / operator move = other;
				|	CONVERT			tplParams?	RARROW		typespec					// no param == no id
				|	opSymbol		defCoreFunc											// operator +, operator [], operator ++, ...
				)
				(REQUIRES	typespecsNested)?
				funcBody;
opSymbol	:	PLUS | MINUS | STAR | SLASH | MOD | HAT | AMP | PIPE | TILDE | EM		// arithmetic / bitwise
			|	EQ | NEQ | LT | GT | LTEQ | GTEQ | COMPARE							// comparison
			|	DBL_AMP | DBL_PIPE												// logical
			|	DBL_PLUS | DBL_MINUS											// increment / decrement
			|	LSHIFT | GT GT												// shift (right shift is two GT tokens by design)
			|	STAR STAR														// power (not generatable yet)
			|	QM_COLON														// null-coalescing (not generatable yet)
			|	LBRACK RBRACK | LPAREN RPAREN | RARROW								// subscript, call, arrow
			|	ASSIGN | AS_POW | AS_MUL | AS_SLASH | AS_MOD | AS_ADD | AS_SUB		// assignment / compound assignment
			|	AS_LSH | AS_RSH | AS_AND | AS_OR | AS_XOR | AS_QM					// compound assignment continued
			;
defFunc		:	id			defCoreFunc
				(REQUIRES	typespecsNested)?
				funcBody;
defCoreFunc	:	(tplParams	|	tplSpec)?	funcTypeDef?
				(RARROW		typespec)?;
				//(REQUIRES	typespecsNested)?;

defVar		:	typedIdAcors;
			//	typespec 	idAccessors	SEMI

// STMTs

stmt		:	attribBlk? ( defStmt	| LCURLY stmt*	RCURLY );

defStmt		:	declUsing
			|	declAlias
			|	declVar
			|	stmtIf
			|	stmtSwitch
			|	stmtLoop
			|	stmtFor
			|	stmtRangeFor
			|	stmtWhile
			|	stmtDoWhile
			|	stmtTimes
			|	stmtTryCatch
			| stmtReturn
			| stmtFlowIf
			| stmtThrow
			|	stmtBreak
			|	stmtContinue
			|	stmtAssign
			|	stmtAggregate
			|	stmtDefer
			|	stmtExpr
			|	stmtEmpty
			;

stmtIf		:	IF				condThen
				(ELSE IF		condThen)*	// helps with formatting properly and de-nesting the AST
				(ELSE			stmt)?;
stmtSwitch	:	SWITCH	LPAREN	cond=expr	RPAREN
				LCURLY	caseBlock+	defaultBlock?	RCURLY;

stmtLoop	:	LOOP			body=stmt;
stmtFor		:	FOR		LPAREN	init=stmt	// TODO: add syntax for( a : b )
							cond=expr?	SEMI
							iter=expr?	RPAREN	body=stmt	// assignment???
				(ELSE		els=stmt)?;
stmtRangeFor:	FOR		LPAREN	varKind=kindOfVar?	varType=typespec	varName=id	COLON	range=expr	RPAREN	body=stmt
				(ELSE		els=stmt)?;
stmtWhile	:	WHILE	LPAREN	cond=expr	RPAREN	body=stmt
				(ELSE		els=stmt)?;
stmtDoWhile	:	DO				body=stmt
				WHILE	LPAREN	cond=expr	RPAREN;
stmtTimes	:	DO? 			count=expr	TIMES
				(name=id ((PLUS|MINUS) INTEGER_LIT)? )? body=stmt;

stmtTryCatch:	TRY                     	stmt	catchClause+;
catchClause	:	CATCH	LPAREN	param?	RPAREN	stmt;

stmtReturn	: RETURN		expr?							SEMI;
stmtFlowIf	: DO RETURN	expr?	IF LPAREN expr RPAREN	SEMI
			| DO BREAK	INTEGER_LIT?	IF LPAREN expr RPAREN	SEMI
			| DO CONTINUE	INTEGER_LIT?	IF LPAREN expr RPAREN	SEMI
			| DO THROW	expr?	IF LPAREN expr RPAREN	SEMI;
stmtThrow	:	THROW		expr							SEMI;
stmtBreak	:	BREAK		INTEGER_LIT?					SEMI;
stmtContinue:	CONTINUE	INTEGER_LIT?					SEMI;
stmtContinue2:	CONTINUE	(CASE expr|DEFAULT|ELSE)		SEMI;
// or goto like in C#?

stmtAssign	:	expr	(assignOP		expr)+	SEMI;
stmtAggregate:	expr	aggrAssignOP	expr	SEMI;

stmtDefer	:	DEFER	stmt;
stmtExpr	:	expr	SEMI;
stmtEmpty	:	SEMI;


// EXPRs

// ...


kindOfStruct:	v=(	STRUCT	|	CLASS	|	UNION	);
kindOfFunc	:	v=(	FUNC	|	PROC	|	METHOD	);
kindOfVar	:	v=(	VAR		|	FIELD	|	CONST	|	LET	);

kindOfPassing:	v=(	COPY	|	MOVE	|	FORWARD	|	INITLIST	);


// The great reordering Part 2, everything below still TODO


// handled by ToPreOp because of collisions
preOP		:	v=(	'++' | '--' | '+' | '-' | '!' | '~' | '*' | '&' );

// all operators below are handled by ToOp
postOP		:	v=(	'++' | '--' );

powOP		:		'*''*';
multOP		:	v=(	'*' | '/' | '%' | '&' | '·' | '×' | '÷' );
addOP		:	v=(	'+' | '-' | '^' | '|' ); // split xor and or?
shiftOP		:		'<<' | '>''>';

cmpOp       :   	'<=>';
relOP		:	v=(	'<=' | '>=' | '<' | '>' );
equalOP		:	v=(	'==' | '!=' );

andOP		:		'&&';
orOP		:		'||';

nulCoalOP	:		'?:';

memAccOP	:	v=(	'.'  | '?.'  | '->'  );
memAccPtrOP	:	v=(	'.*' | '?.*' | '->*' );
//memAccOP	:	v=(	'.'  | '..'  | '?.'  | '?..'  | '->'  );
//memAccPtrOP	:	v=(	'.*' | '..*' | '?.*' | '?..*' | '->*' );

assignOP	:		'=';
aggrAssignOP:	v=(	'**=' | '*=' | '/=' | '%=' | '&=' |	'·=' |	'×=' |	'÷=' |
					'+='  | '-=' | '|=' | '^=' | '<<=' | '>>=' | '?=' );

lit			:	CLASS_LIT | HEX_LIT | OCT_LIT | BIN_LIT | INTEGER_LIT | FLOAT_LIT | STRING_LIT | CHAR_LIT | BOOL_LIT | NUL;
wildId		:	AUTOINDEX | USCORE;
// `string` is a type keyword: it can appear where a type identifier is expected,
// but it is not a general-purpose identifier.
id			:	ID;
typeId		:	ID | STRING;
idOrLit		:	id | lit | CLASS;

// +++ handled
specialType	:	v=( AUTO | VOID | BOOL );
charType	:	v=( CHAR | CODEPOINT );
floatingType:	v=( FLOAT | F128 | F64 | F32 | F16 ); // 80 and 96 bit?
binaryType	:	v=( BYTE | BINT | B64 | B32 | B16 | B8 );
signedIntType:	v=( INT  | ISIZE | I64 | I32 | I16 | I8 );
unsignIntType: 	v=( UINT | USIZE | U64 | U32 | U16 | U8 );

qual		:	v=( CONST | MUTABLE | VOLATILE | STABLE );

typePtr		:	qual*
				(	ptr=( DBL_AMP | AMP | STAR | PTR_TO_ARY )
				|	ary=( AT_LBRACK | LBRACK ) expr? RBRACK )
				suffix=( EM | PLUS | QM )?;

idTplArgs	:	id	tplArgs?;
typeIdTplArgs	:	typeId	tplArgs?;

typespec	:	qual*
				(	typespecBasic	typePtr*
				|	initlistType	typePtr*
				|	FUNC			typePtr*	typespecFunc
				|	typespecNested	typePtr*);

typespecBasic	:	specialType
				|	charType
				|	floatingType
				|	binaryType
				|	signedIntType
				|	unsignIntType;

initlistType	:	INITLIST (LT typespec GT)?;

typespecFunc	:	funcTypeDef? (RARROW typespec)?;

// TODO different order than ScopedExpr
typespecNested	:			typeIdTplArgs
					(SCOPE	typeIdTplArgs)*
					(SCOPE	v=CTOR)?;
typespecsNested	:	typespecNested (COMMA typespecNested)* COMMA?;

// --- handled

arg			:	(id COLON)? expr;
args		:	arg (COMMA arg)* COMMA?;
funcCall	:	ary=( QM_LPAREN | LPAREN )	args?	RPAREN;
indexCall	:	ary=( QM_LBRACK | LBRACK )	args	RBRACK;

param		:	VAR?	typespec	id?;
funcTypeDef	:	LPAREN	(param (COMMA param)* COMMA?)?	RPAREN;

// can't contain expr, will fck up through idTplArgs with multiple templates (e.g. op | from enums)
tplArg		:	typespec	|	expr;	// typespec first: bare ids stay type args; literals and folded arithmetic parse as expr
tplArgs		:	LT	tplArg	(COMMA tplArg)*	COMMA?	GT;
tplParam	:	id TRP_POINT?				# TypeTplParam
			|	typespec	id				# NonTypeTplParam
			;
tplParams	:	LT	tplParam	(COMMA tplParam)*	COMMA?	GT;
// specialization bindings: named, in primary declaration order ( pi<T=int> ).
// The "name everything" form also lists unbound parameters bare ( q<T, U=int> );
// an all-bare list parses as tplParams, the primary declaration.
tplSpec	:	LT	tplSpecEntry	(COMMA tplSpecEntry)*	COMMA?	GT;
tplSpecEntry	:	tplBind
			|	id				// unbound placeholder
			;
// Unmarked bindings on a declaration declare a primary with defaults; the
// non-type spelling ( int N=5 ) carries the declared type.
tplBind	:	id	ASSIGN	(typespec	|	expr)	# TypeTplBind
		|	typespec	id	ASSIGN	expr		# NonTypeTplBind;
//tplParams2	:	LT	cs[id]							GT;
//cs[object id] returns [object[] ret]:	ret+=id (COMMA ret+=id)* COMMA?;


threeWay	:	(relOP | equalOP)	COLON	expr;

capture		:	LBRACK	args?	RBRACK;

// Tier 3
//cast:	nothing		= static_cast
//		?			= dynamic_cast
//		-			= const_cast
//		-const		= const_cast removing outer const
//		-volatile	= const_cast removing outer volatile
//		+const		= static_cast adding const
//		+volatile	= static_cast adding volatile
//		!			= std::bit_cast
//		!!			= reinterpret_cast

// TODO REMOVE THEM ALL, IN CODE TOO
//					xxx
//preOpExpr	:	preOP;
//castExpr	:	(MOVE|LPAREN (QM|EM)? typespec RPAREN);
//sizeofExpr	:	SIZEOF;
//deleteExpr	:	DELETE	(ary='['']')?;

// The order here is significant, it determines the operator precedence
expr		:	(idTplArgs	SCOPE)+	idTplArgs	# ScopedExpr
			|	expr
					(	postOP
					|	funcCall
					|	indexCall
					|	memAccOP	idTplArgs )	# PostExpr
			| // can not even be associative without a contained expr
				NEW	typespec?	funcCall?		# NewExpr
			| // inherently <assoc=right>, so no need to tell ANTLR
				(	LPAREN
					(	COPY // cast that forces a copy?
					|	MOVE
					|	FORWARD
					|	(PLUS|MINUS) cv=(CONST|VOLATILE)
					|	(QM|MINUS|EM|EM EM)? typespec
					) RPAREN
				|	SIZEOF
				|	DELETE	( ary='['']' )?
				|	preOP
				)						expr	# PreExpr
			| // sizeof over a type: placed after the expression form, so
			// sizeof(x) stays an expression sizeof, and only non-expression
			// spellings (builtins, ...) reach it.
				SIZEOF	LPAREN	typespec	RPAREN	# SizeofTypeExpr
			|	expr	memAccPtrOP		expr	# MemPtrExpr // this visitor is unused
			| <assoc=right>
				expr	powOP			expr	# PowExpr
			|	expr	multOP			expr	# MultExpr
			|	expr	addOP			expr	# AddExpr
			|	expr	shiftOP			expr	# ShiftExpr
			|	expr	cmpOp			expr	# ComparisonExpr
			|	expr	relOP			expr	# RelationExpr
			|	expr	equalOP			expr	# EqualityExpr
			|	expr	andOP			expr	# AndExpr
			|	expr	orOP			expr	# OrExpr
			|	expr	TRP_POINT		expr	# RangeExpr
			|	expr	nulCoalOP		expr	# NullCoalesceExpr
			// TODO: 2-way-cond and throw were in the same level, test if this still works fine
			| <assoc=right>
				expr	QM expr COLON	expr	# ConditionalExpr
			| <assoc=right>
				expr	DBL_QM threeWay+ (COLON expr)?	# ThreeWayConditionalExpr
			| <assoc=right>
				THROW	expr					# ThrowExpr		// Good or not?
			|	kindOfFunc capture? tplParams? funcTypeDef?
				(RARROW typespec)?	funcBody	# LambdaExpr	// TODO
		|	LPAREN	expr	RPAREN			# ParenExpr
		|	LBRACK	args?	RBRACK			# InitListExpr
		|	wildId							# WildIdExpr
		|	lit								# LiteralExpr	// TODO
			|	idTplArgs						# IdTplExpr		// same as rule 1 ?
			;

idAccessor	:	id	(tplParams	|	tplSpec)?	(LCURLY	accessorDef+	RCURLY)?	(funcCall | ASSIGN	expr)?;
idExpr		:	id									(ASSIGN expr)?;
idAccessors	:	idAccessor	(COMMA idAccessor)*	COMMA?;
idExprs		:	idExpr		(COMMA idExpr)*		COMMA?;
typedIdAcors:	typespec 	idAccessors	SEMI;

caseBlock	:	CASE expr (COMMA expr)* COMMA?
				(	COLON		stmt* (FALL SEMI)?
				|	LCURLY		stmt* (FALL SEMI)? RCURLY
				|	PHATRARROW	stmt); // expr?
defaultBlock:	(ELSE|DEFAULT)
				(	COLON		stmt*
				|	LCURLY		stmt* RCURLY
				|	PHATRARROW	stmt); // expr?

initList	:	COLON
				(	id		funcCall (COMMA id funcCall)*	COMMA?
				|	CTOR	funcCall						COMMA?
				);

// is just SEMI as well in stmt->defStmt
funcBody	:	PHATRARROW expr SEMI
			|	stmt;
accessorDef	:	attribBlk?	qual* v=( GET | REFGET | SET ) funcBody;

// remove this?
condThen	:	LPAREN	expr	RPAREN	stmt
		//	|			expr			stmt // bench if this would hurt
		//	|			expr	COLON	stmt // try if this may work
			;

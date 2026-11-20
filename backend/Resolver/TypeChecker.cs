using System;
using System.Collections.Generic;
using System.Linq;
using Myll.Core;
using Myll.Transform;

namespace Myll.Resolver
{
	/// <summary>
	/// Validates type-correctness after name and overload resolution. Emits diagnostics for
	/// mismatched assignments, initializers, returns, and function arguments.
	/// </summary>
	public sealed class TypeChecker
	{
		private readonly ResolutionResult result;
		private readonly TypeResolver typeResolver;
		private readonly List<Diagnostic> diagnostics;

		private Dialect currentDialect = Dialect.Default;

		public TypeChecker( ResolutionResult result, List<Diagnostic> diagnostics )
		{
			this.result        = result;
			this.typeResolver  = new TypeResolver( result, diagnostics );
			this.diagnostics   = diagnostics;
		}

		public void Validate( IReadOnlyList<CompiledModuleResult> modules )
		{
			foreach( (GlobalNamespace module, ModuleContext context) in modules ) {
				if( context.IsPrototypeFile )
					continue;
				currentDialect       = context.Dialect;
				typeResolver.Dialect = context.Dialect;
				ValidateCalls( context );
				ValidateShadowing( context );
				ValidateDecl( module );
				new LambdaReturnInferencer( this ).WalkModule( module );
			}
		}

		/// <summary>
		/// Runs the ordinary return-type inference over lambda bodies, which the
		/// declaration walk cannot reach because lambdas live in expressions. Also
		/// validates that method lambdas only appear where `this` exists.
		/// </summary>
		private sealed class LambdaReturnInferencer : DeclWalker
		{
			private readonly TypeChecker checker;

			public LambdaReturnInferencer( TypeChecker checker ) => this.checker = checker;

			protected override void TransformExpr( Expr expr )
			{
				if( expr is Lambda lambda ) {
					checker.InferReturnType( lambda.func );
					if( lambda.func.kind == Func.Kind.Method && !InMemberContext ) {
						checker.diagnostics.Add( new Diagnostic(
							lambda.srcPos,
							DiagnosticKind.Error,
							"Method lambdas are only allowed inside non-static member functions; use a func or proc lambda instead" ) );
					}
				}
				base.TransformExpr( expr );
			}
		}

		private void ValidateCalls( ModuleContext context )
		{
			foreach( UnresolvedCall call in context.UnresolvedCalls ) {
				Decl? calleeDecl = ResolveCalleeDecl( call.Callee );
				if( calleeDecl == null )
					continue;

				List<Param> paras = calleeDecl switch {
					Func func      => func.paras,
					Structor stc   => stc.paras,
					_              => new List<Param>(),
				};

				if( paras.Count != call.Call.args.Count )
					continue; // arity mismatch is already reported by overload resolution

				for( int i = 0; i < paras.Count; i++ ) {
					ValidateExpression( call.Call.args[i].expr );

					Typespec? argType = typeResolver.Resolve( call.Call.args[i].expr );
					if( argType == null )
						continue; // cannot determine argument type yet

				if( !ConversionRules.IsImplicitlyConvertible( argType, paras[i].type, result, allowArrayDecay: true ) ) {
					ReportTypeConversionError(
						call.Call.args[i].expr.srcPos,
						argType,
						paras[i].type,
						String.Format(
							"Cannot convert argument type '{0}' to parameter type '{1}'",
							FormatType( argType ),
							FormatType( paras[i].type ) ) );
					continue;
				}

				call.Call.args[i].expr = BindToBitType( call.Call.args[i].expr, paras[i].type );
				}
			}
		}

		private Decl? ResolveCalleeDecl( Expr callee )
		{
			return callee switch {
				IdExpr     id     when result.TryGetResolved( id, out Decl? d )     => d,
				ScopedExpr scoped when result.TryGetResolved( scoped, out Decl? d ) => d,
				BinOp      binOp  when binOp.right is IdExpr m
				             && result.TryGetResolvedMember( m, out Decl? d )       => d,
				_                                                                   => null,
			};
		}

		private void ValidateConvertAttributes( Decl decl )
		{
			bool hasImplicit = decl.HasAttrib( "implicit" );
			bool hasExplicit = decl.HasAttrib( "explicit" );
			if( !hasImplicit && !hasExplicit ) {
				AddError( decl, "convert declaration must be [implicit] or [explicit]" );
			}
			if( hasImplicit && hasExplicit ) {
				AddError( decl, "convert declaration cannot be both [implicit] and [explicit]" );
			}
		}

		// Class-only attributes on free functions are plausible typos; the
		// generated C++ would fail to compile without a hint why.
		private void ValidateClassOnlyAttributes( Func func )
		{
			if( func.IsInStruct )
				return;

			if( func.kind == Func.Kind.Convert )
				return;

			if( func.IsVirtual )
				AddError( func, "[virtual] is only valid on class members" );
			if( func.IsAbstract )
				AddError( func, "[abstract] is only valid on class members" );
			if( func.IsOverride )
				AddError( func, "[override] is only valid on class members" );
		}

		private void ValidateDecl( Decl decl )
		{
			switch( decl ) {
			case Func func:
				ValidatePackShape( func.TplParams, func.paras, func );
				if( func.kind == Func.Kind.Convert )
					ValidateConvertAttributes( func );
				ValidateClassOnlyAttributes( func );
				if( IsAutoKind( func.retType ) )
					InferReturnType( func );
				if( func.body != null ) {
					ValidateStmt( func.body, func );
					CheckReturnExists( func );
				}
				break;

			case Structor stc:
				ValidatePackShape( stc.TplParams, stc.paras, stc );
				if( stc.isConversionCtor )
					ValidateConvertAttributes( stc );
				if( ( stc.IsDefault || stc.IsDisabled ) && stc.body != null )
					// The generator skips bodies of defaulted/deleted ctors, so a body
					// would be silently dropped (mirrors the AddFunc special-function check).
					AddError( stc, "Defaulted or deleted constructors must be declared with ';', not a body." );
				if( stc.body != null )
					ValidateStmt( stc.body, null );
				break;

			case Hierarchical h:
				if( h is Structural structural )
					ValidateClassPackShape( structural );
				ValidateUniqueVarNames( h );
				foreach( Decl child in h.children )
					ValidateDecl( child );
				break;

			case VarDecl vd:
				ValidateVarAttributes( vd );
				ValidateDefaultSizedField( vd );
				if( vd.init != null ) {
					if( IsAutoKind( vd.type ) ) {
						if( vd.init is InitListExpr il && il.args.Count == 0 ) {
							AddError( il, "Cannot infer element type of an empty initializer list for `auto`" );
						}
						else if( vd.init is Lambda ) {
							AddError( vd, "Auto variables with a lambda initializer are not supported at module scope" );
						}
						else {
							vd.type = InferAutoType( typeResolver.Resolve( vd.init ) ) ?? vd.type;
						}
					}
					else if( IsUnspecifiedInitList( vd.type ) ) {
						InferInitListElementFromInit( vd.type, vd.init );
					}

					CheckAssignment( vd.type, vd.init, vd.init.srcPos );
					vd.init = BindToBitType( vd.init, vd.type );
				}
				break;
			}
		}

		// A pack template parameter must be the last template parameter, and a
		// parameter expanding a pack must be the last parameter; the arity and
		// deduction machinery treats the pack as "everything after the fixed
		// prefix".
		private void ValidatePackShape( List<TplParam> tplParams, List<Param> paras, Decl decl )
		{
			if( tplParams.Count > 0
			 && tplParams.Any( p => p.isPack )
			 && !tplParams.Last().isPack )
				AddError( decl, "A pack template parameter must be the last template parameter: '" + tplParams.First( p => p.isPack ).name + "'" );

			HashSet<string> packNames = new( tplParams.Where( p => p.isPack ).Select( p => p.name ),
				StringComparer.Ordinal );
			for( int i = 0; i < paras.Count - 1; i++ ) {
				if( paras[i].type is TypespecNested n
				 && n.idTpls.Count == 1
				 && ( n.idTpls[0].tplArgs == null || n.idTpls[0].tplArgs.Count == 0 )
				 && packNames.Contains( n.idTpls[0].id ) )
					AddError( decl, "The pack parameter '" + n.idTpls[0].id + "' must be the last parameter" );
			}
		}

		// Class/struct/union template packs are not modeled yet: a pack-typed
		// member is a pattern expansion.
		private void ValidateClassPackShape( Structural structural )
		{
			if( structural.TplParams.Count > 0
			 && structural.TplParams.Any( p => p.isPack ) )
				AddError( structural, "Pack template parameters on class/struct/union templates are not supported yet" );
		}

		/// <summary>
		/// Rejects pack-typed expressions outside the two legal positions: as
		/// a direct call argument (the argument expands), and as the operand of
		/// a `(forward)` cast (the cast forwards the pack). Anything else would
		/// be a pattern expansion Myll does not model.
		/// </summary>
		private void CheckPackUsage( Expr? expr )
		{
			switch( expr ) {
				case null:
					return;

// A call: its arguments are the expansion positions. A whole
					// argument may be pack-typed; sub-expressions inside a
					// non-pack argument recurse.
					case FuncCallExpr call:
					CheckPackUsage( call.expr );
					foreach( Arg arg in call.funcCall.args ) {
						if( !IsPackType( arg.expr?.Type ) )
							CheckPackUsage( arg.expr );
					}
					return;

				// (forward) over a pack forwards the whole pack.
				case CastExpr { op: Operand.ForwardCast } fwd:
					if( !IsPackType( fwd.expr?.Type ) )
						CheckPackUsage( fwd.expr );
					return;

				case CastExpr cast:
					CheckPackUsage( cast.expr );
					return;

				default:
					if( IsPackType( expr.Type ) ) {
						AddError( expr, "A pack parameter can only be passed as a whole call argument or through a (forward) cast" );
						return;
					}

					expr.VisitSubExprs( CheckPackUsage );
					return;
			}
		}

		private static bool IsPackType( Typespec? type )
			=> type is TypespecNested { resolvedDecl: TplParamDecl { isPack: true } };

		private void ValidateStmt( Stmt stmt, Func? currentFunction )
		{
			switch( stmt ) {
				case MultiStmt multi:
					foreach( Stmt s in multi.stmts )
						ValidateStmt( s, currentFunction );
					break;

				case VarStmt vs:
					if( vs.init != null ) {
						CheckPackUsage( vs.init );
						bool isLambdaInit = vs.init is Lambda;
						if( IsAutoKind( vs.type ) ) {
							if( isLambdaInit ) {
								// keep `auto`; C++ deduces the closure type
							}
							else if( vs.init is InitListExpr il && il.args.Count == 0 ) {
								AddError( il, "Cannot infer element type of an empty initializer list for `auto`" );
							}
							else {
								vs.type = InferAutoType( typeResolver.Resolve( vs.init ) ) ?? vs.type;
								if( vs.decl != null )
									vs.decl.type = vs.type;
							}
						}
						else if( IsUnspecifiedInitList( vs.type ) ) {
							InferInitListElementFromInit( vs.type, vs.init );
							if( vs.decl != null )
								InferInitListElementFromInit( vs.decl.type, vs.init );
						}

						if( !isLambdaInit ) {
							CheckAssignment( vs.type, vs.init, vs.init.srcPos );
							vs.init = BindToBitType( vs.init, vs.type );
						}
					}
					break;

				case ReturnStmt ret:
					ValidateReturn( ret, currentFunction );
					CheckPackUsage( ret.expr );
					break;

				case MultiAssign multiAssign:
					ValidateMultiAssign( multiAssign );
					break;

				case AggrAssign aggrAssign:
					CheckAssignment( aggrAssign.leftExpr, aggrAssign.rightExpr, aggrAssign.rightExpr.srcPos );
					CheckPackUsage( aggrAssign.rightExpr );
					aggrAssign.rightExpr = BindToBitType( aggrAssign.rightExpr, typeResolver.Resolve( aggrAssign.leftExpr ) );
					break;

				case ExprStmt exprStmt:
					ValidateExpression( exprStmt.expr );
					CheckPackUsage( exprStmt.expr );
					break;

				case IfStmt ifStmt:
					foreach( IfStmt.CondThen ifThen in ifStmt.ifThens ) {
						ValidateCondition( ifThen.cond, ifThen.cond.srcPos, "if" );
						ValidateStmt( ifThen.then, currentFunction );
					}
					if( ifStmt.els != null )
						ValidateStmt( ifStmt.els, currentFunction );
					break;

				case ForStmt forStmt:
					if( forStmt.init != null )
						ValidateStmt( forStmt.init, currentFunction );
					if( forStmt.cond != null )
						ValidateCondition( forStmt.cond, forStmt.cond.srcPos, "for" );
					if( forStmt.body != null )
						ValidateStmt( forStmt.body, currentFunction );
					if( forStmt.els != null )
						ValidateStmt( forStmt.els, currentFunction );
					break;

				case RangeForStmt rangeForStmt:
					ValidateExpression( rangeForStmt.range );
					if( rangeForStmt.varDecl != null )
						ValidateStmt( rangeForStmt.varDecl, currentFunction );
					if( rangeForStmt.body != null )
						ValidateStmt( rangeForStmt.body, currentFunction );
					if( rangeForStmt.els != null )
						ValidateStmt( rangeForStmt.els, currentFunction );
					break;

				case WhileStmt whileStmt:
					ValidateCondition( whileStmt.cond, whileStmt.cond.srcPos, "while" );
					ValidateStmt( whileStmt.body, currentFunction );
					if( whileStmt.els != null )
						ValidateStmt( whileStmt.els, currentFunction );
					break;

				case DoWhileStmt doWhile:
					ValidateStmt( doWhile.body, currentFunction );
					ValidateCondition( doWhile.cond, doWhile.cond.srcPos, "do-while" );
					break;

				case TimesStmt times:
					ValidateStmt( times.body, currentFunction );
					break;

				case SwitchStmt sw:
					foreach( SwitchStmt.CaseBlock c in sw.cases )
						ValidateStmt( c.then, currentFunction );
					if( sw.els != null )
						ValidateStmt( sw.els, currentFunction );
					break;

				case TryCatchStmt tryCatch:
					// try and catch bodies are currently generic Stmt? Check actual properties if available.
					break;
			}
		}

		private void ValidateReturn( ReturnStmt ret, Func? currentFunction )
		{
			if( currentFunction == null ) {
				if( ret.expr != null ) {
					diagnostics.Add( new Diagnostic(
						ret.expr.srcPos,
						DiagnosticKind.Error,
						"Cannot return a value from a constructor/destructor" ) );
				}

				return;
			}

			Typespec expected = currentFunction.retType;
			bool isVoid = expected is TypespecBasic { kind: TypespecBasic.Kind.Void };

			if( ret.expr == null ) {
				if( !isVoid ) {
					diagnostics.Add( new Diagnostic(
						ret.srcPos,
						DiagnosticKind.Error,
						String.Format( "Function '{0}' must return a value of type '{1}'",
							currentFunction.name, FormatType( expected ) ) ) );
				}

				return;
			}

			if( isVoid ) {
				diagnostics.Add( new Diagnostic(
					ret.expr.srcPos,
					DiagnosticKind.Error,
					String.Format( "Function '{0}' returns void and may not return a value",
						currentFunction.name ) ) );
				return;
			}

			ValidateExpression( ret.expr );

			Typespec? actual = typeResolver.Resolve( ret.expr );
			if( actual == null )
				return;

			if( !ConversionRules.IsImplicitlyConvertible( actual, expected, result ) ) {
				ReportTypeConversionError(
					ret.expr.srcPos,
					actual,
					expected,
					String.Format(
						"Cannot return type '{0}' from function '{1}' expecting '{2}'",
						FormatType( actual ),
						currentFunction.name,
						FormatType( expected ) ) );
			}
			else {
				ret.expr = BindToBitType( ret.expr, expected );
			}
		}

		private void CheckReturnExists( Func func )
		{
			Typespec retType = func.retType;
			if( retType is TypespecBasic { kind: TypespecBasic.Kind.Void }
			 && ( retType.ptrs == null || retType.ptrs.Count == 0 ) )
				return;

			if( IsAutoKind( retType ) )
				return;

			if( func.IsAbstract || func.IsDefault || func.IsDisabled
			 || func.IsForwardDeclaration || func.IsExternal )
				return;

			if( ContainsReturnOrThrow( func.body! ) )
				return;

			diagnostics.Add( new Diagnostic(
				func.srcPos,
				DiagnosticKind.Error,
				String.Format(
					"Function '{0}' declares return type '{1}' but has no return or throw statement",
					func.name,
					FormatType( retType ) ) ) );
		}

		private static bool ContainsReturnOrThrow( Stmt stmt )
		{
			return stmt switch {
				ReturnStmt or ThrowStmt => true,
				MultiStmt ms => ms.stmts.Any( ContainsReturnOrThrow ),
				IfStmt ifs
					=> ifs.ifThens.Any( ct => ContainsReturnOrThrow( ct.then ) )
					|| ( ifs.els != null && ContainsReturnOrThrow( ifs.els ) ),
				SwitchStmt sw
					=> sw.cases.Any( cb => ContainsReturnOrThrow( cb.then ) )
					|| ( sw.els != null && ContainsReturnOrThrow( sw.els ) ),
				ForStmt fs
					=> ( fs.body != null && ContainsReturnOrThrow( fs.body ) )
					|| ( fs.els != null && ContainsReturnOrThrow( fs.els ) ),
				RangeForStmt rfs
					=> ( rfs.body != null && ContainsReturnOrThrow( rfs.body ) )
					|| ( rfs.els != null && ContainsReturnOrThrow( rfs.els ) ),
				WhileStmt ws
					=> ( ws.body != null && ContainsReturnOrThrow( ws.body ) )
					|| ( ws.els != null && ContainsReturnOrThrow( ws.els ) ),
				DoWhileStmt dws => dws.body != null && ContainsReturnOrThrow( dws.body ),
				LoopStmt ls => ls.body != null && ContainsReturnOrThrow( ls.body ),
				TimesStmt ts => ts.body != null && ContainsReturnOrThrow( ts.body ),
				TryCatchStmt tcs
					=> ContainsReturnOrThrow( tcs.tryBody )
					|| tcs.catches.Any( cc => ContainsReturnOrThrow( cc.body ) ),
				_ => false,
			};
		}

		private void InferReturnType( Func func )
		{
			if( func.retType is not TypespecBasic { kind: TypespecBasic.Kind.ExplicitAuto or TypespecBasic.Kind.ImplicitAuto } )
				return;

			// Defaulted/deleted functions (e.g. `[default] operator<=> -> auto`) leave the
			// return type for the C++ compiler to deduce.
			if( func.IsDefault || func.IsDisabled )
				return;

			if( func.body == null ) {
				if( func.IsForwardDeclaration || func.IsExternal ) {
					func.retType = new TypespecBasic {
						kind = TypespecBasic.Kind.Void,
						size = TypespecBasic.SizeInvalid,
					};
					return;
				}

				diagnostics.Add( new Diagnostic(
					func.srcPos,
					DiagnosticKind.Error,
					String.Format(
						"Function '{0}' has no return type and no body to infer it from",
						func.name ) ) );
				return;
			}

			List<ReturnStmt> returns = CollectReturns( func.body );

			if( returns.TrueForAll( r => r.expr == null ) ) {
				if( func.retType is TypespecBasic { kind: TypespecBasic.Kind.ExplicitAuto } ) {
					diagnostics.Add( new Diagnostic(
						func.srcPos,
						DiagnosticKind.Error,
						String.Format(
							"Function '{0}' uses explicit '-> auto' but has no value-returning statement",
							func.name ) ) );
					return;
				}

				func.retType = new TypespecBasic {
					kind = TypespecBasic.Kind.Void,
					size = TypespecBasic.SizeInvalid,
				};
				return;
			}

			Typespec? inferred  = null;
			bool      conflict  = false;
			SrcPos?   conflictPos = null;

			foreach( ReturnStmt ret in returns ) {
				if( ret.expr == null ) {
					conflict = true;
					conflictPos ??= ret.srcPos;
					continue;
				}

				Typespec? t = typeResolver.Resolve( ret.expr );
				if( t == null )
					continue;

				t = InferAutoType( t )!;

				if( inferred == null ) {
					inferred = t.Clone();
					continue;
				}

				Typespec? combined = typeResolver.CommonType( inferred, t );
				if( combined != null ) {
					inferred = combined;
				}
				else {
					conflict = true;
					conflictPos ??= ret.srcPos;
				}
			}

			if( conflict ) {
				diagnostics.Add( new Diagnostic(
					conflictPos ?? func.srcPos,
					DiagnosticKind.Error,
					String.Format(
						"Cannot infer return type for '{0}': return expressions have incompatible types",
						func.name ) ) );
				return;
			}

			if( inferred == null ) {
				diagnostics.Add( new Diagnostic(
					func.srcPos,
					DiagnosticKind.Error,
					String.Format(
						"Cannot infer return type for '{0}'",
						func.name ) ) );
				return;
			}

			func.retType = inferred;
		}

		private static List<ReturnStmt> CollectReturns( Stmt stmt )
		{
			List<ReturnStmt> ret = new();
			CollectReturns( stmt, ret );
			return ret;
		}

		private static void CollectReturns( Stmt stmt, List<ReturnStmt> output )
		{
			switch( stmt ) {
				case ReturnStmt rs:
					output.Add( rs );
					break;

				case MultiStmt ms:
					foreach( Stmt s in ms.stmts )
						CollectReturns( s, output );
					break;

				case IfStmt ifs:
					foreach( IfStmt.CondThen ct in ifs.ifThens )
						CollectReturns( ct.then, output );
					if( ifs.els != null )
						CollectReturns( ifs.els, output );
					break;

				case ForStmt fs:
					if( fs.init != null )
						CollectReturns( fs.init, output );
					if( fs.body != null )
						CollectReturns( fs.body, output );
					if( fs.els != null )
						CollectReturns( fs.els, output );
					break;

				case WhileStmt ws:
					if( ws.body != null )
						CollectReturns( ws.body, output );
					if( ws.els != null )
						CollectReturns( ws.els, output );
					break;

				case DoWhileStmt dws:
					CollectReturns( dws.body, output );
					break;

				case TimesStmt ts:
					CollectReturns( ts.body, output );
					break;

				case SwitchStmt sw:
					foreach( SwitchStmt.CaseBlock c in sw.cases )
						CollectReturns( c.then, output );
					if( sw.els != null )
						CollectReturns( sw.els, output );
					break;

				case TryCatchStmt tcs:
					CollectReturns( tcs.tryBody, output );
					foreach( CatchClause c in tcs.catches )
						CollectReturns( c.body, output );
					break;

				case LoopStmt ls:
					if( ls.body != null )
						CollectReturns( ls.body, output );
					break;
			}
		}

		private void ValidateMultiAssign( MultiAssign multiAssign )
		{
			// a = b = c => check b -> a, c -> b
			for( int i = 0; i + 1 < multiAssign.exprs.Count; i++ ) {
				Expr left  = multiAssign.exprs[i];
				Expr right = multiAssign.exprs[i + 1];
				CheckAssignment( left, right, right.srcPos );
				multiAssign.exprs[i + 1] = BindToBitType( right, typeResolver.Resolve( left ) );
			}
		}

		private void CheckAssignment( Expr left, Expr right, SrcPos srcPos )
		{
			Typespec? leftType  = typeResolver.Resolve( left );
			Typespec? rightType = typeResolver.Resolve( right );

			ValidateExpression( right );

			if( leftType == null || rightType == null )
				return;

			if( !ConversionRules.IsImplicitlyConvertible( rightType, leftType, result ) ) {
				ReportTypeConversionError(
					srcPos,
					rightType,
					leftType,
					String.Format(
						"Cannot convert '{0}' to '{1}'",
						FormatType( rightType ),
						FormatType( leftType ) ) );
			}
		}

		private void CheckAssignment( Typespec leftType, Expr right, SrcPos srcPos )
		{
			ValidateExpression( right );

			if( right is InitListExpr initList ) {
				foreach( Arg arg in initList.args )
					ValidateExpression( arg.expr );
				return;
			}

			Typespec? rightType = typeResolver.Resolve( right );
			if( rightType == null )
				return;

			if( !ConversionRules.IsImplicitlyConvertible( rightType, leftType, result ) ) {
				ReportTypeConversionError(
					srcPos,
					rightType,
					leftType,
					String.Format(
						"Cannot convert '{0}' to '{1}'",
						FormatType( rightType ),
						FormatType( leftType ) ) );
			}
		}

		private void ValidateCondition( Expr cond, SrcPos srcPos, string context )
		{
			CheckBooleanOperand( cond, context );
		}

		private void CheckBooleanOperand( Expr expr, string context )
		{
			switch( expr ) {
				case BinOp binOp when binOp.op is Operand.And or Operand.Or: {
					CheckBooleanOperand( binOp.left, context );
					CheckBooleanOperand( binOp.right, context );
					break;
				}

				case UnOp unOp when unOp.op == Operand.Negation: {
					CheckBooleanOperand( unOp.expr, context );
					break;
				}

			default: {
				Typespec? type = typeResolver.Resolve( expr );
				if( type != null && !IsBoolType( type ) && type is not TypespecNested ) {
					diagnostics.Add( new Diagnostic(
						expr.srcPos,
						DiagnosticKind.Error,
						String.Format(
							"Condition of '{0}' must be bool, found '{1}'",
							context,
							FormatType( type ) ) ) );
				}

				// Conditions are expressions too: run the built-in operator checks
				// (comparisons, arithmetic, bitwise, ...) on them as well.
				ValidateExpression( expr );
				break;
			}
			}
		}

		private static bool IsBoolType( Typespec type )
		{
			if( type is not TypespecBasic basic )
				return false;

			return basic.kind == TypespecBasic.Kind.Bool && ( type.ptrs == null || type.ptrs.Count == 0 );
		}


		private void ValidateExpression( Expr expr )
		{
			// Logical/conditional operands and a subset of built-in scalar operators are
			// checked here. Anything involving classes, references, or user-defined
			// operator overloads is left for C++ to resolve.
			switch( expr ) {
				case TernOp tern: {
					ValidateCondition( tern.left, tern.left.srcPos, "?:" );
					break;
				}

				case BinOp binOp when binOp.op is Operand.And or Operand.Or: {
					CheckBooleanOperand( binOp.left, binOp.op.ToString().ToLowerInvariant() );
					CheckBooleanOperand( binOp.right, binOp.op.ToString().ToLowerInvariant() );
					break;
				}

				case UnOp unOp when unOp.op == Operand.Negation: {
					CheckBooleanOperand( unOp.expr, "!" );
					break;
				}

				case BinOp binOp when OperatorRules.IsBitOperator( binOp.op )
				               && ( IsBitOperand( binOp.left ) || IsBitOperand( binOp.right ) ): {
					ValidateBitOperator( binOp );
					break;
				}

				case BinOp binOp when OperatorRules.IsArithmetic( binOp.op ): {
					ValidateArithmeticOperator( binOp );
					break;
				}

				case BinOp binOp when OperatorRules.IsBitwise( binOp.op ): {
					ValidateBitwiseOperator( binOp );
					break;
				}

				case BinOp binOp when OperatorRules.IsShift( binOp.op ): {
					ValidateShiftOperator( binOp );
					break;
				}

				case BinOp binOp when OperatorRules.IsComparison( binOp.op ): {
					ValidateComparisonOperator( binOp );
					break;
				}

				case UnOp unOp when IsArithmeticUnaryOperator( unOp.op ): {
					ValidateArithmeticUnaryOperator( unOp );
					break;
				}

				case UnOp unOp when unOp.op == Operand.Complement: {
					ValidateComplementOperator( unOp );
					break;
				}

			case FuncCallExpr fc when fc.funcCall.indexer: {
				Typespec? receiverType = typeResolver.Resolve( fc.expr );
				if( receiverType is TypespecBasic
				 && TypeResolver.TryGetArrayElementType( receiverType ) == null )
					AddError( fc, String.Format(
						"Subscript is not allowed on raw pointer type '{0}'; use a pointer-to-array type such as 'T[*]' if indexing is intended.",
						FormatType( receiverType ) ) );
				break;
			}

case NewExpr newExpr: {
			// CTAD for `new Box( 5 )` runs during resolution (the visitor
			// registers the constructor call); nothing to do here.
			if( currentDialect.StrictNew
			 && ( newExpr.type.ptrs == null || newExpr.type.ptrs.Count == 0 ) )
				AddError( newExpr, "StrictNew is enabled: bare `new T` is not allowed; use an explicit pointer type such as `new T*` or `new T*!`." );

			break;
		}


				case CastExpr cast: {
					Typespec? sourceType = typeResolver.Resolve( cast.expr );
				if( sourceType != null
				 && ConversionRules.IsSlicingAttempt( sourceType, cast.type, result ) )
						diagnostics.Add( new Diagnostic(
							cast.srcPos,
							DiagnosticKind.Warning,
							String.Format(
								"Explicit cast from derived type '{0}' to base type '{1}' slices the object.",
								FormatType( sourceType ),
								FormatType( cast.type ) ) ) );

					break;
				}

				case InitListExpr initList: {
					foreach( Arg arg in initList.args ) {
						if( arg.name != null ) {
							diagnostics.Add( new Diagnostic(
								arg.expr.srcPos,
								DiagnosticKind.Error,
								"Named arguments are not allowed in initializer lists" ) );
						}
						ValidateExpression( arg.expr );
					}

					break;
				}
			}
		}

		// The operand types are not always memoized yet when the switch guard runs
		// (e.g. var initializers), so resolve through the type resolver rather than
		// reading expr.Type.
		private bool IsBitOperand( Expr expr )
			=> OperatorRules.IsScalarBitFamily( typeResolver.Resolve( expr ) );

		private static bool IsArithmeticUnaryOperator( Operand op )
			=> op is Operand.PrePlus or Operand.PreMinus
			 || op is Operand.PreIncr or Operand.PreDecr
			 || op is Operand.PostIncr or Operand.PostDecr;

		private void ValidateArithmeticOperator( BinOp binOp )
		{
			Typespec? leftType  = typeResolver.Resolve( binOp.left );
			Typespec? rightType = typeResolver.Resolve( binOp.right );

			if( leftType == null || rightType == null )
				return;

			// References participate as the referenced type for arithmetic purposes.
			Typespec left  = ConversionRules.TryStripReference( leftType, out Typespec? ls ) ? ls! : leftType;
			Typespec right = ConversionRules.TryStripReference( rightType, out Typespec? rs ) ? rs! : rightType;

			// Leave class-typed operands and their operator overloads to C++.
			if( left is TypespecNested || right is TypespecNested )
				return;

			if( binOp.op is Operand.Add or Operand.Subtract
			 && ( OperatorRules.HasPointer( left ) || OperatorRules.HasPointer( right ) ) ) {
				bool leftIsPtrAry  = OperatorRules.IsPointerToArray( left );
				bool rightIsPtrAry = OperatorRules.IsPointerToArray( right );
				bool leftIsInt     = OperatorRules.IsScalarInteger( left );
				bool rightIsInt    = OperatorRules.IsScalarInteger( right );

				bool ptrArithAllowed = currentDialect.AllowPointerToArrayArithmetic
				                    && ( ( leftIsPtrAry && rightIsInt )
				                      || ( binOp.op == Operand.Add && rightIsPtrAry && leftIsInt ) );
				if( ptrArithAllowed )
					return;

				string message = currentDialect.AllowPointerToArrayArithmetic
					? "Pointer arithmetic is only allowed on pointer-to-array types (T[*])."
					: "Pointer arithmetic is disabled.";
				AddError( binOp, message );
				return;
			}

			if( binOp.op == Operand.Modulo ) {
				if( !OperatorRules.IsScalarInteger( leftType ) || !OperatorRules.IsScalarInteger( rightType ) )
					AddError( binOp, String.Format( "Operator '{0}' requires integer operands, found '{1}' and '{2}'", OperatorName( binOp.op ), FormatType( leftType ), FormatType( rightType ) ) );

				return;
			}

			if( !OperatorRules.IsScalarNumber( leftType ) || !OperatorRules.IsScalarNumber( rightType ) )
				AddError( binOp, String.Format( "Operator '{0}' cannot be applied to types '{1}' and '{2}'", OperatorName( binOp.op ), FormatType( leftType ), FormatType( rightType ) ) );
		}

		private void ValidateBitwiseOperator( BinOp binOp )
		{
			Typespec? leftType  = typeResolver.Resolve( binOp.left );
			Typespec? rightType = typeResolver.Resolve( binOp.right );

			if( leftType == null || rightType == null )
				return;

			if( leftType is not TypespecBasic || rightType is not TypespecBasic )
				return;

			if( !OperatorRules.IsScalarInteger( leftType ) || !OperatorRules.IsScalarInteger( rightType ) )
				AddError( binOp, String.Format( "Operator '{0}' requires integer operands, found '{1}' and '{2}'", OperatorName( binOp.op ), FormatType( leftType ), FormatType( rightType ) ) );
		}

		private void ValidateBitOperator( BinOp binOp )
		{
			Typespec? leftType  = typeResolver.Resolve( binOp.left );
			Typespec? rightType = typeResolver.Resolve( binOp.right );

			if( leftType == null || rightType == null )
				return;

			// Bit-family operations are defined only for a single family (Bit or Byte)
			// and untyped integer literals used together with a bit operand.
			bool leftIsFamily  = IsBitFamilyType( leftType ) || IsUntypedBitOperand( leftType, rightType );
			bool rightIsFamily = IsBitFamilyType( rightType ) || IsUntypedBitOperand( rightType, leftType );

			if( !leftIsFamily || !rightIsFamily ) {
				AddError( binOp, String.Format(
					"Bit operator '{0}' requires bit operands, found '{1}' and '{2}'",
					OperatorName( binOp.op ), FormatType( leftType ), FormatType( rightType ) ) );
				return;
			}

			if( !OperatorRules.SameBitFamily( leftType, rightType ) ) {
				AddError( binOp, String.Format(
					"Bit operator '{0}' cannot mix bit and byte operands, found '{1}' and '{2}'",
					OperatorName( binOp.op ), FormatType( leftType ), FormatType( rightType ) ) );
				return;
			}

			if( OperatorRules.IsShift( binOp.op ) )
				return;

			TypespecBasic? leftConcrete  = AsConcreteBitFamilyType( leftType ) ?? AsConcreteBitFamilyType( rightType );
			TypespecBasic? rightConcrete = AsConcreteBitFamilyType( rightType ) ?? AsConcreteBitFamilyType( leftType );

			if( leftConcrete != null && rightConcrete != null && leftConcrete.size != rightConcrete.size )
				AddError( binOp, String.Format(
					"Bit operator '{0}' requires operands of the same bit width, found '{1}' and '{2}'",
					OperatorName( binOp.op ), FormatType( leftType ), FormatType( rightType ) ) );
		}

		private static bool IsBitFamilyType( Typespec? type )
			=> type is TypespecBasic { kind: TypespecBasic.Kind.Bitwise or TypespecBasic.Kind.Byte }
			 && ( type.ptrs == null || type.ptrs.Count == 0 );

		private static bool IsUntypedBitOperand( Typespec? candidate, Typespec? other )
			=> candidate is TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger }
			 && other is TypespecBasic { kind: TypespecBasic.Kind.Bitwise or TypespecBasic.Kind.Byte };

		private static TypespecBasic? AsConcreteBitFamilyType( Typespec? type )
			=> type is TypespecBasic basic
			 && ( basic.kind == TypespecBasic.Kind.Bitwise || basic.kind == TypespecBasic.Kind.Byte )
			 && ( type.ptrs == null || type.ptrs.Count == 0 )
			 ? basic
			 : null;

		private void ValidateShiftOperator( BinOp binOp )
		{
			Typespec? leftType  = typeResolver.Resolve( binOp.left );
			Typespec? rightType = typeResolver.Resolve( binOp.right );

			if( leftType == null || rightType == null )
				return;

			// Class-typed left operands are using << for stream insertion or a user-defined overload.
			if( leftType is not TypespecBasic )
				return;

			if( !OperatorRules.IsScalarInteger( leftType ) )
				AddError( binOp.left, String.Format( "Left operand of '{0}' must be an integer type, found '{1}'", OperatorName( binOp.op ), FormatType( leftType ) ) );

			if( rightType is TypespecBasic && !OperatorRules.IsScalarInteger( rightType ) )
				AddError( binOp.right, String.Format( "Right operand of '{0}' must be an integer type, found '{1}'", OperatorName( binOp.op ), FormatType( rightType ) ) );
		}

		private static bool IsNullLiteralType( Typespec? type )
			=> type is TypespecBasic { kind: TypespecBasic.Kind.ExplicitAuto };

		private static bool IsPlainChar( Typespec? type )
			=> type is TypespecBasic { kind: TypespecBasic.Kind.Char }
			&& ( type.ptrs == null || type.ptrs.Count == 0 );

		private void ValidateComparisonOperator( BinOp binOp )
		{
			Typespec? leftType  = typeResolver.Resolve( binOp.left );
			Typespec? rightType = typeResolver.Resolve( binOp.right );

			if( leftType == null || rightType == null )
				return;

			if( leftType is not TypespecBasic || rightType is not TypespecBasic )
				return;

			// Allow `null` to be compared with raw/smart pointers. The conversion rules
			// already treat `null` (ExplicitAuto) as convertible to any nullable pointer.
			if( binOp.op is Operand.Equal or Operand.NotEqual ) {
				if( IsNullLiteralType( leftType )
				 && ConversionRules.IsImplicitlyConvertible( leftType, rightType ) )
					return;

				if( IsNullLiteralType( rightType )
				 && ConversionRules.IsImplicitlyConvertible( rightType, leftType ) )
					return;
			}

			// Bit-family types only support equality; no ordering.
			if( OperatorRules.IsScalarBitFamily( leftType ) || OperatorRules.IsScalarBitFamily( rightType ) ) {
				if( binOp.op is not (Operand.Equal or Operand.NotEqual) ) {
					AddError( binOp, String.Format(
						"Bit types only support equality comparisons; operator '{0}' is not allowed",
						OperatorName( binOp.op ) ) );
				}
				else {
					Typespec? target = OperatorRules.IsScalarBitFamily( leftType )
						? leftType
						: rightType;
					binOp.left  = BindToBitType( binOp.left, target );
					binOp.right = BindToBitType( binOp.right, target );
				}

				return;
			}

			// Char is not a number in Myll: a plain char is comparable only with other
			// plain chars. Pointer comparisons (e.g. char* vs char*) are unaffected
			// because they carry pointers and are not plain chars.
			bool leftChar  = IsPlainChar( leftType );
			bool rightChar = IsPlainChar( rightType );
			if( leftChar || rightChar ) {
				if( leftChar && rightChar )
					return;

				// The character-literal hint only makes sense against an untyped
				// literal (the `type == 0` pattern); for typed operands the fix is
				// a cast or a proper comparison, not a literal.
				Typespec otherType = leftChar ? rightType : leftType;
				string message     = otherType is TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger or TypespecBasic.Kind.UntypedFloat }
				                   ? "Cannot compare 'char' with '{0}'; char is only comparable with char. Use a character literal such as '\\0' to test for the null character."
				                   : "Cannot compare 'char' with '{0}'; char is only comparable with char.";
				AddError( binOp, String.Format( message, FormatType( otherType ) ) );
				return;
			}

			if( !OperatorRules.IsScalarComparable( leftType ) || !OperatorRules.IsScalarComparable( rightType ) ) {
				AddError( binOp, String.Format( "Operator '{0}' cannot compare types '{1}' and '{2}'", OperatorName( binOp.op ), FormatType( leftType ), FormatType( rightType ) ) );
				return;
			}

			// Mixed signed/unsigned comparisons are allowed by C++ but produce warnings
			// in some configurations; for now we leave them alone.
		}

		private void ValidateArithmeticUnaryOperator( UnOp unOp )
		{
			Typespec? operandType = typeResolver.Resolve( unOp.expr );
			if( operandType == null )
				return;

			// ++/-- on a reference to a scalar (e.g. an int& parameter) operate on the
			// referenced value. Strip the reference for validation only; pointers are
			// left alone because pointer arithmetic is disabled in Myll.
			Typespec checkType = operandType;
			if( checkType.ptrs is { Count: > 0 }
			 && checkType.ptrs[checkType.ptrs.Count - 1].kind
			    is Pointer.Kind.LVRef or Pointer.Kind.RVRef ) {
				List<Pointer> ptrs = checkType.ptrs;
				checkType = checkType.Clone();
				checkType.ptrs = ptrs.Take( ptrs.Count - 1 ).ToList();
			}

			if( checkType is not TypespecBasic )
				return;

			if( OperatorRules.IsPointerToArray( checkType ) ) {
				if( currentDialect.AllowPointerToArrayArithmetic )
					return;

				AddError( unOp, "Pointer arithmetic is disabled." );
				return;
			}

			if( !OperatorRules.IsScalarNumber( checkType ) )
				AddError( unOp, String.Format( "Operator '{0}' cannot be applied to type '{1}'", OperatorName( unOp.op ), FormatType( operandType ) ) );
		}

		private void ValidateComplementOperator( UnOp unOp )
		{
			Typespec? operandType = typeResolver.Resolve( unOp.expr );
			if( operandType == null )
				return;

			if( operandType is not TypespecBasic )
				return;

			if( !OperatorRules.IsScalarInteger( operandType )
			 && !OperatorRules.IsScalarBitFamily( operandType ) )
				AddError( unOp, String.Format( "Operator '~' cannot be applied to type '{0}'", FormatType( operandType ) ) );
		}

		private static string OperatorName( Operand op )
		{
			return op switch {
				Operand.Add             => "+",
				Operand.Subtract        => "-",
				Operand.Multiply        => "*",
				Operand.FractionalDivide          => "\u00f7",
				Operand.Divide => "/",
				Operand.Modulo          => "%",
				Operand.BitAnd          => "&",
				Operand.BitOr           => "|",
				Operand.BitXor          => "^",
				Operand.LeftShift       => "<<",
				Operand.RightShift      => ">>",
				Operand.Equal           => "==",
				Operand.NotEqual        => "!=",
				Operand.LessThan        => "<",
				Operand.LessEqual       => "<=",
				Operand.GreaterThan     => ">",
				Operand.GreaterEqual    => ">=",
				Operand.Comparison      => "<=>",
				Operand.PrePlus         => "+",
				Operand.PreMinus        => "-",
				Operand.PreIncr         => "++",
				Operand.PreDecr         => "--",
				Operand.PostIncr        => "++",
				Operand.PostDecr        => "--",
				_                       => op.ToString(),
			};
		}

		private Typespec? InferAutoType( Typespec? initType )
		{
			if( initType == null )
				return null;

			return initType switch {
				TypespecBasic basic when basic.kind == TypespecBasic.Kind.UntypedInteger
					=> new TypespecBasic { kind = TypespecBasic.Kind.Integer, size = 4 },
			TypespecBasic basic when basic.kind == TypespecBasic.Kind.UntypedFloat
				=> new TypespecBasic { kind = TypespecBasic.Kind.Float, size = currentDialect.DefaultFloatSize() },
				_ => initType,
			};
		}

		private static bool IsAutoKind( Typespec? type )
			=> type is TypespecBasic basic
			&& ( basic.kind == TypespecBasic.Kind.ExplicitAuto
			  || basic.kind == TypespecBasic.Kind.ImplicitAuto );

		private static bool IsUnspecifiedInitList( Typespec? type )
			=> type is TypespecNested nested
			&& nested.isInitList
			&& nested.idTpls.Count >= 2
			&& nested.idTpls[1].tplArgs.Count >= 1
			&& IsAutoKind( nested.idTpls[1].tplArgs[0].typespec );

		private static Typespec? GetInitListElementType( Typespec? type )
			=> type is TypespecNested nested
			&& nested.isInitList
			&& nested.idTpls.Count >= 2
			&& nested.idTpls[1].tplArgs.Count >= 1
				? nested.idTpls[1].tplArgs[0].typespec
				: null;

		private static void SetInitListElementType( Typespec type, Typespec elementType )
		{
			if( type is TypespecNested nested
			 && nested.isInitList
			 && nested.idTpls.Count >= 2
			 && nested.idTpls[1].tplArgs.Count >= 1 )
				nested.idTpls[1].tplArgs[0].typespec = elementType;
		}

		private void InferInitListElementFromInit( Typespec type, Expr init )
		{
			if( init is InitListExpr il && il.args.Count == 0 ) {
				AddError( il, "Cannot infer element type of an empty initializer list" );
				return;
			}

			Typespec? resolved = typeResolver.Resolve( init );
			Typespec? element  = GetInitListElementType( resolved );
			if( element != null )
				SetInitListElementType( type, element );
		}

		private void ValidateVarAttributes( VarDecl vd )
		{
			bool isInsideStruct = vd.IsInStruct;
			bool isStatic       = vd.IsStatic;
			bool isHidden       = vd.IsHidden;
			bool isCompileTime  = vd.IsCompileTime;
			bool isInline       = vd.IsInline;
			bool isExtern       = vd.IsExternal;
			bool isConstType    = (vd.type.qual & Qualifier.Const) != 0;

			if( isInsideStruct ) {
				if( isHidden )                                                AddError( vd, "[hide]/[hidden] is only valid at module/namespace scope." );
				if( isExtern )                                                AddError( vd, "[extern] is only valid at module/namespace scope." );
				if( isInline && !isStatic )                                   AddError( vd, "[inline] on a class field requires [static]." );
				if( isCompileTime && !isStatic )                              AddError( vd, "[ct] on a class field requires [static]." );
				// Member variable templates (primary or specialization) must
				// carry [static]: C++ only allows static member templates.
				if( ( vd.TplParams.Count > 0 || vd.TplSpec.Count > 0 ) && !isStatic )
					AddError( vd, "Member variable templates must be [static]: C++ only allows static member templates." );
			} else {
				if( isStatic )                                                AddError( vd, "[static] is valid only on class fields; use [hide] for module variables." );
				if( isInline && isHidden )                                    AddError( vd, "[inline] and [hide] are mutually exclusive." );
				if( isExtern && isInline )                                    AddError( vd, "[extern] and [inline] are mutually exclusive." );
				if( isExtern && isHidden )                                    AddError( vd, "[extern] and [hide]/[hidden] are mutually exclusive." );
				if( isExtern && isCompileTime )                               AddError( vd, "[extern] cannot be used with [ct]." );
				if( isExtern && isConstType )                                 AddError( vd, "[extern] cannot be used with const." );
				if( isExtern && vd.init != null )                             AddError( vd, "[extern] variables cannot have an initializer." );
			}
		}

		private void ValidateDefaultSizedField( VarDecl vd )
		{
			if( !vd.IsInStruct )
				return;

			if( vd.type is not TypespecBasic basic )
				return;

			DefaultTypeMode mode = basic.kind switch {
				TypespecBasic.Kind.Integer => currentDialect.DefaultInt,
				TypespecBasic.Kind.Unsigned => currentDialect.DefaultUInt,
				TypespecBasic.Kind.Float   => currentDialect.DefaultFloat,
				TypespecBasic.Kind.Bitwise     => currentDialect.DefaultBint,
				_                          => DefaultTypeMode.SizeIndeterminate,
			};

			if( (mode & DefaultTypeMode.ForbiddenInStruct) != 0 ) {
				AddError( vd, String.Format(
					"Default-sized type '{0}' is not allowed as a struct/class field in the active dialect",
					FormatType( basic ) ) );
			}
		}

		private void ValidateUniqueVarNames( Hierarchical h )
		{
			HashSet<string> seen = new();

			foreach( Decl child in h.children ) {
				if( child is not VarDecl vd )
					continue;

				// Specializations share the primary's name and are validated by
				// the SpecTransformer
				if( vd.SpecInfo != null )
					continue;

				if( !seen.Add( vd.name ) )
					AddError( vd, String.Format( "Duplicate variable/field declaration: {0}", vd.name ) );
			}
		}

		/// <summary>
		/// Wraps untyped integer literals in a static_cast when they are used where a
		/// bit-family type (<c>bint</c>, <c>b8</c> ... or <c>byte</c>) is expected.
		/// This is required because C++ <c>std::byte</c> and small fixed-width integers
		/// do not accept integer literals directly.
		/// </summary>
		private Expr BindToBitType( Expr expr, Typespec? targetType )
		{
			if( targetType == null )
				return expr;

			if( targetType is not TypespecBasic targetBasic )
				return expr;

			if( targetBasic.kind is not (TypespecBasic.Kind.Bitwise or TypespecBasic.Kind.Byte) )
				return expr;

			if( targetType.ptrs is { Count: > 0 } )
				return expr;

			Typespec? sourceType = typeResolver.Resolve( expr );

			if( sourceType is TypespecBasic { kind: TypespecBasic.Kind.Bitwise or TypespecBasic.Kind.Byte } )
				return expr;

			if( sourceType is not TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger } )
				return expr;

			Typespec castType = new TypespecBasic {
				kind           = targetBasic.kind,
				size           = targetBasic.size,
				isDefaultSized = targetBasic.isDefaultSized,
				qual           = targetBasic.qual,
			};

			return new CastExpr {
				op     = Operand.StaticCast,
				type   = castType,
				expr   = expr,
				Type   = castType,
				srcPos = expr.srcPos,
			};
		}

		private void ReportTypeConversionError(
			SrcPos     srcPos,
			Typespec   sourceType,
			Typespec   targetType,
			string     genericMessage )
		{
			if( ConversionRules.IsSlicingAttempt( sourceType, targetType, result ) ) {
				diagnostics.Add( new Diagnostic(
					srcPos,
					DiagnosticKind.Error,
					String.Format(
						"Slicing is not allowed in Myll; use a pointer or reference to '{0}' instead of a value",
						FormatType( targetType ) ) ) );
			}
			else {
				diagnostics.Add( new Diagnostic( srcPos, DiagnosticKind.Error, genericMessage ) );
			}
		}

		private void AddError( Decl decl, string message )
			=> AddError( decl.srcPos, message );

		private void AddError( Expr expr, string message )
			=> AddError( expr.srcPos, message );

		private void AddError( SrcPos srcPos, string message )
		{
			diagnostics.Add( new Diagnostic( srcPos, DiagnosticKind.Error, message ) );
		}

		private void AddWarning( SrcPos srcPos, string message )
		{
			diagnostics.Add( new Diagnostic( srcPos, DiagnosticKind.Warning, message ) );
		}

		private void ValidateShadowing( ModuleContext context )
		{
			Dialect dialect = context.Dialect;
			if( dialect.Shadowing == ShadowingMode.None )
				return;

			// Detect duplicate declarations in the same scope first.
			HashSet<(Scope Scope, string Name)> reported = new();
			foreach( (Decl local, Scope scope) in context.LocalDecls ) {
				if( local is AliasDecl { IsBoundAlias: true } )
					continue; // intentional specialization alias, not user code

				if( !reported.Add( (scope, local.name) ) )
					continue;

				int count = context.LocalDecls.Count( ld
					=> ld.Scope == scope
					 && ld.Local.name == local.name
					 && !( ld.Local is AliasDecl { IsBoundAlias: true } ) );

				if( count > 1 ) {
					ReportLocalShadowing(
						local,
						local,
						"local variable or parameter",
						"local variable or parameter",
						dialect );
				}
			}

			foreach( (Decl local, Scope scope) in context.LocalDecls ) {
				if( local is AliasDecl { IsBoundAlias: true } )
					continue; // intentional specialization alias, not user code

				CheckOuterScopeShadowing( local, scope, context, dialect );
				CheckMemberCollisions( local, scope, dialect );
			}
		}

		private void CheckOuterScopeShadowing( Decl local, Scope scope, ModuleContext context, Dialect dialect )
		{
			foreach( (Decl other, Scope otherScope) in context.LocalDecls ) {
				if( other == local )
					continue;
				if( other.name != local.name )
					continue;
				if( !IsAncestorScope( otherScope, scope ) )
					continue;

				ReportLocalShadowing(
					local,
					other,
					"local variable or parameter",
					"outer local variable or parameter",
					dialect );
				return; // one report per local is enough
			}
		}

		private static bool IsAncestorScope( Scope? ancestor, Scope? descendant )
		{
			while( descendant != null ) {
				if( descendant == ancestor )
					return true;
					descendant = descendant.parent;
			}

			return false;
		}

		private void CheckMemberCollisions( Decl local, Scope scope, Dialect dialect )
		{
			if( (dialect.Shadowing & (ShadowingMode.WarnLocalMemberCollision | ShadowingMode.ErrorLocalMemberCollision)) == 0 )
				return;

			for( Scope? outer = scope.parent; outer != null; outer = outer.parent ) {
				if( outer.decl is not Structural )
					continue;

				if( !outer.children.TryGetValue( local.name, out List<ScopeLeaf>? leaves ) )
					continue;

				foreach( ScopeLeaf leaf in leaves ) {
					Decl? member = leaf.decl;
					if( member == null )
						continue;

					if( member.IsInStruct && !member.IsStatic ) {
						ReportLocalMemberCollision( local, member, dialect );
						return; // one report per local is enough
					}
				}
			}
		}

		private void ReportLocalShadowing( Decl decl, Decl shadowed, string declKind, string shadowedKind, Dialect dialect )
		{
			bool asError = (dialect.Shadowing & ShadowingMode.ErrorLocalShadowing) != 0;
			bool asWarn  = (dialect.Shadowing & ShadowingMode.WarnLocalShadowing) != 0;

			if( !asError && !asWarn )
				return;

			string message = String.Format(
				"{0} '{1}' shadows {2} '{3}'",
				declKind, decl.name, shadowedKind, shadowed.name );

			if( asError )
				AddError( decl, message );
			else
				AddWarning( decl.srcPos, message );
		}

		private void ReportLocalMemberCollision( Decl local, Decl member, Dialect dialect )
		{
			bool asError = (dialect.Shadowing & ShadowingMode.ErrorLocalMemberCollision) != 0;
			bool asWarn  = (dialect.Shadowing & ShadowingMode.WarnLocalMemberCollision) != 0;

			if( !asError && !asWarn )
				return;

			string memberKind = member switch {
				Func => "method",
				_    => "field",
			};

			string message = String.Format(
				"Local '{0}' collides with instance {1} '{2}'",
				local.name, memberKind, member.name );

			if( asError )
				AddError( local, message );
			else
				AddWarning( local.srcPos, message );
		}

		private static string FormatType( Typespec type )
		{
			return type switch {
				TypespecBasic basic when basic.kind == TypespecBasic.Kind.UntypedInteger
				                       => "untyped integer",
				TypespecBasic basic when basic.kind == TypespecBasic.Kind.UntypedFloat
				                       => "untyped float",
				TypespecBasic basic when basic.kind == TypespecBasic.Kind.String
				                       => "string literal",
				_                      => type.GenDiagnostic().Trim(),
			};
		}
	}
}

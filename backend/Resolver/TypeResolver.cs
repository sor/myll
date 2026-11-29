using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Myll.Core;

namespace Myll.Resolver
{
	/// <summary>
	/// Computes the static type of every expression after name resolution has finished.
	/// Results are cached on the expression nodes themselves via <see cref="Expr.Type"/>.
	/// </summary>
	public sealed class TypeResolver
	{
		private readonly ResolutionResult result;
		private readonly List<Diagnostic>? diagnostics;

		/// <summary>
		/// The active dialect for type resolution. Callers must set this to the dialect
		/// of the module currently being resolved.
		/// </summary>
		public Dialect Dialect { get; set; } = Myll.Core.Dialect.Default;

		public TypeResolver( ResolutionResult result, List<Diagnostic>? diagnostics = null )
		{
			this.result      = result;
			this.diagnostics = diagnostics;
		}

		/// <summary>
		/// Computes and stores the type of <paramref name="expr"/> and all sub-expressions.
		/// Returns null if the type cannot be determined.
		/// </summary>
		public Typespec? Resolve( Expr expr )
		{
			if( expr == null )
				return null;

			if( expr.Type != null )
				return expr.Type;

			Typespec? type = ResolveCore( expr );
			expr.Type = type;
			return type;
		}

		private Typespec? ResolveCore( Expr expr )
		{
			return expr switch {
Literal lit                         => ResolveLiteral( lit ),
			SelfExpr self                       => self.Type,
			ThisExpr thisExpr                   => thisExpr.Type,
			IdExpr id                           => ResolveId( id ),
			ScopedExpr scoped                   => ResolveScoped( scoped ),
			SizeofType sizeofType               => ResolveSizeofType( sizeofType.type ),
			FuncCallExpr call                   => ResolveFuncCall( call ),
				CastExpr cast                       => ResolveCast( cast ),
				UnOp unOp                           => ResolveUnOp( unOp ),
				BinOp binOp                         => ResolveBinOp( binOp ),
				TernOp ternOp                       => ResolveTernOp( ternOp ),
				NewExpr newExpr                     => ResolveNew( newExpr ),
				InitListExpr initList               => ResolveInitList( initList ),
				Lambda lambda                       => ResolveLambda( lambda ),
				_                                   => null,
			};
		}

		private static Typespec? ResolveLiteral( Literal lit )
		{
			string t = lit.text;

			if( t.Length >= 2 && t[0] == '"' && t[t.Length - 1] == '"' )
				return new TypespecBasic { kind = TypespecBasic.Kind.String, size = TypespecBasic.SizeUndetermined };

			// char literal: '\'' escaped or plain char.
			if( t.Length >= 3 && t[0] == '\'' && t[t.Length - 1] == '\'' )
				return new TypespecBasic { kind = TypespecBasic.Kind.Char, size = 1 };

			if( t == "true" || t == "false" )
				return new TypespecBasic { kind = TypespecBasic.Kind.Bool, size = 1 };

			// Hexadecimal integer literals such as 0x1E contain an 'E' but are still
			// integers, so check for a radix prefix before treating the token as a float.
			bool isHex = t.Length >= 2
			          && t[0] == '0'
			          && ( t[1] == 'x' || t[1] == 'X' );

			if( !isHex
			 && ( t.Contains( "." )
			   || t.Contains( "e", StringComparison.OrdinalIgnoreCase )
			   || t.Contains( "E", StringComparison.OrdinalIgnoreCase ) ) )
				return new TypespecBasic {
					kind        = TypespecBasic.Kind.UntypedFloat,
					size        = TypespecBasic.SizeUndetermined,
					literalText = t,
				};

			// Integer literals without a concrete-size suffix are untyped until bound to a target.
			TypespecBasic integer = new() {
				kind        = TypespecBasic.Kind.UntypedInteger,
				size        = TypespecBasic.SizeUndetermined,
				literalText = t,
			};
			if( ConversionRules.TryParseInteger( t, out BigInteger literalValue ) )
				integer.literalValue = literalValue;
			return integer;
		}

		private Typespec? ResolveInitList( InitListExpr initList )
		{
			if( initList.args.Count == 0 )
				return null;

			Typespec? common = null;
			foreach( Arg arg in initList.args ) {
				if( arg.name != null )
					return null;

				Typespec? elementType = ResolveElementType( arg.expr );
				if( elementType == null )
					return null;

				common = common == null
					? elementType
					: CommonType( common, elementType );
				if( common == null )
					return null;
			}

			return new TypespecNested {
				srcPos     = initList.srcPos,
				isInitList = true,
				idTpls     = new List<IdTplArgs> {
					new() { id = "std" },
					new() {
						id      = "initializer_list",
						tplArgs = new List<TplArg> { new() { typespec = common } },
					},
				},
			};
		}

		private Typespec? ResolveElementType( Expr expr )
		{
			Typespec? type = Resolve( expr );
			if( type is TypespecBasic basic ) {
				if( basic.kind == TypespecBasic.Kind.UntypedInteger )
					return new TypespecBasic { kind = TypespecBasic.Kind.Integer, size = 4 };
				if( basic.kind == TypespecBasic.Kind.UntypedFloat )
					return new TypespecBasic { kind = TypespecBasic.Kind.Float, size = this.Dialect.DefaultFloatSize() };
			}
			return type;
		}

		private Typespec? ResolveId( IdExpr id )
		{
			// `null` is represented as ExplicitAuto. ConversionRules has a special case
			// that lets this bind to raw/smart pointer targets.
			if( id.idTplArgs.id == "null" )
				return new TypespecBasic { kind = TypespecBasic.Kind.ExplicitAuto, size = TypespecBasic.SizeUndetermined };

			if( !result.TryGetResolved( id, out Decl? decl ) )
				return null;

			if( decl is TplParamDecl tpl ) {
				if( tpl.kind == TplParamKind.NonType )
					return tpl.type;

				ReportDiagnostic( id.srcPos, String.Format( "Type template parameter '{0}' cannot be used as a value", tpl.name ) );
				return null;
			}

			return ResolveDeclValueType( decl );
		}

		private Typespec? ResolveScoped( ScopedExpr scoped )
		{
			if( !result.TryGetResolved( scoped, out Decl? decl ) )
				return null;

			if( decl is TplParamDecl tpl ) {
				if( tpl.kind == TplParamKind.NonType )
					return tpl.type;

				ReportDiagnostic( scoped.srcPos, String.Format( "Type template parameter '{0}' cannot be used as a value", tpl.name ) );
				return null;
			}

			return ResolveDeclValueType( decl );
		}

		private void ReportDiagnostic( SrcPos srcPos, string message )
		{
			diagnostics?.Add( new Diagnostic( srcPos, DiagnosticKind.Error, message ) );
		}

		private TypespecBasic Ususize()
			=> new() { kind = TypespecBasic.Kind.Unsigned, size = 8 };

		private Typespec? ResolveSizeofType( Typespec type )
		{
			// The pack reinterpretation applies to the direct-bare-name form
			// only; the sizeof grammar form is always a type.
			if( type is TypespecBasic { kind: TypespecBasic.Kind.ExplicitAuto } )
				return Ususize();
			return Ususize();
		}

		private Typespec? ResolveUnOp( UnOp unOp )
		{
			// sizeof resolves its operand through the reinterpretation; a
			// plain value resolution would reject type-name operands first.
			Typespec? operandType = unOp.op == Operand.SizeOf
				? null
				: Resolve( unOp.expr );

			switch( unOp.op ) {
				case Operand.Parens:
					return operandType;

				case Operand.PrePlus:
					return operandType;

				case Operand.PreMinus:
					// Negating an untyped-integer constant keeps the exact negated value,
					// so fit checks and the generator's folded-constant emission see -value.
					return FoldUntypedNegation( operandType ) ?? operandType;

				case Operand.PreIncr:
				case Operand.PreDecr:
				case Operand.PostIncr:
				case Operand.PostDecr:
					return operandType;

			case Operand.Dereference:
				if( operandType != null
				 && OperatorResolver.TryGetOperatorReturnType(
				 	operandType, "operator*", result, out Typespec? starReturnType ) )
					return starReturnType;

				return StripOutermostPointer( operandType );


				case Operand.AddressOf:
					return AddRawPointer( operandType );

				case Operand.Negation:
					return new TypespecBasic { kind = TypespecBasic.Kind.Bool, size = 1 };

case Operand.Complement:
			if( OperatorRules.IsScalarBitFamily( operandType ) )
				return operandType;

			return PromoteInteger( operandType );

		case Operand.SizeOf:
			return ResolveSizeOf( unOp );

		default:
			return null;
		}
		}

		/// <summary>
		/// The sizeof reinterpretation: an operand naming a pack parameter is
		/// the pack count (sizeof...), an operand naming a type is the type's
		/// size, and anything else is the value's size. The result is usize.
		/// </summary>
		private Typespec? ResolveSizeOf( UnOp unOp )
		{
			// Parenthesized operands are semantically inert; unwrap them so
			// sizeof( (T) ) reads the name itself.
			while( unOp.expr is UnOp { op: Operand.Parens } parens )
				unOp.expr = parens.expr;

			if( unOp.expr is IdExpr id && result.TryGetResolved( id, out Decl? resolved ) ) {
				if( resolved is TplParamDecl { isPack: true } ) {
					unOp.sizeofKind = SizeofKind.Pack;
					return new TypespecBasic { kind = TypespecBasic.Kind.Unsigned, size = 8 };
				}

				if( resolved is TplParamDecl or Structural or AliasDecl ) {
					// The bare name is already a valid type spelling.
					unOp.sizeofKind = SizeofKind.Type;
					return new TypespecBasic { kind = TypespecBasic.Kind.Unsigned, size = 8 };
				}
			}

			if( unOp.expr is ScopedExpr scoped ) {
				if( result.TryGetResolved( scoped, out Decl? resolvedScoped )
				 && resolvedScoped is TplParamDecl or Structural or AliasDecl ) {
					unOp.sizeofKind = SizeofKind.Type;
					unOp.sizeofType = ScopedToTypespec( scoped );
					return new TypespecBasic { kind = TypespecBasic.Kind.Unsigned, size = 8 };
				}

				// An unresolved qualified name is a dependent type: sizeof
				// (typename T::X) — Gen on the synthesized type emits the
				// disambiguator.
				if( result.TryGetResolved( scoped, out _ ) == false
				 && ScopedToTypespec( scoped ) is Typespec nested ) {
					unOp.sizeofKind = SizeofKind.Type;
					unOp.sizeofType = nested;
					return new TypespecBasic { kind = TypespecBasic.Kind.Unsigned, size = 8 };
				}
			}

			return new TypespecBasic { kind = TypespecBasic.Kind.Unsigned, size = 8 };
		}

		private static Typespec? ScopedToTypespec( ScopedExpr scoped )
		{
			if( scoped.idTpls.Count == 0 )
				return null;

			// The scoped name was unresolved in expression context: it is a
			// dependent member type. Mark it so Gen emits the 'typename'.
			return new TypespecNested {
				srcPos  = scoped.srcPos,
				isDependent = true,
				idTpls  = scoped.idTpls
					.Select( s => new IdTplArgs {
						id     = s.id,
						tplArgs = s.tplArgs,
					} )
					.ToList(),
			};
		}

		private Typespec? ResolveBinOp( BinOp binOp )
		{
			if( OperatorRules.IsMemberAccess( binOp.op ) )
				return ResolveMemberAccess( binOp );

			Typespec? leftType  = Resolve( binOp.left );
			Typespec? rightType = Resolve( binOp.right );

			// Stream insertion/extraction chains: when the left-hand side is a class
			// type (e.g. std::ostream), the result is the same stream type so that
			// chained << / >> expressions resolve.
			if( binOp.op is Operand.LeftShift or Operand.RightShift
			 && leftType is TypespecNested )
				return leftType;

			if( TryResolveBitOperation( binOp.op, leftType, rightType, out Typespec? bitResult ) )
				return bitResult;

			if( OperatorRules.IsArithmetic( binOp.op ) ) {
				if( leftType == null || rightType == null )
					return null;

				// References participate as the referenced type for arithmetic.
				Typespec left  = ConversionRules.TryStripReference( leftType, out Typespec? ls ) ? ls! : leftType;
				Typespec right = ConversionRules.TryStripReference( rightType, out Typespec? rs ) ? rs! : rightType;

				if( binOp.op is Operand.Add or Operand.Subtract
				 && ( OperatorRules.IsPointerToArray( left ) || OperatorRules.IsPointerToArray( right ) ) ) {
					bool leftIsPtrAry  = OperatorRules.IsPointerToArray( left );
					bool rightIsPtrAry = OperatorRules.IsPointerToArray( right );
					bool leftIsInt     = OperatorRules.IsScalarInteger( left );
					bool rightIsInt    = OperatorRules.IsScalarInteger( right );

					if( leftIsPtrAry && rightIsInt )
						return left;
					if( binOp.op == Operand.Add && rightIsPtrAry && leftIsInt )
						return right;
				}

				if( binOp.op == Operand.Modulo )
					return FoldUntypedIntegerResult( binOp.op, left, right, CommonIntegerType( left, right ) );
				if( binOp.op == Operand.FractionalDivide )
					return new TypespecBasic { kind = TypespecBasic.Kind.Float, size = 8 };

				// Divide uses the common arithmetic type (floats divide as floats); the
				// fold only applies when both operands are untyped integer constants.
				return FoldUntypedIntegerResult( binOp.op, left, right, CommonArithmeticType( left, right ) );
			}

			if( OperatorRules.IsComparison( binOp.op ) || OperatorRules.IsLogical( binOp.op ) )
				return new TypespecBasic { kind = TypespecBasic.Kind.Bool, size = 1 };

			if( OperatorRules.IsBitwise( binOp.op ) )
				return FoldUntypedIntegerResult( binOp.op, leftType, rightType, CommonIntegerType( leftType, rightType ) );

			if( OperatorRules.IsShift( binOp.op ) )
				return FoldUntypedIntegerResult( binOp.op, leftType, rightType, PromoteInteger( leftType ) );

			return null;
		}

		private Typespec? ResolveMemberAccess( BinOp binOp )
		{
			if( binOp.right is not IdExpr member )
				return null;

			if( !result.TryGetResolvedMember( member, out Decl? decl ) )
				return null;

			return ResolveDeclValueType( decl );
		}

		private Typespec? ResolveTernOp( TernOp ternOp )
		{
			Typespec? thenType = Resolve( ternOp.mid );
			Typespec? elseType = Resolve( ternOp.right );

			// A ternary over two untyped-integer constants can produce either value,
			// so it keeps the untyped type with the union of the possible values: a
			// target type must be able to hold both (mirroring how a plain constant
			// binds to any type that can hold it).
			if( TryCollectTernaryValues( thenType, elseType, out List<BigInteger> values ) )
				return new TypespecBasic {
					kind         = TypespecBasic.Kind.UntypedInteger,
					size         = TypespecBasic.SizeUndetermined,
					literalValues = values,
				};

			return CommonType( thenType, elseType );
		}

		private static bool TryCollectTernaryValues(
			Typespec? thenType,
			Typespec? elseType,
			out List<BigInteger> values )
		{
			values = new List<BigInteger>();
			return AppendUntypedValues( thenType, values )
				&& AppendUntypedValues( elseType, values );
		}

		// Appends the constant value(s) of an untyped-integer type; a nested ternary
		// contributes its whole value set.
		private static bool AppendUntypedValues( Typespec? type, List<BigInteger> values )
		{
			if( type is not TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger } basic )
				return false;

			if( basic.literalValues is { Count: > 0 } valueList ) {
				values.AddRange( valueList );
				return true;
			}

			if( basic.literalValue is { } value ) {
				values.Add( value );
				return true;
			}

			return false;
		}

		private Typespec? ResolveFuncCall( FuncCallExpr call )
		{
			if( call.funcCall.indexer ) {
				Typespec? receiverType = Resolve( call.expr );
				Typespec? elementType = TryGetArrayElementType( receiverType );
				if( elementType != null )
					return elementType;
			}

			return ResolveCallReturnType( call.expr );
		}

		private Typespec? ResolveNew( NewExpr newExpr )
		{
			// `new T` yields a raw pointer to T. If the user already wrote an explicit
			// pointer type (e.g. `new T*`), return it unchanged.
			if( newExpr.type.ptrs != null && newExpr.type.ptrs.Count > 0 )
				return newExpr.type;

			return AddRawPointer( newExpr.type );
		}

		private Typespec? ResolveCast( CastExpr cast )
		{
			// (move) and (forward) are not real type casts; they produce an rvalue
			// or forwarding-reference of the operand's own type.
			if( cast.op is Operand.MoveCast || cast.op is Operand.ForwardCast )
				return Resolve( cast.expr );

			return cast.type;
		}

		private Typespec? ResolveLambda( Lambda lambda )
		{
			return lambda.func.retType;
		}

		private Typespec? ResolveDeclValueType( Decl? decl )
		{
			return decl switch {
				VarDecl vd                => vd.type,
				Func func                 => func.retType,
				AliasDecl alias           => alias.type,
				TplParamDecl tpl
					when tpl.kind == TplParamKind.NonType => tpl.type,
				_                         => null,
			};
		}

		private Typespec? ResolveCallReturnType( Expr callee )
		{
			if( callee is IdExpr id && result.TryGetResolved( id, out Decl? d1 ) ) {
				if( d1 is Func f1 )
					return SubstituteCallTemplateArgs( f1, callee );

				// Constructor call: the resolved declaration is a Structor inside a class.
				// The expression's value type is the surrounding class by value.
				if( d1 is Structor stc )
					return StructorParentType( stc );

				// Function-style constructor expression: Callee is the class itself,
				// or an alias for a class template instantiation.
				if( d1 is Structural s1 )
					return ClassValueType( s1, new[] { id.idTplArgs } );

			if( d1 is AliasDecl alias1
			 && ConversionRules.UnwrapAlias( alias1.type, result ) is TypespecNested aliasNested1 ) {
					return ClassValueType( (Structural)aliasNested1.resolvedDecl!, aliasNested1.idTpls );
				}
			}

			if( callee is ScopedExpr scoped && result.TryGetResolved( scoped, out Decl? d2 ) ) {
				if( d2 is Func f2 )
					return SubstituteCallTemplateArgs( f2, callee );
				if( d2 is Structor stc2 )
					return StructorParentType( stc2 );

				if( d2 is Structural s2 )
					return ClassValueType( s2, scoped.idTpls );

			if( d2 is AliasDecl alias2
			 && ConversionRules.UnwrapAlias( alias2.type, result ) is TypespecNested aliasNested2 ) {
					return ClassValueType( (Structural)aliasNested2.resolvedDecl!, aliasNested2.idTpls );
				}
			}

			if( callee is BinOp binOp
			 && binOp.right is IdExpr member
			 && result.TryGetResolvedMember( member, out Decl? d3 ) ) {
				if( d3 is Func f3 )
					return SubstituteCallTemplateArgs( f3, callee );
				if( d3 is Structor stc3 )
					return StructorParentType( stc3 );

				if( d3 is Structural s3 )
					return ClassValueType( s3, new[] { member.idTplArgs } );
			}

			return null;
		}

		// A call to a function template keeps the raw template parameter in the callee's
		// return type; substitute the resolved template arguments so the call's own type
		// is concrete (var auto, chained calls, overload ranking). A member of a class
		// template substitutes the enclosing class's parameters with the arguments the
		// callee carries: the qualified name's class arguments for Box<int>::Get(),
		// and the receiver's class arguments for b.Get() — a concrete Box<int> receiver
		// yields int, not T. Receivers that are unresolved or still dependent keep the
		// raw template parameter, mirroring the overload ranking's progressive
		// substitution.
		internal Typespec SubstituteCallTemplateArgs( Func func, Expr callee )
		{
			Typespec retType = func.retType;

			if( func.TplParams.Count > 0 ) {
				IReadOnlyList<TplArg>? args = TemplateInference.GetExplicitTemplateArgs( callee );
				if( args != null && args.Count > 0 )
					retType = TemplateInference.SubstituteTemplateParams( retType, func.TplParams, new List<TplArg>( args ), result );
			}

			if( callee is ScopedExpr scoped
			 && scoped.idTpls.Count >= 2 ) {
				Structural? enclosing = FindEnclosingStructuralOf( func );
				if( enclosing != null && enclosing.TplParams.Count > 0 ) {
					List<TplArg>? ownerArgs = scoped.idTpls[scoped.idTpls.Count - 2].tplArgs;
					if( ownerArgs != null && ownerArgs.Count >= enclosing.TplParams.Count )
						retType = TemplateInference.SubstituteTemplateParams(
							retType, enclosing.TplParams, ownerArgs.ToList(), result );
				}
			}

			if( callee is BinOp binOp
			 && OperatorRules.IsMemberAccess( binOp.op ) ) {
				Structural? enclosing = FindEnclosingStructuralOf( func );
				if( enclosing != null
				 && enclosing.SpecInfo != null
				 && !enclosing.SpecInfo.MemberSpecHead ) {
					// A member of a (partial or pattern) specialization: the
					// receiver's arguments map concrete positions directly and
					// unify pattern positions (the remainder deduces).
					List<TplArg> receiverArgs = OwnerTemplateArgs.TryExtract( binOp, new List<Structural> { enclosing }, this, result )?.ToList();
					if( receiverArgs != null ) {
						Dictionary<string, Typespec>? values = OwnerTemplateArgs.DeriveSpecParamValues( enclosing, receiverArgs, result );
						if( values != null )
							retType = TemplateInference.SubstituteNamedParams( retType, values, result );
					}
				}
				else if( enclosing != null && enclosing.TplParams.Count > 0 ) {
					List<TplParam> ownerParams = enclosing.TplParams;
					List<TplArg>? ownerArgs = OwnerTemplateArgs.TryExtract( binOp, OwnerTemplateArgs.GetStructuralChain( func ), this, result );
					if( ownerArgs != null
					 && OwnerTemplateArgs.AreConcrete( ownerArgs, ownerParams ) )
						retType = TemplateInference.SubstituteTemplateParams( retType, ownerParams, ownerArgs, result );
				}
			}

			// Expression value types never carry reference qualifiers (C++
			// semantics): a member returning T& used in an expression is its
			// referred type, so `arr.at(0) != 1` compares int, not int&.
			// The raw dependent form keeps the reference, as today.
			return StripReferenceQualifiers( retType );
		}

		private static Typespec StripReferenceQualifiers( Typespec type )
		{
			if( type.ptrs == null
			 || type.ptrs.Count == 0
			 || type.ptrs[type.ptrs.Count - 1].kind is not (Pointer.Kind.LVRef or Pointer.Kind.RVRef) )
				return type;

			// Strip on a clone: the declared return type must stay untouched.
			Typespec clone = type.Clone();
			while( clone.ptrs is { Count: > 0 }
			 && clone.ptrs[clone.ptrs.Count - 1].kind is Pointer.Kind.LVRef or Pointer.Kind.RVRef )
				clone.ptrs.RemoveAt( clone.ptrs.Count - 1 );

			return clone;
		}

		private static Structural? FindEnclosingStructuralOf( Decl decl )
		{
			for( ScopeLeaf? cur = decl.scope; cur != null; cur = cur.parent ) {
				if( cur.decl is Structural s )
					return s;
			}

			return null;
		}

		private static Typespec? ClassValueType( Structural structural, IReadOnlyList<IdTplArgs> nameSegments )
		{
			return new TypespecNested {
				resolvedDecl = structural,
				idTpls       = nameSegments
					.Select( s => new IdTplArgs { id = s.id, tplArgs = s.tplArgs } )
					.ToList(),
			};
		}

		private static Typespec? StructorParentType( Structor stc )
		{
			// The Structor lives inside a class/struct scope. Its containing declaration is the type to return.
			if( stc.scope?.parent?.decl is Hierarchical parentH )
				return new TypespecNested {
					resolvedDecl = parentH,
					idTpls       = new() { new() { id = parentH.name } },
				};

			return null;
		}

		private Typespec? CommonArithmeticType( Typespec? left, Typespec? right )
		{
			if( left == null || right == null )
				return null;

			if( !OperatorRules.IsScalarNumber( left ) || !OperatorRules.IsScalarNumber( right ) )
				return null;

			bool leftUntyped  = IsUntyped( left );
			bool rightUntyped = IsUntyped( right );

			if( leftUntyped && !rightUntyped )
				return right;
			if( rightUntyped && !leftUntyped )
				return left;

			if( leftUntyped && rightUntyped ) {
				TypespecBasic.Kind kind = OperatorRules.IsScalarFloat( left ) || OperatorRules.IsScalarFloat( right )
					? TypespecBasic.Kind.UntypedFloat
					: TypespecBasic.Kind.UntypedInteger;
				return new TypespecBasic { kind = kind, size = TypespecBasic.SizeUndetermined };
			}

			bool leftIsFloat  = OperatorRules.IsScalarFloat( left );
			bool rightIsFloat = OperatorRules.IsScalarFloat( right );

			if( leftIsFloat || rightIsFloat ) {
				int size = System.Math.Max( FloatSize( left ), FloatSize( right ) );
				return new TypespecBasic { kind = TypespecBasic.Kind.Float, size = size };
			}

			return CommonIntegerType( left, right );
		}

		private Typespec? CommonIntegerType( Typespec? left, Typespec? right )
		{
			if( left == null || right == null )
				return null;

			// bool promotes to int so counting comparisons like `bool + bool` works.
			Typespec? l = PromoteBool( left );
			Typespec? r = PromoteBool( right );
			if( l == null || r == null )
				return null;

			if( l is not TypespecBasic lb || r is not TypespecBasic rb )
				return null;

			return UsualArithmeticConversions( lb, rb );
		}

		private Typespec? UsualArithmeticConversions( TypespecBasic left, TypespecBasic right )
		{
			if( left.kind == right.kind )
				return new TypespecBasic { kind = left.kind, size = System.Math.Max( left.size, right.size ) };

			if( left.kind == TypespecBasic.Kind.Unsigned )
				return MixedIntegerResult( right, left );

			// left is signed, right is unsigned
			return MixedIntegerResult( left, right );
		}

		private Typespec? MixedIntegerResult( TypespecBasic signedType, TypespecBasic unsignedType )
		{
			return Dialect.MixedSignedness switch {
				MixedSignednessMode.SignedPreferred
					=> SignedPreferredIntegerResult( signedType, unsignedType ),
				_ => CStyleIntegerResult( signedType, unsignedType ),
			};
		}

		private static Typespec? CStyleIntegerResult( TypespecBasic signedType, TypespecBasic unsignedType )
		{
			// If the unsigned type has greater or equal rank, the result is unsigned.
			if( unsignedType.size >= signedType.size )
				return new TypespecBasic { kind = TypespecBasic.Kind.Unsigned, size = unsignedType.size };

			// Otherwise the signed type can represent every value of the unsigned type.
			return new TypespecBasic { kind = TypespecBasic.Kind.Integer, size = signedType.size };
		}

		private static Typespec? SignedPreferredIntegerResult( TypespecBasic signedType, TypespecBasic unsignedType )
		{
			// Signed wins when it is at least as wide as the unsigned type.
			if( signedType.size >= unsignedType.size )
				return new TypespecBasic { kind = TypespecBasic.Kind.Integer, size = signedType.size };

			// Otherwise the unsigned type is strictly wider and must win to avoid overflow.
			return new TypespecBasic { kind = TypespecBasic.Kind.Unsigned, size = unsignedType.size };
		}

		private static Typespec? PromoteBool( Typespec? type )
		{
			if( type is TypespecBasic { kind: TypespecBasic.Kind.Bool } )
				return new TypespecBasic { kind = TypespecBasic.Kind.Integer, size = 4 };

			if( OperatorRules.IsScalarInteger( type ) )
				return type;

			return null;
		}

		private static Typespec? PromoteInteger( Typespec? type )
		{
			if( type is TypespecBasic { kind: TypespecBasic.Kind.Bool } )
				return new TypespecBasic { kind = TypespecBasic.Kind.Integer, size = 4 };

			if( OperatorRules.IsScalarInteger( type ) )
				return type;

			return null;
		}

		/// <summary>
		/// When both operands of a binary operator are untyped-integer constants, constant-folds
		/// the result so the exact value is available for target-fit checks (e.g.
		/// <c>var u64 x = 1024 * 1024 * 1024;</c>). A fresh typespec is returned; operand
		/// types are never mutated (shift results in particular reuse the left operand's type).
		/// </summary>
		private static Typespec? FoldUntypedIntegerResult( Operand op, Typespec? left, Typespec? right, Typespec? result )
		{
			if( result is not TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger } )
				return result;

			if( left is not TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger, literalValue: { } leftValue } )
				return result;

			if( right is not TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger, literalValue: { } rightValue } )
				return result;

			if( !TryFoldUntypedInteger( op, leftValue, rightValue, out BigInteger folded ) )
				return result;

			return new TypespecBasic { kind = TypespecBasic.Kind.UntypedInteger, size = TypespecBasic.SizeUndetermined, literalValue = folded };
		}

		private static bool TryFoldUntypedInteger( Operand op, BigInteger left, BigInteger right, out BigInteger result )
		{
			result = BigInteger.Zero;

			switch( op ) {
				case Operand.Add:
					result = left + right;
					return true;

				case Operand.Subtract:
					result = left - right;
					return true;

				case Operand.Multiply:
					result = left * right;
					return true;

				case Operand.Divide:
					// Both C++ and BigInteger integer division truncate toward zero;
					// division by zero is left to the C++ compiler.
					if( right.IsZero )
						return false;
					result = left / right;
					return true;

				case Operand.Modulo:
					if( right.IsZero )
						return false;
					result = left % right;
					return true;

				case Operand.BitAnd:
					result = left & right;
					return true;

				case Operand.BitOr:
					result = left | right;
					return true;

				case Operand.BitXor:
					result = left ^ right;
					return true;

				case Operand.LeftShift:
					if( right.Sign < 0 || right > int.MaxValue )
						return false;
					result = left << (int) right;
					return true;

				case Operand.RightShift:
					if( right.Sign < 0 || right > int.MaxValue )
						return false;
					result = left >> (int) right;
					return true;

				default:
					return false;
			}
		}

		// Returns the negated untyped-integer constant type, or null when the operand
		// is not an untyped-integer constant.
		private static Typespec? FoldUntypedNegation( Typespec? operandType )
			=> operandType is TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger, literalValue: { } value }
			 ? new TypespecBasic {
					kind         = TypespecBasic.Kind.UntypedInteger,
					size         = TypespecBasic.SizeUndetermined,
					literalValue = -value,
				}
				: null;

		private static bool IsUntyped( Typespec? type )
			=> type is TypespecBasic basic
			 && ( basic.kind == TypespecBasic.Kind.UntypedInteger
			   || basic.kind == TypespecBasic.Kind.UntypedFloat );

		private static int FloatSize( Typespec? type )
		{
			if( type is TypespecBasic basic && basic.kind == TypespecBasic.Kind.Float )
				return basic.size;
			return 0;
		}

		internal Typespec? CommonType( Typespec? a, Typespec? b )
		{
			if( a == null ) return b;
			if( b == null ) return a;
			if( ConversionRules.IsExactMatch( a, b ) )
				return a;
			return CommonArithmeticType( a, b );
		}

		private static Typespec? StripOutermostPointer( Typespec? type )
		{
			if( type?.ptrs == null || type.ptrs.Count == 0 )
				return null;

			Typespec ret = type.Clone();
			ret.ptrs = type.ptrs.Take( type.ptrs.Count - 1 ).ToList();
			return ret;
		}

		/// <summary>
		/// For an array/pointer typespec, returns the element type after stripping the outermost
		/// subscriptable pointer (pointer-to-array, raw array, or smart array).
		/// Raw pointers (T*) are not subscriptable. Returns null if the type is not subscriptable.
		/// </summary>
		internal static Typespec? TryGetArrayElementType( Typespec? type )
		{
			if( type?.ptrs == null || type.ptrs.Count == 0 )
				return null;

			Pointer.Kind kind = type.ptrs[ type.ptrs.Count - 1 ].kind;
			if( kind != Pointer.Kind.PtrToAry
			 && kind != Pointer.Kind.RawArray
			 && kind != Pointer.Kind.UniqueArray
			 && kind != Pointer.Kind.SharedArray
			 && kind != Pointer.Kind.WeakArray
			 && kind != Pointer.Kind.Array
			 && kind != Pointer.Kind.Vector )
				return null;

			Typespec ret = type.Clone();
			ret.ptrs = type.ptrs.Take( type.ptrs.Count - 1 ).ToList();
			return ret;
		}

		private static Typespec? AddRawPointer( Typespec? type )
		{
			if( type == null )
				return null;

			Typespec ret = type.Clone();
			ret.ptrs = type.ptrs != null
				? new List<Pointer>( type.ptrs )
				: new List<Pointer>();
			ret.ptrs.Add( new() { kind = Pointer.Kind.RawPtr } );
			return ret;
		}

		private static bool TryResolveBitOperation(
			Operand op,
			Typespec? leftType,
			Typespec? rightType,
			out Typespec? result )
		{
			result = null;

			if( !OperatorRules.IsBitOperator( op ) )
				return false;

			bool leftTyped  = IsTypedBitFamily( leftType );
			bool rightTyped = IsTypedBitFamily( rightType );

			if( !leftTyped && !rightTyped )
				return false;

			if( !OperatorRules.SameBitFamily( leftType, rightType ) )
				return false;

			if( OperatorRules.IsShift( op ) ) {
				if( !leftTyped )
					return false;

				result = leftType;
				return true;
			}

			result = CommonBitFamilyType( leftType, rightType );
			return result != null;
		}

		private static Typespec? CommonBitFamilyType( Typespec? left, Typespec? right )
		{
			TypespecBasic? leftTyped  = AsBitFamilyType( left );
			TypespecBasic? rightTyped = AsBitFamilyType( right );

			if( leftTyped != null && rightTyped != null ) {
				if( leftTyped.size != rightTyped.size )
					return null;

				return new TypespecBasic { kind = leftTyped.kind, size = leftTyped.size };
			}

			if( leftTyped != null )
				return new TypespecBasic { kind = leftTyped.kind, size = leftTyped.size };

			if( rightTyped != null )
				return new TypespecBasic { kind = rightTyped.kind, size = rightTyped.size };

			return null;
		}

		private static bool IsTypedBitFamily( Typespec? type )
			=> OperatorRules.IsScalarBitFamily( type );

		private static TypespecBasic? AsBitFamilyType( Typespec? type )
		{
			if( type is TypespecBasic basic
			 && ( basic.kind == TypespecBasic.Kind.Bitwise || basic.kind == TypespecBasic.Kind.Byte )
			 && ( type.ptrs == null || type.ptrs.Count == 0 ) )
				return basic;

			return null;
		}
	}
}

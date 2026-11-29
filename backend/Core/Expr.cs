using System;
using System.Collections.Generic;
using System.Diagnostics.Contracts;
using System.Linq;
using System.Numerics;
using System.Text;
using Myll.Generator;
using Myll.Resolver;

namespace Myll.Core
{
	using static String;

	internal static class Precedence
	{
		// Precedence Table in MYLL, will be filled with everything from Operand
		// The original C++ levels are times 10 here to enable insertion of new in-between levels
		// Anchors are the first member of each precedence level; every other member
		// auto-fills from the last anchor seen, in enum declaration order.
		public static readonly IDictionary<Operand, int>
			PrecedenceLevel = new Dictionary<Operand, int> {
				{ Operand.Scoped, 10 },
				{ Operand.PostIncr, 20 },
				{ Operand.PreIncr, 30 },
				{ Operand.MemberAccessPtr, 40 },
				{ Operand.Pow, 45 }, // new mid level
				{ Operand.Multiply, 50 },
				{ Operand.Add, 60 },
				{ Operand.LeftShift, 70 },
				{ Operand.Comparison, 80 },
				{ Operand.LessThan, 90 },
				{ Operand.Equal, 100 },
				{ Operand.And, 140 },
				{ Operand.Or, 150 },
				{ Operand.NullCoalesce, 155 }, // new mid level
				{ Operand.Conditional, 160 },
			};

		// Only the deviating levels for moved operators
		// If there are too many changes in precedence, this pre-check might not make sense anymore
		public static readonly IDictionary<Operand, int>
			OriginalPrecedenceLevel = new Dictionary<Operand, int> {
				{ Operand.BitAnd, 110 },
				{ Operand.BitXor, 120 },
				{ Operand.BitOr, 130 },
			};

		static Precedence()
		{
			int currentLevel = 0;
			foreach( Operand op in Enum.GetValues( typeof( Operand ) ) ) {
				if( PrecedenceLevel.TryGetValue( op, out int level ) ) {
					currentLevel = level;
				}
				else {
					PrecedenceLevel.Add( op, currentLevel );
				}
			}
		}
	}

	public enum Operand
	{
		// The enum is ordered by precedence level, one blank line per level.

		Scoped,

		PostIncr,
		PostDecr,
		FuncCall,
		NCFuncCall, // new, special null coalescing = NC
		IndexCall,
		NCIndexCall, // new, special null coalescing = NC
		MemberAccess,
		NCMemberAccess, // new, special null coalescing = NC
		MemberPtrAccess,

		PreIncr,
		PreDecr,
		PrePlus,
		PreMinus,
		Negation,
		Complement,
		Dereference,
		AddressOf,

		CopyCast,
		MoveCast,
		ForwardCast,
		StaticCast,
		DynamicCast,
		AddCVCast,
		RemoveCVCast,
		ConstCast,
		BitCast,
		ReinterpretCast,
	//	AnyCast, // const_cast & reinterpret_cast

		SizeOf,
		New,
		Delete,
		DeleteAry,

		MemberAccessPtr,
		NCMemberAccessPtr, // new, special
		MemberPtrAccessPtr,

		Pow,

		Multiply,
		Divide, // normal / division
		Modulo,
		BitAnd, // moved, special
		Dot,    // new, special
		Cross,  // new, special
		FractionalDivide, // new, special

		Add,
		Subtract,
		BitOr,  // moved, special
		BitXor, // moved, special

		LeftShift,
		RightShift,

		Comparison, // special, spaceship

		LessThan,
		LessEqual,
		GreaterThan,
		GreaterEqual,

		Equal,
		NotEqual,

		And,
		Or,

		NullCoalesce, // new, special general null coalescing

		Conditional, // a ? b : c

		Assign,

		Parens,

		Id,
		SpecialId,
		WildId,    // special
		DiscardId, // special

		Literal,
	}

	public abstract class Expr : Node
	{
		public Operand op              { get; set; }
		public int     PrecedenceLevel => Precedence.PrecedenceLevel[op];
		/// Is precedence divergent from the based upon language?
		public bool    IsDivergentPrecedence => Precedence.OriginalPrecedenceLevel.ContainsKey( op );
		public int     OriginalPrecedenceLevel
			=> Precedence.OriginalPrecedenceLevel.TryGetValue( op, out int value )
				? value
				: PrecedenceLevel;

		/// <summary>
		/// Visits every sub-expression directly owned by this expression. Lambda
		/// sub-expressions are included; their bodies are owned by the walker.
		/// </summary>
		public virtual void VisitSubExprs( Action<Expr> visit ) { }

		/// <summary>
		/// The static type of this expression, computed by the type-resolution pass after
		/// name resolution has converged. Null if the type could not be determined.
		/// </summary>
		public Typespec? Type { get; set; }

		public abstract string Gen( bool doBrace = false );
	}

	public class Discard : Expr
	{
		public Discard()
		{
			op = Operand.DiscardId;
		}

		public override string Gen( bool doBrace = false )
		{
			// Discard should always be lowered by DiscardTransformer before generation.
			// If one escapes, emit a stub that produces a readable C++ compile error
			// instead of crashing the compiler.
			return "static_cast<void>(0) /* Myll: discard reached generator */";
		}
	}

	/// One spelling, three meanings: the resolver picks from the operand —
	/// a pack parameter (sizeof...), a type name (the type's size), anything
	/// else (the value's size). Myll never writes the '...' or 'typename'.
	public enum SizeofKind
	{
		Value,
		Type,
		Pack,
	}

	/// Unary Operation - one operand
	public class UnOp : Expr
	{
		public Expr expr { get; set; } = null!;

		// Set by the resolver for Operand.SizeOf only.
		public SizeofKind sizeofKind;
		// A synthesized type operand when the operand names a type.
		public Typespec? sizeofType;

		public override void VisitSubExprs( Action<Expr> visit )
			=> visit( expr );

		public override string Gen( bool doBrace = false )
		{
			if( op == Operand.Parens )
				return expr.Gen().Brace( true );

			if( op == Operand.SizeOf ) {
				if( sizeofKind == SizeofKind.Pack )
					return Format( "sizeof...( {0} )", expr.Gen() );

				if( sizeofKind == SizeofKind.Type && sizeofType != null )
					return Format( "sizeof( {0} )", sizeofType.Gen() );

				return Format( "sizeof( {0} )", expr.Gen() );
			}

			bool divPrecedence = IsDivergentPrecedence;
			bool doBraceExpr = (divPrecedence || expr.IsDivergentPrecedence)
			                && OriginalPrecedenceLevel < expr.OriginalPrecedenceLevel;

			if( op == Operand.Complement
			 && expr.Type is TypespecBasic { kind: TypespecBasic.Kind.Bitwise } ) {
				return Format(
					"static_cast<{0}>( ~{1} )",
					expr.Type.GenType(),
					expr.Gen( doBraceExpr ) ).Brace( doBrace );
			}

			string opFormat = op.GetFormat().Brace( doBrace );

			return Format(
				opFormat,
				expr.Gen( doBraceExpr ) );
		}
	}

	/// sizeof over a type spelled directly (a builtin or a dependent
	/// qualified name that cannot parse as an expression).
	public class SizeofType : Expr
	{
		public Typespec type = null!;

		public override void VisitSubExprs( Action<Expr> visit )
		{ }

		public override string Gen( bool doBrace = false )
			=> Format( "sizeof( {0} )", type.Gen() );
	}

	/// Binary Operation - two operands
	public class BinOp : Expr
	{
		public Expr left  { get; set; } = null!;
		public Expr right { get; set; } = null!;

		public override void VisitSubExprs( Action<Expr> visit )
		{
			visit( left );
			visit( right );
		}

		public override string Gen( bool doBrace = false )
		{
			// Parsed-but-unimplemented operators must never emit placeholder text;
			// ModuleGenerator turns this into a clean diagnostic.
			if( op is Operand.NullCoalesce
			 || op is Operand.NCMemberAccess
			 || op is Operand.NCMemberAccessPtr
			 || op is Operand.MemberAccessPtr
			 || op is Operand.MemberPtrAccessPtr )
				throw new DiagnosticException( new Diagnostic(
					srcPos,
					DiagnosticKind.Error,
					String.Format( "the {0} is not implemented yet",
						op is Operand.NullCoalesce         ? "null-coalescing operator '?:'"
					: op is Operand.MemberAccessPtr
					|| op is Operand.MemberPtrAccessPtr ? "pointer-to-member access"
					:                                    "null-coalescing member access '?.'" ) ) );

			// A untyped-integer compound constant is normally emitted as written: C++
			// evaluates it in the operand types and the value matches the Myll-side fold.
			// When that C++ evaluation would be undefined or produce a different value
			// (shift count out of range, result outside the operand type, mixed
			// signed/unsigned operand classes), the exact folded constant is emitted
			// instead.
			if( TryGetFoldedConstantEmission( out string? folded, doBrace ) )
				return folded!;

			// only look downward
			// myll: a * b | c == d
			// c++: (a * b | c) == d
			// myll: 100 / 60 / 50
			//      eq / binOr / mult
			// c++: 100 / *110* / 50

			bool divPrecedence = IsDivergentPrecedence;
			bool doBraceLeft = (divPrecedence || left.IsDivergentPrecedence)
			                && OriginalPrecedenceLevel < left.OriginalPrecedenceLevel;
			bool doBraceRight = (divPrecedence || right.IsDivergentPrecedence)
			                 && OriginalPrecedenceLevel < right.OriginalPrecedenceLevel;

			bool isBitOp = TryGetBitFamilyType( out string? bitType );
			string opFormat = ( isBitOp ? GetBitOperatorFormat( op ) : null ) ?? op.GetFormat();
			opFormat = opFormat.Brace( doBrace );

			string leftStr  = left.Gen( doBraceLeft );
			string rightStr = right.Gen( doBraceRight );

			IdExpr? memberId = right as IdExpr;

			// A member access always names its right side raw: C++ member lookup
			// finds instance and static members alike, and a qualified name of a
			// template-class member would carry symbolic class arguments that are
			// unknown at the declaration level (`h.x` must not become
			// `h.ns::Holder<T>::x`). Explicitly qualified spellings go through
			// the ScopedExpr path.
			bool isMemberAccess = op is Operand.MemberAccess
			                     or Operand.NCMemberAccess
			                     or Operand.MemberPtrAccess
			                     or Operand.MemberAccessPtr
			                     or Operand.NCMemberAccessPtr
			                     or Operand.MemberPtrAccessPtr;
			if( isMemberAccess && memberId != null )
				rightStr = memberId.idTplArgs.Gen();

			// Dependent member template calls need the `.template` / `->template`
			// disambiguator in the generated C++.
			if( isMemberAccess && memberId != null && memberId.idTplArgs.tplArgs.Count > 0
			 && left.Type?.IsDependentType() == true ) {
				rightStr = "template " + rightStr;
			}

			// Bit-family operators generate bitwise C++. Untyped integer literals must
			// be cast to the bit type; std::byte in particular does not accept naked ints.
			if( isBitOp ) {
				bool isShift = op is Operand.LeftShift or Operand.RightShift;

				// The shift amount stays a normal integer; std::byte shifts accept an
				// integer count.
				if( !isShift && left.Type is TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger } )
					leftStr = BitFamilyCast( bitType!, leftStr );
				if( !isShift && right.Type is TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger } )
					rightStr = BitFamilyCast( bitType!, rightStr );

				// Subtraction and implication use a negated operand. In C++ the built-in
				// unary ~ promotes small unsigned types to int, so we cast back to the bit
				// type to preserve the intended width.
				switch( op ) {
					case Operand.Subtract:
						rightStr = BitFamilyCast( bitType!, Format( "~{0}", rightStr ) );
						break;

					case Operand.Divide:
						leftStr = BitFamilyCast( bitType!, Format( "~{0}", leftStr ) );
						break;

					case Operand.Modulo: {
						// Equivalence is the negation of XOR. Like the other negations,
						// the unary ~ promotes to int, so cast back to preserve the width.
						string xor = Format( "({0} ^ {1})", leftStr, rightStr );
						return BitFamilyCast( bitType!, Format( "~{0}", xor ) ).Brace( doBrace );
					}
				}
			}

			return Format(
				opFormat,
				leftStr,
				rightStr );
		}

		/// <summary>
		/// When the resolved type of this operator is an untyped-integer constant whose
		/// plain C++ emission is undefined or wraps (<c>1 &lt;&lt; 62</c>, <c>1024 * 1024 *
		/// 1024 * 8</c>), <paramref name="folded"/> receives the exact decimal constant to
		/// emit instead.
		/// </summary>
		private bool TryGetFoldedConstantEmission( out string? folded, bool doBrace )
		{
			folded = null;
			if( Type is not TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger, literalValue: { } value } )
				return false;

			// The fold exists only when both operands were untyped integer constants.
			if( left.Type is not TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger, literalValue: { } leftValue } )
				return false;
			if( right.Type is not TypespecBasic { kind: TypespecBasic.Kind.UntypedInteger, literalValue: { } rightValue } )
				return false;

			if( IsFoldedEmissionUnsafe( op, value, leftValue, rightValue ) )
				folded = value.ToString().Brace( doBrace || value.Sign < 0 );

			return folded != null;
		}

		// The C++ type a decimal literal gets: int, then long long, then (clang++/g++
		// extension past long long) unsigned long long. Negative values come from a
		// folded unary minus and are always signed.
		private enum NaturalKind { Int32, Int64, Uint64 }

		private static NaturalKind NaturalOf( BigInteger value )
			=> value >= int.MinValue && value <= int.MaxValue    ? NaturalKind.Int32
			 : value >= long.MinValue && value <= long.MaxValue ? NaturalKind.Int64
			 : value >= 0 && value <= ulong.MaxValue            ? NaturalKind.Uint64
			 :                                                    NaturalKind.Int64;

		private static bool FitsNatural( BigInteger value, NaturalKind kind )
			=> kind == NaturalKind.Int32 ? value >= int.MinValue && value <= int.MaxValue
			 : kind == NaturalKind.Int64 ? value >= long.MinValue && value <= long.MaxValue
			 : value >= 0 && value <= ulong.MaxValue;

		private static bool IsSignedNatural( NaturalKind kind )
			=> kind != NaturalKind.Uint64;

		private static NaturalKind WiderNatural( NaturalKind a, NaturalKind b )
			=> a == NaturalKind.Uint64 || b == NaturalKind.Uint64 ? NaturalKind.Uint64
			 : a == NaturalKind.Int64 || b == NaturalKind.Int64 ? NaturalKind.Int64
			 :                                                       NaturalKind.Int32;

		private static bool IsFoldedEmissionUnsafe(
			Operand op,
			BigInteger value,     // folded result of this operator
			BigInteger leftValue, // folded left operand
			BigInteger rightValue ) // folded right operand
		{
			NaturalKind leftNatural  = NaturalOf( leftValue );
			NaturalKind rightNatural = NaturalOf( rightValue );

			if( op is Operand.LeftShift or Operand.RightShift ) {
				// Shift counts are bounded by the width of the left operand's type.
				int width = leftNatural == NaturalKind.Int32 ? 32 : 64;
				if( rightValue.Sign < 0 || rightValue >= width )
					return true;
				// Negative left operands are not worth reasoning about, and C++20 left
				// shifts wrap rather than saturate when the result leaves the type.
				return leftValue.Sign < 0 || !FitsNatural( value, leftNatural );
			}

			// Mixed signed/unsigned operand classes convert the signed side by
			// wrap-around in C++; anything else needs the result to stay in the
			// common operand type.
			return IsSignedNatural( leftNatural ) != IsSignedNatural( rightNatural )
				|| !FitsNatural( value, WiderNatural( leftNatural, rightNatural ) );
		}

		private static string? GetBitOperatorFormat( Operand op )
		{
			return op switch {
				Operand.Add              => "{0} | {1}",
				Operand.Multiply         => "{0} & {1}",
				Operand.Subtract         => "{0} & {1}",
				Operand.Divide           => "{0} | {1}",
				Operand.BitAnd           => "{0} & {1}",
				Operand.BitOr            => "{0} | {1}",
				Operand.BitXor           => "{0} ^ {1}",
				_                        => null,
			};
		}

		/// <summary>
		/// Casts a value to the bit-family type. For <c>std::byte</c> this uses C++17
		/// brace-init (<c>std::byte{ n }</c>); otherwise it falls back to
		/// <c>static_cast&lt;T&gt;( n )</c>.
		/// </summary>
		private static string BitFamilyCast( string bitType, string expr )
		{
			if( bitType == "std::byte" )
				return Format( "std::byte{{{0}}}", expr );

			return Format( "static_cast<{0}>( {1} )", bitType, expr );
		}

		private bool TryGetBitFamilyType( out string? bitType )
		{
			bitType = null;

			if( IsBitFamilyOperand( left ) ) {
				bitType = left.Type!.GenType();
				return true;
			}

			if( IsBitFamilyOperand( right ) ) {
				bitType = right.Type!.GenType();
				return true;
			}

			return false;
		}

		private static bool IsBitFamilyOperand( Expr e )
			=> e.Type is TypespecBasic { kind: TypespecBasic.Kind.Bitwise or TypespecBasic.Kind.Byte }
			 && ( e.Type.ptrs == null || e.Type.ptrs.Count == 0 );
	}

	/// Ternary Operation - three operands, currently only: if ? then : else
	public class TernOp : Expr
	{
		public Expr left  { get; set; } = null!;
		public Expr mid   { get; set; } = null!;
		public Expr right { get; set; } = null!;

		public override void VisitSubExprs( Action<Expr> visit )
		{
			visit( left );
			visit( mid );
			visit( right );
		}

		public override string Gen( bool doBrace = false )
		{
			bool divPrecedence = IsDivergentPrecedence;
			bool doBraceLeft = (divPrecedence || left.IsDivergentPrecedence)
			                && OriginalPrecedenceLevel < left.OriginalPrecedenceLevel;
			bool doBraceMid = (divPrecedence || mid.IsDivergentPrecedence)
			               && OriginalPrecedenceLevel < mid.OriginalPrecedenceLevel;
			bool doBraceRight = (divPrecedence || right.IsDivergentPrecedence)
			                 && OriginalPrecedenceLevel < right.OriginalPrecedenceLevel;

			string opFormat = "{0} ? {1} : {2}".Brace( doBrace );

			return Format(
				opFormat,
				left.Gen( doBraceLeft ),
				mid.Gen( doBraceMid ),
				right.Gen( doBraceRight ) );
		}
	}

	public class Lambda : Expr
	{
		public Func func = null!;

		/// <summary>
		/// The dialect that supplies the default capture specifiers. Set from the module
		/// context during visiting; falls back to <see cref="Dialect.Default"/> when not set.
		/// </summary>
		public Dialect Dialect { get; set; } = Dialect.Default;

		public override string Gen( bool doBrace = false )
		{
			// TODO capture and template
			string capture    = Dialect.CaptureDefault( func.kind );
			string paramString = func.paras
				.Select( p => p.Gen() )
				.Join( ", " );

			if( func.body == null )
				throw new DiagnosticException( new Diagnostic(
					func.srcPos,
					DiagnosticKind.Error,
					"Lambda must have a body" ) );

			SourceLines body        = func.body.GenWithoutCurly( 1 );
			bool         shortLambda = body.Count <= 1;
			if( shortLambda )
				return Format(
					"{0}({1}) {{ {2} }}",
					capture,
					paramString,
					body.Join( "\n" ).TrimStart() ).Brace( doBrace );
			else
				return Format(
					"{0}({1}) {{\n{2}\n}}",
					capture,
					paramString,
					body.Join( "\n" ) ).Brace( doBrace );
		}
	}

	public class ScopedExpr : Expr
	{
		public List<IdTplArgs> idTpls = null!;

		// Set by NameResolver.Apply() once names have been resolved.
		public Decl? resolvedDecl;

		public override string Gen( bool doBrace = false )
		{
			// Function templates without explicit template arguments are emitted as written.
			// Let C++ deduce the template arguments; Myll's own deduction for external
			// forward declarations may produce parameter names such as std::sort<Iter, Compare>.
			bool isUninstantiatedFunctionTemplate = resolvedDecl is Func func
				&& func.TplParams.Count > 0;

			if( resolvedDecl != null
			 && resolvedDecl.name != "<builtin>"
			 && idTpls.TrueForAll( it => it.tplArgs.Count == 0 )
			 && !isUninstantiatedFunctionTemplate ) {
				return resolvedDecl.FullyQualifiedName.Brace( doBrace );
			}

			string ret = idTpls
				.Select( s => s.Gen() )
				.Join( "::" );

			return ret.Brace( doBrace );
		}
	}

	/*
	 	The replacement must happen before Gen()
	 	Happens along with the generation of the symbols, so SKIP for later as well

		This Code:
			func tryget(int, int&) {...}
			tryget( c, _ ); // we don't care about 2nd param
		Needs to Gen this:
	 		[[maybe_unused]]
	 		int temp_4711; // non colliding name, up and down the line
	 		tryget( c, temp_4711 );

	 	Assignment case:
	 		std::ignore = func_with_nodiscard();

		Pointer:
			func ptr(T*) called as ptr( _ ) will transform to ptr( nullptr )
			or maybe not, this is only for out-parameters???

		Problems:
			Overloaded Functions, which to call? cast the _ like: call( (int)_ )
			This should fail: var int a = _;
	*/
	public class IdExpr : Expr
	{
		public IdTplArgs idTplArgs = null!;

		// Set by NameResolver.Apply() once names have been resolved.
		public Decl? resolvedDecl;

		public override string Gen( bool doBrace = false )
		{
			if( op.In( Operand.WildId, Operand.DiscardId ) )
				throw new Exception( "These should have already been replaced by now" );

			// TODO solve that properly via Operand.SpecialId during creation
			if( idTplArgs.id == "self" && idTplArgs.tplArgs.IsEmpty() )
				return "(*this)";
			else if( idTplArgs.id == "null" && idTplArgs.tplArgs.IsEmpty() )
				return "nullptr";

			// Prefer the resolved declaration. Locals and instance members stay
			// unqualified; everything else gets a qualified name so we do not depend
			// on C++ unqualified lookup or using-directives.
			if( resolvedDecl != null && resolvedDecl.name != "<builtin>" ) {
				string name = EmitReferenceName( resolvedDecl );

				if( idTplArgs.tplArgs.Count > 0 ) {
					name += "<" + idTplArgs.tplArgs
						.Select( t => t.Gen() )
						.Join( ", " ) + ">";
				}

				return name.Brace( doBrace );
			}

			return idTplArgs.Gen().Brace( doBrace );
		}

		private static string EmitReferenceName( Decl decl )
		{
			// Locals and instance members are emitted raw: C++ unqualified lookup
			// finds them in their own scope/class.
			if( decl.IsLocal )
				return decl.name;

			if( decl.IsInStruct && !decl.IsStatic )
				return decl.name;

			return decl.scope != null
				? decl.ReferenceName
				: decl.name;
		}
	}

	// Synopsis:
	//  obj.myMethod<int> (arg1, arg2)
	// ^    UnOp.expr    ^  funcCall  ^
	public class FuncCallExpr : UnOp
	{
		public FuncCall funcCall = null!;

		public override void VisitSubExprs( Action<Expr> visit )
		{
			base.VisitSubExprs( visit );
			foreach( Arg arg in funcCall.args )
				visit( arg.expr );
		}

		public override string Gen( bool doBrace = false )
		{
			string ret = expr.Gen() + funcCall.Gen();
			return ret.Brace( doBrace );
		}
	}

	public class CastExpr : UnOp
	{
		public Typespec type = null!;

		public override string Gen( bool doBrace = false )
		{
			// (forward) over a pack parameter forwards the whole pack:
			// `std::forward<Args>( args )`. The expansion suffix (`...`) is
			// appended by the surrounding argument position, so there is
			// exactly one expansion point.
			if( op == Operand.ForwardCast
			 && expr.Type is TypespecNested { resolvedDecl: TplParamDecl { isPack: true } pack } )
				return Format( "std::forward<{0}>( {1} )", pack.name, expr.Gen() ).Brace( doBrace );

			// Casting a float literal to another float size can be emitted as the
			// appropriately suffixed literal instead of `static_cast<f64>( 9.15f )`.
			if( type is TypespecBasic basic
			 && basic.kind == TypespecBasic.Kind.Float
			 && ( type.ptrs == null || type.ptrs.Count == 0 )
			 && expr is Literal lit
			 && Literal.IsFloatLiteral( lit.text ) ) {
				string suffix = basic.size switch {
					4  => "f",
					8  => "",
					16 => "L",
					_  => "f",
				};

				// f16 has no standard C++ literal suffix, so keep the cast for that case.
				if( basic.size != 2 )
					return ( lit.text + suffix ).Brace( doBrace );
			}

			// C++17 relaxed enum-class initialization: std::byte{ n } is the idiomatic
			// way to convert a numeric value to std::byte.
			if( type is TypespecBasic { kind: TypespecBasic.Kind.Byte }
			 && ( type.ptrs == null || type.ptrs.Count == 0 ) ) {
				return Format( "std::byte{{{0}}}", expr.Gen() ).Brace( doBrace );
			}

			string format = op switch {
				Operand.CopyCast        => "{1}( {0} )",
				Operand.MoveCast        => "{1}( {0} )",
				Operand.ForwardCast     => "{1}( {0} )",
				Operand.AddCVCast       => "static_cast<{1}<decltype( {0} )>>( {0} )",
				Operand.RemoveCVCast    => "const_cast<{1}<decltype( {0} )>>( {0} )",
				Operand.StaticCast      => "static_cast<{1}>( {0} )",
				Operand.DynamicCast     => "dynamic_cast<{1}>( {0} )",
				Operand.ConstCast       => "const_cast<{1}>( {0} )",
				Operand.BitCast         => "std::bit_cast<{1}>( {0} )",
				Operand.ReinterpretCast => "reinterpret_cast<{1}>( {0} )",
				_                       => throw new DiagnosticException( new Diagnostic(
					srcPos,
					DiagnosticKind.Error,
					Format( "Invalid cast of {0} to {1}", expr?.Gen() ?? "", type.Gen() ) ) ),
			};
			string
				exprText = expr.Gen(),
				typeText = type.Gen();

			string ret = Format( format, exprText, typeText );
			return ret.Brace( doBrace );
		}
	}

	public class NewExpr : Expr
	{
		public Typespec type = null!;
		public FuncCall funcCall = null!;

		public override void VisitSubExprs( Action<Expr> visit )
		{
			foreach( Arg arg in funcCall.args )
				visit( arg.expr );
		}

		/// <summary>
		/// The dialect that supplies smart-pointer make templates. Set from the module
		/// context during visiting; falls back to <see cref="Dialect.Default"/> when not set.
		/// </summary>
		public Dialect Dialect { get; set; } = Myll.Core.Dialect.Default;

		public override string Gen( bool doBrace = false )
		{
			string      ret;
			Pointer?    ptr = type.ptrs?.LastOrDefault(); // needs to be a variable to keep it accessible
			List<Pointer> savedPtrs = type.ptrs ?? new();

			if( ptr?.kind == Pointer.Kind.RawPtr ) {
				// `new` already returns a raw pointer, so the outermost raw pointer
				// is consumed by the allocation rather than being part of the allocated type.
				type.ptrs = savedPtrs.Take( savedPtrs.Count - 1 ).ToList();
				string innerType = type.Gen();
				type.ptrs = savedPtrs;

				ret = Format( "new {0}{1}", innerType, funcCall.Gen() );
			}
			else if( ptr != null && ptr.kind.Between( Pointer.Kind.SmartPtr_Begin, Pointer.Kind.SmartPtr_End ) ) {
				if( ptr.kind == Pointer.Kind.Weak || ptr.kind == Pointer.Kind.WeakArray )
					throw new DiagnosticException( new Diagnostic(
						srcPos,
						DiagnosticKind.Error,
						"weak_ptr can not be new'ed" ) );

				string ptrFmt = Dialect.GetPointerMakeTemplate( ptr.kind );

				// remove the outermost smart pointer from the type without mutating the AST
				type.ptrs = savedPtrs.Take( savedPtrs.Count - 1 ).ToList();
				string innerType = type.Gen();
				type.ptrs = savedPtrs;

				string args = ptr.kind switch {
					Pointer.Kind.Unique      => funcCall.args.Select( a => a.Gen() ).Join( ", " ),
					Pointer.Kind.Shared      => funcCall.args.Select( a => a.Gen() ).Join( ", " ),
					Pointer.Kind.UniqueArray => ptr.expr?.Gen() ?? "",
					Pointer.Kind.SharedArray => ptr.expr?.Gen() ?? "",
					_                        => throw new DiagnosticException( new Diagnostic(
						srcPos,
						DiagnosticKind.Error,
						"weak_ptr can not be new'ed" ) ),
				};

				ret = Format( ptrFmt, innerType, args );
			}
			else {
				// bare types and raw arrays are used literally after `new`
				ret = Format( "new {0}{1}", type.Gen(), funcCall.Gen() );
			}
			return ret.Brace( doBrace );
		}
	}

	public class InitListExpr : Expr
	{
		public List<Arg> args = new();

		public override void VisitSubExprs( Action<Expr> visit )
		{
			foreach( Arg arg in args )
				visit( arg.expr );
		}

		public override string Gen( bool doBrace = false )
		{
			string ret = args.Count == 0
				? "{}"
				: Format(
					"{{ {0} }}",
					args
						.Select( a => a.Gen() )
						.Join( ", " ) );
			return ret.Brace( doBrace );
		}
	}

	public class SelfExpr : Expr
	{
		public override string Gen( bool doBrace = false )
		{
			return "(*this)".Brace( doBrace );
		}
	}

	public class ThisExpr : Expr
	{
		public override string Gen( bool doBrace = false )
		{
			return "this".Brace( doBrace );
		}
	}

	// TODO
	public class Literal : Expr
	{
		public string text = null!;

		public override string Gen( bool doBrace = false )
		{
			// Myll float literals are untyped and default to f32. Append 'f' in the
			// generated C++ so that `1.0` becomes a float literal, not a double.
			if( IsFloatLiteral( text ) && !text.EndsWith( "f" ) && !text.EndsWith( "F" ) )
				return text + "f";

			return text; //.Brace( doBrace )
		}

		internal static bool IsFloatLiteral( string t )
		{
			if( string.IsNullOrEmpty( t ) )
				return false;

			if( t == "null" || t == "true" || t == "false" )
				return false;

			if( t[0] == '"' || t[0] == '\'' )
				return false;

			if( !char.IsDigit( t[0] ) && t[0] != '.' )
				return false;

			if( t.Contains( '.' ) )
				return true;

			bool isHex = t.StartsWith( "0x", StringComparison.OrdinalIgnoreCase );
			return !isHex && ( t.Contains( 'e' ) || t.Contains( 'E' ) );
		}
	}
}

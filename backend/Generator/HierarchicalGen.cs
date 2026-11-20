using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Myll.Core;
using Myll.Resolver;

namespace Myll.Generator
{
	using static String;
	using static StmtFormatting;

	using ISourceLines      = IEnumerable<SourceLine>;
	using AccessSourceLines  = List<(Access access, SourceLines gen)>;
	using IAccessSourceLines = IEnumerable<(Access access, SourceLines gen)>;

	[Flags]
	public enum GenerateAt
	{
		Nowhere    = 0,
		Decl       = 1 << 0,
		Impl       = 1 << 1,
		Everywhere = Decl | Impl,
	}

	internal class PPPSourceLines
	{
		public readonly SourceLines
			priv = new(),
			prot = new(),
			pub  = new();

		public SourceLines Target( Access access )
			=> access switch {
				Access.Private   => priv,
				Access.Protected => prot,
				_                => pub,
			};
	}

	/// <summary>
	/// Declarations that must keep source order (nested classes etc.), grouped into
	/// runs per access level that are emitted in arrival order with an access
	/// specifier at each change. Unlike <see cref="PPPSourceLines"/>, this never
	/// reorders relative to the source.
	/// </summary>
	internal class OrderedAccessSourceLines
	{
		public readonly AccessSourceLines runs = new();

		public SourceLines Target( Access access )
		{
			SourceLines lines = new();
			runs.Add( (access, lines) );
			return lines;
		}
	}

	internal static class Extensions
	{
		internal static IAccessSourceLines Concat( this IAccessSourceLines self, PPPSourceLines pppSourceLines )
			=> self.Concat(
				new AccessSourceLines {
					(Access.Private,   pppSourceLines.priv),
					(Access.Protected, pppSourceLines.prot),
					(Access.Public,    pppSourceLines.pub),
				} );
	}

	/**
		HierarchicalGen

		Structure of output (using abbreviations: ppp = private, protected, public):

			ppp grouped	proto: early (hierarcs) and late (funcs)
			ppp ordered	types/alias

			static:
				ppp ordered	fieldList
				ppp grouped	accessors
				ppp grouped	operators
				ppp grouped	methods

			ppp ordered	fieldList
			ppp grouped	ctors
			ppp one		dtor
			ppp grouped	accessors
			ppp grouped	operators
			ppp grouped	methods
	*/
	public class HierarchicalGen
	{
		/// Fields are special, they can not be grouped by ppp or sorted
		private readonly AccessSourceLines
			constexprDecl   = new(),
			staticFieldDecl = new(),
			staticFieldImpl = new(),
			fieldDecl       = new(),
			fieldImpl       = new();

		// Super memory inefficient but I don't care for the moment
		private readonly PPPSourceLines
			protoEarly         = new(),
			protoLate          = new(),
			hierarchicalImpl   = new(),
			staticAccessorDecl = new(),
			staticAccessorImpl = new(),
			staticMethodDecl   = new(),
			staticMethodImpl   = new(),
			ctorDecl           = new(),
			ctorImpl           = new(),
			dtorDecl           = new(), // you can only have one DTor,
			dtorImpl           = new(), // but this makes it simpler to generate the code
			accessorDecl       = new(),
			accessorImpl       = new(),
			operatorDecl       = new(),
			operatorImpl       = new(),
			methodDecl         = new(),
			methodImpl         = new();

		// nested hierarchicals keep source order; only the child reorder of the
		// StructuralOrderTransformer may change it
		private readonly OrderedAccessSourceLines hierarchicalDecl = new();

		/// <summary>
		/// Member specializations of one class: C++ rejects them in-class, so
		/// they are collected here and emitted out-of-line right after the class
		/// body closes.
		/// </summary>
		private readonly List<SourceLines> methodSpecDecls = new();

		private readonly Access defaultAccess;

		private readonly Hierarchical hierarchical;

		private readonly IReadOnlyDictionary<string, IReadOnlyList<RawImport>>? moduleRawImports;
		private readonly IReadOnlySet<string>?                                  prototypeModules;

		private readonly HashSet<string> namespaceUsingNames       = new();
		private readonly HashSet<string> namespaceAliasTargetNames = new();

		/// <summary>
		/// Module-scope namespace usings that must be emitted in the .cpp instead of the header
		/// (when the dialect is Contained) plus any structural-scope namespace usings (always).
		/// </summary>
		private readonly List<string> cppOnlyNamespaceUsings = new();

		private readonly ModuleContext? context;
		private Dialect Dialect => context?.Dialect ?? Dialect.Default;

		public List<Diagnostic> Diagnostics { get; } = new();

		private bool IsEntryPointForModule( Func obj )
			=> obj.name == "main"
			&& !obj.IsInStruct
			// The program entry point must live at module scope: a `main`
			// inside a namespace is just a function named main.
			&& obj.scope?.parent?.decl is GlobalNamespace
			&& context?.IsMainModule == true
			&& (obj.kind == Func.Kind.Function || obj.kind == Func.Kind.Procedure);

		// A plausible mistake deserves a heads-up: the user namespaced their
		// app and left `main` inside the namespace. It is not an error
		// (the name is legal), but the intent was probably an entry point.
		private bool IsNamespacedMain( Func obj )
			=> obj.name == "main"
			&& !obj.IsInStruct
			&& context?.IsMainModule == true
			&& obj.scope?.parent?.decl is not GlobalNamespace
			&& (obj.kind == Func.Kind.Function || obj.kind == Func.Kind.Procedure);

		private static bool IsStdSpanType( TypespecNested nested )
		{
			if( nested.idTpls.Count != 2 )
				return false;
			if( nested.idTpls[0].id != "std" )
				return false;
			if( nested.idTpls[1].id != "span" )
				return false;
			return nested.idTpls[1].tplArgs.Count == 1;
		}

		private bool TryGetSpanMainInfo( Func obj, out string argvType, out string argName, out string localType )
		{
			argvType = "";
			argName  = "";
			localType = "";

			if( obj.paras.Count != 1 )
				return false;

			Param param = obj.paras[0];
			if( param.type is not TypespecNested nested )
				return false;
			if( !IsStdSpanType( nested ) )
				return false;

			if( nested.idTpls[1].tplArgs[0].typespec is not Typespec element
			 || element.ptrs == null
			 || element.ptrs.Count != 1
			 || element.ptrs[0].kind != Pointer.Kind.PtrToAry )
				return false;

			if( element is not TypespecBasic basic
			 || basic.kind != TypespecBasic.Kind.Char
			 || basic.size != 1 )
				return false;

			bool isConst = (basic.qual & Qualifier.Const) != 0
			            || (element.ptrs[0].qual & Qualifier.Const) != 0;

			argvType  = isConst ? "const char*" : "char*";
			argName   = param.name ?? "args";
			localType = "std::span<" + element.Gen() + ">";
			return true;
		}

		/// <summary>
		/// Stamps the declaration's source position onto the line at <paramref name="index"/>
		/// (the declaration's first emitted line). <see cref="SourceMapGenerator.Apply"/> turns
		/// the stamp into a <c>#line</c> directive placed before the line, sharing one counter
		/// with the automatic statement mapping. Shared buckets accumulate multiple
		/// declarations, so callers capture the index before adding their lines.
		/// </summary>
		private void MarkDeclSourceMap( SourceLines target, Decl decl, int index )
		{
			if( context?.SourceMap.Decl != true )
				return;

			SrcPos? pos = decl.srcPos;
			if( pos == null || index < 0 || index >= target.Count )
				return;

			target[index] = target[index].WithSrcPos( pos );
		}

		/// <summary>
		/// Returns a copy of <paramref name="type"/> without the const qualifier
		/// (for emission only - the resolver keeps the const-qualified original).
		/// </summary>
		private static Typespec StripConstQualifier( Typespec type )
		{
			Typespec stripped = type.Clone();
			stripped.qual &= ~Qualifier.Const;
			return stripped;
		}

		private int LevelDecl { get; }
		private int LevelImpl { get; }

		private string IndentDecl   => IndentString.Repeat( LevelDecl );
		private string IndentImpl   => IndentString.Repeat( LevelImpl );
		private string DeIndentDecl => IndentString.Repeat( LevelDecl - 1 );
		private string DeIndentImpl => IndentString.Repeat( LevelImpl - 1 );

		public HierarchicalGen(
			Hierarchical                                           obj,
			int                                                    levelDecl,
			int                                                    levelImpl,
			IReadOnlyDictionary<string, IReadOnlyList<RawImport>>? moduleRawImports = null,
			IReadOnlySet<string>?                                  prototypeModules = null,
			ModuleContext?                                         context = null )
		{
			hierarchical          = obj; // this is 'myself'
			LevelDecl             = levelDecl;
			LevelImpl             = levelImpl;
			this.moduleRawImports = moduleRawImports;
			this.prototypeModules = prototypeModules;
			this.context          = context;

			defaultAccess = obj.defaultAccess;
		}

		private bool IsModuleScope     => hierarchical is GlobalNamespace;
		private bool IsStructuralScope => hierarchical is Structural;

		public ISourceLines GenDeclGlobal()
		{
			// throw if not global
			GlobalNamespace globalNS = (GlobalNamespace) hierarchical;
			ISet<string> implicitImports = new HashSet<string>( StdBuiltins.ImplicitStdImports );

			SourceLines includes = new();
			HashSet<string> seen = new();

			void AddRawImport( RawImport raw )
			{
				string include = raw.kind == RawImportKind.System
					? Format( "#include <{0}>", raw.path )
					: Format( "#include \"{0}\"", raw.path );

				if( seen.Add( include ) )
					includes.Add( include );
			}

			void AddModuleRawImports( string moduleName )
			{
				if( moduleRawImports == null )
					return;
				if( !moduleRawImports.TryGetValue( moduleName, out IReadOnlyList<RawImport>? raws ) )
					return;
				foreach( RawImport raw in raws )
					AddRawImport( raw );
			}

			void AddGeneratedModuleInclude( string moduleName )
			{
				string include = Format( "#include \"{0}.hpp\"", moduleName );

				if( seen.Add( include ) )
					includes.Add( include );
			}

			void AddModuleIncludes( string moduleName )
			{
				if( prototypeModules != null && prototypeModules.Contains( moduleName ) )
					AddModuleRawImports( moduleName );
				else
					AddGeneratedModuleInclude( moduleName );
			}

			// Implicit standard imports in a fixed, stable order.
			foreach( string imp in StdBuiltins.ImplicitStdImports ) {
				if( imp == globalNS.module )
					continue;

				bool hasModule =
					( moduleRawImports != null && moduleRawImports.ContainsKey( imp ) )
				 || ( prototypeModules != null && prototypeModules.Contains( imp ) );

				if( !hasModule ) {
					Diagnostics.Add( new Diagnostic(
						null,
						DiagnosticKind.Error,
						Format( "Implicit standard module '{0}' is not part of the compilation.", imp ) ) );
					continue;
				}

				AddModuleIncludes( imp );
			}

			// User imports in source order (raw imports and generated includes for imported modules).
			foreach( ImportSpec spec in globalNS.imports ) {
				switch( spec ) {
				case NamedImportSpec named:
					if( named.name == globalNS.module )
						continue;
					if( implicitImports.Contains( named.name ) )
						continue; // already emitted above
					AddModuleIncludes( named.name );
					break;

				case RawImportSpec rawSpec:
					AddRawImport( rawSpec.raw );
					break;
				}
			}

			ISourceLines declList = GenDecl();
			ISourceLines decl = new SourceLines { PragmaOnce }
				.Concat( includes )
				.Concat( declList );

			return decl;
		}

		private static void CollectNamespaceNames( Hierarchical hier, ISet<string> names )
		{
			foreach( Decl child in hier.children ) {
				if( child is Namespace ns ) {
					names.Add( ns.FullyQualifiedName );
					CollectNamespaceNames( ns, names );
				}
			}
		}

		// TODO: convert to ISourceLines if too slow
		private SourceLines GenDecl()
		{
			Access curAccess    = defaultAccess;
			string accessIndent = DeIndentDecl;

			SourceLines ret = new();

			// The fully qualified names of all namespaces this gen's scope defines,
			// collected from the AST: nested namespaces register on nested gens, so
			// an accumulated set would be split across instances.
			HashSet<string> definedNamespaces = new();
			CollectNamespaceNames( hierarchical, definedNamespaces );

			foreach( string ns in namespaceAliasTargetNames
				.Where( n => definedNamespaces.Contains( n ) )
				.OrderBy( n => n ) ) {
				ret.Add( Format( "{0}namespace {1} {{}}", IndentDecl, ns ) );
			}

			if( Dialect.GlobalUsingNS == GlobalUsingNSMode.Leaky
			 && namespaceUsingNames.Count > 0 ) {
				foreach( string ns in namespaceUsingNames
					.Where( n => definedNamespaces.Contains( n ) )
					.OrderBy( n => n ) ) {
					ret.Add( Format( "{0}namespace {1} {{}}", IndentDecl, ns ) );
				}
			}

			// Same-file namespaces referenced by contained usings also need a forward
			// declaration before their qualified use in the header.
			foreach( string ns in cppOnlyNamespaceUsings
				.Where( n => definedNamespaces.Contains( n ) )
				.OrderBy( n => n ) ) {
				ret.Add( Format( "{0}namespace {1} {{}}", IndentDecl, ns ) );
			}

			IAccessSourceLines
				listDecl = new AccessSourceLines()
					.Concat( protoEarly )
					.Concat( constexprDecl )
					.Concat( hierarchicalDecl.runs )
					.Concat( staticFieldDecl )
					.Concat( staticAccessorDecl )
					.Concat( staticMethodDecl )
					.Concat( fieldDecl )
					.Concat( protoLate )
					.Concat( ctorDecl )
					.Concat( dtorDecl )
					.Concat( accessorDecl )
					.Concat( operatorDecl )
					.Concat( methodDecl );

			foreach( (Access access, SourceLines gen) in listDecl ) {
				if( gen.Count == 0 )
					continue;

				if( access != curAccess )
					ret.Add( Format( AccessFormat[access], accessIndent ) );

				curAccess = access;

				ret.AddRange( gen );
			}

			return ret;
		}

		public ISourceLines? GenImplGlobal()
		{
			SourceLines implList = GenImpl();
			if( implList.Count != 0 ) {
				GlobalNamespace globalNS = (GlobalNamespace) hierarchical;
				ISourceLines        impl     = implList.Prepend( Format( "#include \"{0}.hpp\"", globalNS.module ) );
				return impl;
			}
			else {
				return null; // do not generate file
			}
		}

		// TODO: convert to ISourceLines if too slow
		private SourceLines GenImpl()
		{
			SourceLines ret = new();
			IAccessSourceLines
				listImpl = new AccessSourceLines()
					.Concat( hierarchicalImpl )
					.Concat( staticFieldImpl )
					.Concat( staticAccessorImpl )
					.Concat( staticMethodImpl )
					.Concat( fieldImpl )
					.Concat( ctorImpl )
					.Concat( dtorImpl )
					.Concat( accessorImpl )
					.Concat( operatorImpl )
					.Concat( methodImpl );

			foreach( (Access access, SourceLines gen) in listImpl ) {
				if( gen.Count == 0 )
					continue;

				ret.AddRange( gen );
			}

			return ret;
		}

		// Those need to be kept in adding order
		public void AddEntry( EnumEntry obj )
		{
			string        indent     = IndentDecl;
			string        name       = obj.name;
			AccessSourceLines targetDecl = obj.IsStatic ? staticFieldDecl : fieldDecl;
			SourceLines ret = new() {
				Format(
					EntryFormat[0],
					indent,
					name,
					obj.value != null ? EntryFormat[1] + obj.value.Gen() : "" )
			};
			MarkDeclSourceMap( ret, obj, 0 );
			targetDecl.Add( (obj.access, ret) );
		}

		public void AddUsing( UsingDecl obj )
		{
			string indent = IndentDecl;

			string ret = Format(
				UsingFormat[obj.IsNamespaceUsing ? 1 : 0],
				indent,
				obj.type.Gen() );

			if( obj.IsNamespaceUsing ) {
				bool emitInCppOnly = IsStructuralScope
				                  || ( IsModuleScope && Dialect.GlobalUsingNS == GlobalUsingNSMode.Contained );

				if( emitInCppOnly ) {
					string nsName = obj.type.Gen();
					if( !cppOnlyNamespaceUsings.Contains( nsName ) )
						cppOnlyNamespaceUsings.Add( nsName );
					return;
				}

				namespaceUsingNames.Add( obj.type.Gen() );
			}

			protoEarly.Target( obj.access ).Add( ret );
		}

		public void AddAlias( AliasDecl obj )
		{
			// Rejected specializations are consumed: the diagnostic already
			// failed the compilation.
			if( obj.SpecInfo != null && ReferenceEquals( obj.SpecInfo.Primary, obj ) )
				return;

			string indent = IndentDecl;

			string targetName;
			if( obj.IsNamespaceAlias ) {
				targetName = obj.type.Gen();
				namespaceAliasTargetNames.Add( targetName );
			}
			else {
				targetName = obj.type.Gen();
			}

			var target = protoEarly.Target( obj.access );

			if( obj.TplParams.Count > 0 ) {
				target.Add( Format(
					"{0}template <{1}>",
					indent,
					GenTemplateParameterListBare( obj.TplParams ) ) );
			}

			target.Add( Format(
				AliasFormat[obj.IsNamespaceAlias ? 1 : 0],
				indent,
				obj.name,
				targetName ) );
		}

		private string GenTemplateParameter( TplParam p )
		{
			if( p.kind == TplParamKind.NonType && p.type != null ) {
				// non-type defaults: int N = 5
				return p.defaultArg?.lit != null
					? Format( "{0} = {1}", p.type.Gen( p.name ), p.defaultArg.lit.Gen() )
					: p.type.Gen( p.name );
			}

			// type defaults: typename T = int
			return p.defaultArg != null && p.defaultArg.typespec != null
				? Format( "{0} {1} = {2}", TemplateTypeParameterKeyword, p.name, p.defaultArg.typespec.Gen() )
				: p.isPack
				? Format( "{0}... {1}", TemplateTypeParameterKeyword, p.name )
				: Format( "{0} {1}", TemplateTypeParameterKeyword, p.name );
		}

		private string GenTemplateParameterList( IReadOnlyList<TplParam> parameters )
			=> parameters.Select( GenTemplateParameter ).Join( ", " );

		// Forward declarations spell their parameters bare (defaults live on the
		// definition: C++ rejects redefining a default across declarations).
		private string GenTemplateParameterListBare( IReadOnlyList<TplParam> parameters )
			=> parameters.Select( p => p.kind == TplParamKind.NonType && p.type != null
					? p.type.Gen( p.name )
					: p.isPack
						? Format( "{0}... {1}", TemplateTypeParameterKeyword, p.name )
						: Format( "{0} {1}", TemplateTypeParameterKeyword, p.name ) )
				.Join( ", " );

		// Those need to be kept in adding order
		/// <summary>
		/// Emits a variable template specialization: `template<> inline constexpr T pi<int> = 3;`
		/// for a full specialization, or `template<typename T> inline constexpr T q<T, 5> = ...;`
		/// for a partial one (the unbound parameters become the specialization's own).
		/// Runtime (non-constexpr) module-scope specializations are inline variables:
		/// the declaration/definition split used for non-template runtime variables
		/// does not exist for specializations (C++ rejects re-defining one), and a
		/// non-inline definition in a header would collide across translation units.
		/// </summary>
		private void EmitVarSpecialization( VarDecl obj )
		{
			if( obj.IsInStruct ) {
				EmitMemberVarSpec( obj );
				return;
			}

			Decl.SpecData info = obj.SpecInfo!;

			string tplPrefix = info.IsFull
				? Format( "{0}template<> ", IndentDecl )
				: Format( "{0}template <{1}> ", IndentDecl, GenTemplateParameterList( obj.TplParams ) );

			string args = info.Args
				.Select( a => a.Gen() )
				.Join( ", " );
			string nameDecl = Format( "{0}<{1}>", obj.name, args );

			bool isConstType   = ( obj.type.qual & Qualifier.Const ) != 0;
			bool isInsideStruct = obj.IsInStruct;
			bool isStatic       = obj.IsStatic;

			// A const specialization is a constexpr entity like its primary
			bool isCompileTime = isConstType;

			Typespec emitType = ( isCompileTime && isConstType )
				? StripConstQualifier( obj.type )
				: obj.type;

			string initStr = obj.init != null
				? Format( " = {0}", obj.init.Gen() )
				: Format( " {0}", VarEmptyInitFormat );

			SourceLines ret = new();
			ret.Add( Format(
				"{0}{1}{2}{3}{4}{5};",
				tplPrefix,
				isStatic && isInsideStruct ? "static " : "",
				isCompileTime || !isInsideStruct ? "inline " : "",
				isCompileTime ? VarFormat[4] : "",
				emitType.Gen( nameDecl ),
				initStr ) );
			MarkDeclSourceMap( ret, obj, 0 );

			AccessSourceLines target = ( isCompileTime && !isInsideStruct )
				? constexprDecl
				: ( isStatic ? staticFieldDecl : fieldDecl );
			target.Add( (obj.access, ret) );
		}

		public void AddVar( VarDecl obj )
		{
			if( obj.SpecInfo != null ) {
				EmitVarSpecialization( obj );
				return;
			}

			// Dependent nested types emit 'typename ' from TypespecNested.GenType().
			// The VarFormat typename slot is intentionally left empty here to avoid
			// a duplicate prefix.
			bool needsTypename = false;

bool isInsideStruct   = obj.IsInStruct;
			bool isStatic         = obj.IsStatic;
			bool isHidden         = obj.IsHidden;
			// Variable templates are implicitly [ct] when const in either spelling:
			// the `const` keyword kind or a const-qualified type (`field const T x<U>`)
			// — if you don't want constexpr, don't use const.
			bool isCompileTime    = obj.IsCompileTime
			                        || ( obj.TplParams.Count > 0
			                         && ( obj.kind == VarDecl.Kind.Const
			                              || obj.kind == VarDecl.Kind.Let
			                              || ( obj.type.qual & Qualifier.Const ) != 0 ) );
			bool isExplicitInline = obj.IsInline;
			bool isExplicitExtern = obj.IsExternal;
			bool isConstType      = (obj.type.qual & Qualifier.Const) != 0;
			bool isExtern         = !isInsideStruct
			                     && ( isExplicitExtern
			                       || !( isHidden || isExplicitInline || isCompileTime || isConstType ) );

			bool hadError = false;
			void Error( string message )
			{
				Diagnostics.Add( new Diagnostic( obj.srcPos, DiagnosticKind.Error, message ) );
				hadError = true;
			}

			if( obj.IsNoInit && ( isConstType || isCompileTime ) )
				Error( "[noinit]/[uninit] cannot be used with const or compile-time variables" );

			if( isInsideStruct ) {
				if( isHidden )                       Error( "[hide]/[hidden] is only valid at module/namespace scope." );
				if( isExplicitExtern )               Error( "[extern] is only valid at module/namespace scope." );
				if( isExplicitInline && !isStatic )  Error( "[inline] on a class field requires [static]." );
				if( isCompileTime && !isStatic )     Error( "[ct] on a class field requires [static]." );
			}
			else {
				if( isStatic )                       Error( "[static] is only valid on class fields; use [hide]/[hidden] for module variables." );
				if( isExplicitInline && isHidden )   Error( "[inline] and [hide] are mutually exclusive." );

				if( isExplicitExtern ) {
					if( isExplicitInline )           Error( "[extern] and [inline] are mutually exclusive." );
					if( isHidden )                   Error( "[extern] and [hide]/[hidden] are mutually exclusive." );
					if( isCompileTime )              Error( "[extern] cannot be used with [ct]." );
				}
				else if( isHidden ) {
					// nothing else to set
				}
				else if( isExplicitInline || isCompileTime || isConstType ) {
					// nothing else to set
				}
				else {
					// module-level variables are external by default unless hidden/inline/ct/const
				}
			}

			if( hadError )
				return;

			AccessSourceLines targetDecl = isStatic
				? staticFieldDecl
				: ( isCompileTime && !isInsideStruct )
				? constexprDecl
				: fieldDecl;
			AccessSourceLines targetImpl = isStatic ? staticFieldImpl : fieldImpl;

			// Static members of a template default to inline: the out-of-line definition
			// would need the enclosing template's header, which is not emitted.
			bool       needsInline   = isExplicitInline
			                        || ( isInsideStruct && isStatic && ( isCompileTime || obj.IsTemplateUp ) )
			                        || ( isCompileTime && !isInsideStruct && obj.TplParams.Count > 0 );
			GenerateAt emitAt        = GenerateAt.Decl;
			GenerateAt initIn        = GenerateAt.Decl;

			if( isInsideStruct ) {
				if( isStatic && !needsInline ) {
					emitAt = GenerateAt.Everywhere;
					initIn = GenerateAt.Impl;
				}
			}
			else {
				if( isExplicitExtern ) {
					initIn = GenerateAt.Nowhere;
				}
				else if( isHidden ) {
					emitAt = GenerateAt.Impl;
					initIn = GenerateAt.Impl;
				}
				else if( isExplicitInline || isCompileTime || isConstType ) {
					// nothing else to set
				}
				else {
					emitAt = GenerateAt.Everywhere;
					initIn = GenerateAt.Impl;
				}
			}

			string directArgs = obj.isDirectConstruct
				? ( ( obj.init as FuncCallExpr )?.funcCall ) is FuncCall fc
					&& fc.args.Count > 0
					? fc.Gen()
					: VarEmptyInitFormat
				: "";

			// A union member may not get a default initializer when another member has
			// one (C++ rejects initializing multiple members); Myll's empty braces
			// on every member would always trip that, so unions get none.
			bool isInUnion = obj.IsInStruct
			                 && obj.scope?.parent?.decl is Structural unionStruct
			                 && unionStruct.kind == Structural.Kind.Union;

			string initDecl = ( initIn & GenerateAt.Decl ) == 0 ? ""
			                : obj.isDirectConstruct             ? directArgs
			                : obj.init != null                  ? VarFormat[6] + obj.init.Gen()
			                : obj.IsNoInit || isExtern || isInUnion ? ""
			                : VarEmptyInitFormat;

			string initImpl = ( initIn & GenerateAt.Impl ) == 0 ? ""
			                : obj.isDirectConstruct             ? directArgs
			                : obj.init != null                  ? VarFormat[6] + obj.init.Gen()
			                : obj.IsNoInit || isInUnion         ? ""
			                : VarEmptyInitFormat;

			bool hasTpl = obj.TplParams.Count >= 1;
			string tplContent  = hasTpl ? GenTemplateParameterList( obj.TplParams ) : string.Empty;
			string tplDeclLine = hasTpl
				? Format( "{0}template <{1}>", IndentDecl, tplContent )
				: string.Empty;
			string tplImplLine = hasTpl
				? Format( "{0}template <{1}>", IndentImpl, tplContent )
				: string.Empty;

			// constexpr implies const, so a [ct] const drops the kind-induced const from
			// the emitted type; the resolver still sees the const-qualified type
			Typespec emitType = ( isCompileTime && isConstType )
				? StripConstQualifier( obj.type )
				: obj.type;

			bool isConstInit     = isCompileTime
			                        && !isConstType
			                        && ( obj.kind == VarDecl.Kind.Var
			                            || obj.kind == VarDecl.Kind.Field );

			// 0 indent, 1 extern, 2 inline, 3 static, 4 constexpr, 5 typename, 6 type & name, 7 init
			if( (emitAt & GenerateAt.Decl) != 0 ) {
				SourceLines retDecl = new();
				if( hasTpl )
					retDecl.Add( tplDeclLine );
				retDecl.Add( Format(
					VarFormat[0],
					IndentDecl,
					isExtern             ? VarFormat[1] : "",
					needsInline          ? VarFormat[2] : "",
					isStatic || isHidden ? VarFormat[3] : "",
					isCompileTime        ? ( isConstInit ? ConstinitKeyword : VarFormat[4] ) : "",
					needsTypename        ? VarFormat[5] : "",
					emitType.Gen( obj.name ),
					initDecl ) );
				MarkDeclSourceMap( retDecl, obj, 0 );
				targetDecl.Add( (obj.access, retDecl) );
			}

			if( (emitAt & GenerateAt.Impl) != 0 ) {
				SourceLines retImpl = new();
				if( hasTpl )
					retImpl.Add( tplImplLine );
				// A template primary's out-of-line definition repeats its parameters in
				// the template<> prefix; the name must not carry its own argument list
				// again (ReferenceName omits it, FullyQualifiedName would repeat it).
				retImpl.Add( Format(
					VarFormat[0],
					IndentImpl,
					"",
					"",
					isHidden      ? VarFormat[3] : "",
					"",
					needsTypename ? VarFormat[5] : "",
					emitType.Gen( obj.ReferenceName ),
					initImpl ) );
				MarkDeclSourceMap( retImpl, obj, 0 );
				targetImpl.Add( (obj.access, retImpl) );
			}
		}

		public void AddFunc( Func obj )
		{
			if( obj.SpecInfo != null && obj.IsInStruct ) {
				EmitMethodSpec( obj );
				return;
			}

			List<TplParam> tplParams = obj.TplParams;

			bool    hasTpl         = tplParams.Count >= 1;
			bool    isSpec         = obj.SpecInfo != null;
			bool    isInlined      = obj.IsInlined;
			bool    isInsideStruct = obj.IsInStruct;
			bool    isStatic       = obj.IsStatic;
			bool    isExternal     = obj.IsExternal;
			string  indentDecl     = IndentDecl;
			string  indentImpl     = IndentImpl;
			string  nameDecl       = obj.name;
			if( isSpec )
				nameDecl = Format( "{0}<{1}>", nameDecl, obj.SpecInfo.Args.Select( a => a.Gen() ).Join( ", " ) );
			string  nameImpl       = obj.FullyQualifiedName;
			SourceLines targetDecl     = (isStatic ? staticMethodDecl : methodDecl).Target( obj.access );
			SourceLines targetImpl     = (isStatic ? staticMethodImpl : methodImpl).Target( obj.access );
			SourceLines targetProto    = isInsideStruct ? targetDecl : protoLate.Target( obj.access );

			string paramString = obj.paras
				.Select( p => p.Gen() )
				.Join( ", " );

			bool isAbstract = obj.IsAbstract;
			bool isDefault  = obj.IsDefault;
			bool isDisabled = obj.IsDisabled;
			string specialTail = isAbstract ? " = 0"
			                   : isDefault  ? " = default"
			                   : isDisabled ? " = delete"
			                   : "";
			bool isSpecial = specialTail != "";

			if( isExternal && isInsideStruct ) {
				Diagnostics.Add( new Diagnostic(
					obj.srcPos,
					DiagnosticKind.Error,
					"[extern] is only valid at module/namespace scope." ) );
				return;
			}

			string prefix     = (obj.IsNodiscard             ? "[[nodiscard]] " : "")
			                  + (obj.IsCompileTime           ? "constexpr "     : "")
			                  + (isStatic                    ? "static "        : "")
			                  + (isExternal                  ? "extern "        : "")
			                  + (obj.IsVirtual || isAbstract ? "virtual "       : "")
			                  + (isInlined                   ? "inline "        : "");
			string declSuffix = (obj.IsConstMethod ? " const"    : "")
			                  + (obj.IsNoexcept    ? " noexcept" : "")
			                  + (obj.IsOverride    ? " override" : "");
			string implSuffix = (obj.IsConstMethod ? " const"    : "")
			                  + (obj.IsNoexcept    ? " noexcept" : "");

			bool isMainEntry = IsEntryPointForModule( obj );
			if( isMainEntry == false && IsNamespacedMain( obj ) )
				Diagnostics.Add( new Diagnostic(
					obj.srcPos,
					DiagnosticKind.Warning,
					"main inside a namespace is not a program entry point; move it to module scope" ) );

			string argvType  = "";
			string argName   = "";
			string localType = "";
			bool isSpanMain  = isMainEntry
			                && TryGetSpanMainInfo( obj, out argvType, out argName, out localType );
			bool emitPrototype = !isMainEntry;

			if( isSpanMain )
				paramString = Format( "int myll_argc, {0} myll_argv[]", argvType );

			if( obj.kind == Func.Kind.Convert ) {
				AddConversionOperator( obj, prefix, declSuffix, implSuffix, hasTpl, isInlined, isExternal, isInsideStruct, targetDecl, targetImpl, targetProto );
				return;
			}

			string headlineDecl = Format(
				FuncFormat[0],
				indentDecl,
				prefix,
				obj.retType.Gen( nameDecl ),
				paramString,
				declSuffix );

			if( isAbstract && obj.IsVirtual )
				Diagnostics.Add( new Diagnostic(
					obj.srcPos,
					DiagnosticKind.Warning,
					String.Format( "[virtual] is redundant on an abstract method '{0}'", obj.FullyQualifiedName ) ) );

			// TODO add the surrounding templates as well for tplImpl
			string tplDecl, tplImpl;
			if( isSpec ) {
				// A full specialization has no parameters of its own: template<>.
				tplDecl = Format( "{0}template<>", indentDecl );
				tplImpl = Format( "{0}template<>", indentImpl );
			}
			else if( hasTpl ) {
				string tplContent = GenTemplateParameterList( tplParams );

				tplDecl = Format( "{0}template <{1}>", indentDecl, tplContent );
				tplImpl = Format( "{0}template <{1}>", indentImpl, tplContent );
			}
			else {
				tplDecl = string.Empty;
				tplImpl = string.Empty;
			}

			if( isSpecial ) {
				if( obj.body != null ) {
					Diagnostics.Add( new Diagnostic(
						obj.srcPos,
						DiagnosticKind.Error,
						String.Format( "Special function '{0}' (abstract/default/delete) must not have a body", obj.FullyQualifiedName ) ) );
					return;
				}

				if( isAbstract && !isInsideStruct ) {
					Diagnostics.Add( new Diagnostic(
						obj.srcPos,
						DiagnosticKind.Error,
						String.Format( "Abstract method '{0}' must be inside a class or struct", obj.FullyQualifiedName ) ) );
					return;
				}

				if( isSpecial && ( isInlined || isExternal || isStatic ) ) {
					Diagnostics.Add( new Diagnostic(
						obj.srcPos,
						DiagnosticKind.Error,
						String.Format( "Special function '{0}' cannot be combined with [inline], [extern] or [static]", obj.FullyQualifiedName ) ) );
					return;
				}

				if( emitPrototype ) {
					int mark = targetProto.Count;
					if( hasTpl )
						targetProto.Add( tplDecl );

					targetProto.Add( headlineDecl + specialTail + ";" );
					MarkDeclSourceMap( targetProto, obj, mark );
				}
				return;
			}

			// TODO: move inlines to bottom of header
			// A compile-time free function is a header entity: constexpr
			// functions are implicitly inline, and their definition must be
			// visible in every TU that uses them in a constant expression.
			bool isCtFreeFunc = obj.IsCompileTime && !isInsideStruct;
			if( isInlined || isExternal || hasTpl || isSpec || isCtFreeFunc ) {
				if( !isInsideStruct ) {
					if( emitPrototype && !isCtFreeFunc ) {
						int mark = targetProto.Count;
						if( hasTpl || isSpec )
							targetProto.Add( tplDecl );
						targetProto.Add( headlineDecl + ";" );
						MarkDeclSourceMap( targetProto, obj, mark );
					}
				}
				else if( isExternal ) {
					// External members still need a declaration inside the class definition,
					// and it should get its own source-map directive.
					int mark = targetDecl.Count;
					if( hasTpl || isSpec )
						targetDecl.Add( tplDecl );
					targetDecl.Add( headlineDecl + ";" );
					MarkDeclSourceMap( targetDecl, obj, mark );
				}

				if( !isExternal ) {
					if( obj.body == null ) {
						Diagnostics.Add( new Diagnostic(
							obj.srcPos,
							DiagnosticKind.Error,
							String.Format( "Non-external function '{0}' must have a body", obj.FullyQualifiedName ) ) );
						return;
					}

				int mark = targetDecl.Count;
				if( hasTpl || isSpec )
					targetDecl.Add( tplDecl );

				MultiStmt bodyToGen = obj.body;
				if( isSpanMain ) {
					Stmt init = new FreetextStmt( Format( "{0} {1}( myll_argv, myll_argc );", localType, argName ) );
					bodyToGen = new MultiStmt( new List<Stmt> { init }.Concat( bodyToGen.stmts ), true );
				}

				targetDecl.Add( headlineDecl );
				targetDecl.AddRange( bodyToGen.Gen( LevelDecl ) );
				MarkDeclSourceMap( targetDecl, obj, mark );

				}
			}
			else {
				if( obj.body == null ) {
					Diagnostics.Add( new Diagnostic(
						obj.srcPos,
						DiagnosticKind.Error,
						String.Format( "Non-external function '{0}' must have a body", obj.FullyQualifiedName ) ) );
					return;
				}

				string headlineImpl = Format(
					FuncFormat[0],
					indentImpl,
					"",
					obj.retType.Gen( nameImpl ),
					paramString,
					implSuffix );

				if( emitPrototype ) {
					int protoMark = targetProto.Count;
					if( hasTpl )
						targetProto.Add( tplDecl );

					targetProto.Add( headlineDecl + ";" );
					MarkDeclSourceMap( targetProto, obj, protoMark );
				}

				int implMark = targetImpl.Count;
				if( hasTpl )
					targetImpl.Add( tplImpl );

				MultiStmt bodyToGen = obj.body;
				if( isSpanMain ) {
					Stmt init = new FreetextStmt( Format( "{0} {1}( myll_argv, myll_argc );", localType, argName ) );
					bodyToGen = new MultiStmt( new List<Stmt> { init }.Concat( bodyToGen.stmts ), true );
				}

				targetImpl.Add( headlineImpl );
				targetImpl.AddRange( bodyToGen.Gen( LevelImpl ) );
				MarkDeclSourceMap( targetImpl, obj, implMark );
			}
		}

		/// <summary>
		/// Emits a member specialization out-of-line, after the class body
		/// closes: `template<> int Node::Get<int>(int) { ... }` for a plain
		/// class, `template<> int Box<int>::Get(int) { ... }` for a plain method
		/// of a class template, and `template<> template<typename U> U
		/// Store<int>::Load(U) { ... }` when member parameters stay open.
		/// C++ rejects member specializations inside the class, so these never
		/// emit in-class.
		/// </summary>
		/// <summary>
		/// Emits a nested class specialization out-of-line, after the enclosing
		/// class closes: `template<> template<> class Outer<int>::Inner<f32> { ... };`
		/// for full bindings (member args on the nested name, class args on the
		/// enclosing one), or `template<> template<typename V> ... Outer<int>::Inner<int, V> ...`
		/// for partial ones. `static` does not apply; members are plain class
		/// members of the specialization.
		/// </summary>
		private void EmitNestedStructSpec( Structural obj )
		{
			Decl.SpecData info = obj.SpecInfo!;
			Myll.Core.Structural owner = (Myll.Core.Structural) hierarchical;

			int classParamCount = owner.TplParams.Count;
			List<TplArg> classArgs = info.Args
				.Take( classParamCount )
				.ToList();
			List<TplArg> memberArgs = info.Args
				.Skip( classParamCount )
				.ToList();

			string ownerPart = owner.ReferenceName;
			if( classParamCount > 0 )
				ownerPart = Format( "{0}<{1}>", ownerPart, classArgs.Select( a => a.Gen() ).Join( ", " ) );

			string namePart = obj.name;
			if( memberArgs.Count > 0 )
				namePart = Format( "{0}<{1}>", namePart, memberArgs.Select( a => a.Gen() ).Join( ", " ) );

			string qualifiedName = ownerPart + "::" + namePart;

			string keyword = obj.kind switch {
				Structural.Kind.Struct => StructFormat[3],
				Structural.Kind.Class  => StructFormat[4],
				Structural.Kind.Union  => StructFormat[5],
				_                      => throw new Exception( Format( "no correct keyword determined: {0}", obj ) ),
			};

			// gen for the members of the specialization: members sit one level
			// inside the out-of-line braces, which are at the enclosing class's
			// own indent level
			HierarchicalGen gen = new( obj, LevelDecl, LevelImpl, context: context );
			obj.children.ForEach( c => c.AddToGen( gen ) );
			Diagnostics.AddRange( gen.Diagnostics );

			string outIndent = DeIndentDecl;
			SourceLines ret = new();
			ret.Add( Format( "{0}template<>", outIndent ) );
			if( classParamCount > 0 )
				ret.Add( obj.TplParams.Count > 0
					? Format( "{0}template <{1}>", outIndent, GenTemplateParameterList( obj.TplParams ) )
					: Format( "{0}template<>", outIndent ) );

			ret.Add( Format(
				"{0}{1} {2}",
				outIndent,
				keyword,
				qualifiedName ) );
			MarkDeclSourceMap( ret, obj, 0 );

			ret.Add( Format( "{0}{{", outIndent ) );
			ret.AddRange( gen.GenDecl() );
			ret.Add( Format( "{0}}};", outIndent ) );

			methodSpecDecls.Add( ret );
		}

		/// <summary>
		/// Emits a member variable specialization out-of-line, after the enclosing
		/// class closes: `template<> template<> inline constexpr int Outer<int>::x<int> = 7;`
		/// for full bindings, or `template<> template<typename U> ... Outer<int>::x<int, U> ...`
		/// for partial ones. C++ rejects in-class member specializations (both
		/// compilers), and `static` is not repeated out-of-line. Member arguments
		/// bind the class parameters first, like method specializations.
		/// </summary>
		private void EmitMemberVarSpec( VarDecl obj )
		{
			Decl.SpecData info = obj.SpecInfo!;
			Myll.Core.Structural owner = (Myll.Core.Structural) obj.scope!.parent!.decl!;

			int classParamCount = owner.TplParams.Count;
			List<TplArg> classArgs = info.Args
				.Take( classParamCount )
				.ToList();
			List<TplArg> memberArgs = info.Args
				.Skip( classParamCount )
				.ToList();

			string ownerPart = owner.ReferenceName;
			if( classParamCount > 0 )
				ownerPart = Format( "{0}<{1}>", ownerPart, classArgs.Select( a => a.Gen() ).Join( ", " ) );

			string namePart = obj.name;
			if( memberArgs.Count > 0 )
				namePart = Format( "{0}<{1}>", namePart, memberArgs.Select( a => a.Gen() ).Join( ", " ) );

			string qualifiedName = ownerPart + "::" + namePart;

			bool isConstType = ( obj.type.qual & Qualifier.Const ) != 0;

			string outIndent = DeIndentDecl;
			SourceLines ret = new();
			ret.Add( Format( "{0}template<>", outIndent ) );
			// Only member templates carry a second template<>: a plain static
			// field specializes the instantiation's field directly.
			if( memberArgs.Count > 0 )
				ret.Add( obj.TplParams.Count > 0
					? Format( "{0}template <{1}>", outIndent, GenTemplateParameterList( obj.TplParams ) )
					: Format( "{0}template<>", outIndent ) );

			ret.Add( Format(
				VarFormat[0],
				outIndent,
				"",
				"inline ",
				"",
				isConstType ? VarFormat[4] : "",
				"",
				( isConstType ? StripConstQualifier( obj.type ) : obj.type ).Gen( qualifiedName ),
				obj.init != null ? Format( " = {0}", obj.init.Gen() ) : Format( " {0}", VarEmptyInitFormat ) ) );

			MarkDeclSourceMap( ret, obj, 0 );
			methodSpecDecls.Add( ret );
		}

		private void EmitMethodSpec( Func obj )
		{
			Decl.SpecData info = obj.SpecInfo!;
			Myll.Core.Structural owner = (Myll.Core.Structural) obj.scope!.parent!.decl!;

			// The owner's own template arguments are the spec's bound class
			// arguments; the member arguments follow. ReferenceName omits the
			// owner's own parameter list, which the bound arguments replace.
			int classParamCount = owner.TplParams.Count;
			List<TplArg> classArgs = info.Args
				.Take( classParamCount )
				.ToList();
			List<TplArg> memberArgs = info.Args
				.Skip( classParamCount )
				.ToList();

			string classPart = owner.ReferenceName;
			if( classParamCount > 0 )
				classPart = Format( "{0}<{1}>", classPart, classArgs.Select( a => a.Gen() ).Join( ", " ) );

			string namePart = obj.name;
			// Bound member arguments name the specialization (Load<int>); open
			// ones do not (the template<> list carries them), and operators
			// cannot carry template arguments (deduced from the signature).
			if( memberArgs.Count > 0
			 && obj.TplParams.Count == 0
			 && obj.kind != Func.Kind.Operator
			 && obj.kind != Func.Kind.Convert )
				namePart = Format( "{0}<{1}>", namePart, memberArgs.Select( a => a.Gen() ).Join( ", " ) );

			string qualifiedName = classPart + "::" + namePart;

			string paramString = obj.paras
				.Select( p => p.Gen() )
				.Join( ", " );
			// Out-of-line specializations are header entities: mark them inline, or
			// every importing translation unit would define them.
			string prefix = "inline "
			              + ( obj.IsCompileTime ? "constexpr " : "" );
			string suffix = (obj.IsConstMethod ? " const" : "")
			              + (obj.IsNoexcept  ? " noexcept" : "");

			// Out-of-line next to the class, so the lines use the class's own indent
			// level and the body one level below the member gen.
			string outIndent = DeIndentDecl;
			SourceLines ret = new();
			ret.Add( Format( "{0}template<>", outIndent ) );
			// A class template contributes the first template<>; member template
			// parameters add the second: open ones name their parameters, bound
			// ones use an empty list.
			if( classParamCount > 0 && memberArgs.Count > 0 ) {
				ret.Add( obj.TplParams.Count > 0
					? Format( "{0}template <{1}>", outIndent, GenTemplateParameterList( obj.TplParams ) )
					: Format( "{0}template<>", outIndent ) );
			}

			ret.Add( Format(
				FuncFormat[0],
				outIndent,
				prefix,
				obj.retType.Gen( qualifiedName ),
				paramString,
				suffix ) );

			MarkDeclSourceMap( ret, obj, 0 );
			ret.AddRange( obj.body.Gen( LevelDecl - 1 ) );

			methodSpecDecls.Add( ret );
		}

		private void EmitStructSpec( Structor obj )
		{
			Decl.SpecData info = obj.SpecInfo!;
			Myll.Core.Structural owner = (Myll.Core.Structural) obj.scope!.parent!.decl!;

			int classParamCount = owner.TplParams.Count;
			List<TplArg> classArgs = info.Args
				.Take( classParamCount )
				.ToList();
			List<TplArg> memberArgs = info.Args
				.Skip( classParamCount )
				.ToList();

			string classPart = owner.ReferenceName;
			if( classParamCount > 0 )
				classPart = Format( "{0}<{1}>", classPart, classArgs.Select( a => a.Gen() ).Join( ", " ) );

			// Constructor names never carry template arguments (the deduction
			// form): template-ids on constructor names are compiler-divergent.
			string qualifiedName = classPart + "::" + obj.name;

			string paramString = obj.paras
				.Select( p => p.Gen() )
				.Join( ", " );

			// explicit and [[nodiscard]] can only be spelled in the in-class
			// declaration; the specialization repeats the primary's.
			string suffix = obj.IsNoexcept ? " noexcept" : "";

			string outIndent = DeIndentDecl;
			SourceLines ret = new();
			ret.Add( Format( "{0}template<>", outIndent ) );
			if( memberArgs.Count > 0 )
				ret.Add( obj.TplParams.Count > 0
					? Format( "{0}template <{1}>", outIndent, GenTemplateParameterList( obj.TplParams ) )
					: Format( "{0}template<>", outIndent ) );

			ret.Add( Format(
				FuncFormat[1],
				outIndent,
				"inline ",
				qualifiedName,
				paramString,
				suffix ) );

			MarkDeclSourceMap( ret, obj, 0 );
			ret.AddRange( obj.body.Gen( LevelDecl - 1 ) );

			methodSpecDecls.Add( ret );
		}

		private void AddConversionOperator(
			Func         obj,
			string       prefix,
			string       declSuffix,
			string       implSuffix,
			bool         hasTpl,
			bool         isInlined,
			bool         isExternal,
			bool         isInsideStruct,
			SourceLines  targetDecl,
			SourceLines  targetImpl,
			SourceLines  targetProto )
		{
			string indentDecl = IndentDecl;
			string indentImpl = IndentImpl;
			// Gen (not GenType) so pointer targets keep their pointers:
			// `convert -> char*` is `operator char*()`, not `operator char()`.
			string targetType = obj.retType.Gen();
			string explicitKw = obj.IsImplicit ? "" : "explicit ";
			string declHeadline = Format(
				"{0}{1}{2}operator {3}(){4}",
				indentDecl,
				prefix,
				explicitKw,
				targetType,
				declSuffix );

			string tplDecl, tplImpl;
			if( hasTpl ) {
				string tplContent = GenTemplateParameterList( obj.TplParams );

				tplDecl = Format( "{0}template <{1}>", indentDecl, tplContent );
				tplImpl = Format( "{0}template <{1}>", indentImpl, tplContent );
			}
			else {
				tplDecl = string.Empty;
				tplImpl = string.Empty;
			}

			string qual = obj.FullyQualifiedName;
			if( !qual.EndsWith( "::" ) )
				qual += "::";

			string implHeadline = Format(
				"{0}{1}operator {2}(){3}",
				indentImpl,
				qual,
				targetType,
				// C++ rejects override on out-of-line definitions, so the
				// implementation repeats only const/noexcept.
				implSuffix );

			if( isInlined || isExternal || hasTpl ) {
				if( !isInsideStruct ) {
					Diagnostics.Add( new Diagnostic(
						obj.srcPos,
						DiagnosticKind.Error,
						"Conversion operators must be defined inside a class or struct" ) );
					return;
				}

				if( isExternal ) {
					int mark = targetDecl.Count;
					if( hasTpl )
						targetDecl.Add( tplDecl );
					targetDecl.Add( declHeadline + ";" );
					MarkDeclSourceMap( targetDecl, obj, mark );
				}
				else {
					if( obj.body == null ) {
						Diagnostics.Add( new Diagnostic(
							obj.srcPos,
							DiagnosticKind.Error,
							"Non-external conversion operator must have a body" ) );
						return;
					}

				int mark = targetDecl.Count;
				if( hasTpl )
					targetDecl.Add( tplDecl );

				targetDecl.Add( declHeadline );
				targetDecl.AddRange( obj.body.Gen( LevelDecl ) );
				MarkDeclSourceMap( targetDecl, obj, mark );
				}
			}
			else {
				if( obj.body == null ) {
					Diagnostics.Add( new Diagnostic(
						obj.srcPos,
						DiagnosticKind.Error,
						"Non-external conversion operator must have a body" ) );
					return;
				}

				int protoMark = targetProto.Count;
				if( hasTpl )
					targetProto.Add( tplDecl );

				targetProto.Add( declHeadline + ";" );
				MarkDeclSourceMap( targetProto, obj, protoMark );

				int implMark = targetImpl.Count;
				if( hasTpl )
					targetImpl.Add( tplImpl );

				targetImpl.Add( implHeadline );
				targetImpl.AddRange( obj.body.Gen( LevelImpl ) );
				MarkDeclSourceMap( targetImpl, obj, implMark );
			}
		}

		// this adds an hierarchical as child
		public void AddHierarchical( Hierarchical obj )
		{
			if( obj.IsStatic )
				throw new ArgumentOutOfRangeException( nameof( obj ), true, "Hierarchicals can not be static" );

			// A nested class specialization emits out-of-line after the enclosing
			// class closes: C++ rejects in-class member specializations.
			if( obj is Structural nestedSpec
			 && nestedSpec.SpecInfo != null
			 && hierarchical is Structural ) {
				EmitNestedStructSpec( nestedSpec );
				return;
			}

			// this is a sub-gen for the child-hierarchical obj
			HierarchicalGen gen = new( obj, LevelDecl + 1, LevelImpl, context: context );

			// this happens inside the children, each knows which method to call
			// e.g.: g.AddAccessor( ... );

			obj.children.ForEach( c => c.AddToGen( gen ) );

			if( gen.hierarchical is Structural structural )
				AddHiddenBaseMethodUsings( structural, gen );

			Diagnostics.AddRange( gen.Diagnostics );

			string  indent      = gen.DeIndentDecl;
			string  nameDecl    = gen.hierarchical.name;
			SourceLines targetProto = protoEarly.Target( obj.access );
			SourceLines targetDecl  = hierarchicalDecl.Target( obj.access );
			SourceLines targetImpl  = hierarchicalImpl.Target( obj.access );

			bool isGlobal    = gen.hierarchical is GlobalNamespace;
			bool isNamespace = gen.hierarchical is Namespace;
			bool isEnum      = gen.hierarchical is Enumeration;
			Structural? structSpec = gen.hierarchical as Structural;
			bool isStructSpec = structSpec != null && structSpec.SpecInfo != null;

			// A [spec=some] block emits no class: the members specialize the
			// primary's implicit instantiation out-of-line, and the head itself
			// stays transparent to name lookup.
			if( structSpec?.SpecInfo?.MemberSpecHead ?? false ) {
				foreach( SourceLines specDecl in gen.methodSpecDecls )
					targetDecl.AddRange( specDecl );
				return;
			}

			if( isStructSpec )
				nameDecl = Format( "{0}<{1}>", nameDecl, structSpec.SpecInfo.Args.Select( a => a.Gen() ).Join( ", " ) );

			// Capture the buckets' first free index before adding anything, so the
			// stamp covers the template line too when present.
			int protoMark = targetProto.Count;
			int declMark  = targetDecl.Count;

			if( isStructSpec && structSpec.SpecInfo.IsFull ) {
				// A full specialization has no template parameters of its own.
				targetDecl.Add( Format( "{0}template<>", indent ) );
			}
			else if( gen.hierarchical is ITemplatedDecl hierWithTpl
			       && hierWithTpl.TplParams.Count >= 1 ) {
				string tpl = Format(
					"{0}template <{1}>",
					indent,
					GenTemplateParameterList( hierWithTpl.TplParams ) );

				// C++ rejects redefining a default argument across
				// declarations: the proto line spells bare names, the
				// definition carries the defaults.
				if( !isStructSpec ) {
					string tplProto = Format(
						"{0}template <{1}>",
						indent,
						GenTemplateParameterListBare( hierWithTpl.TplParams ) );
					targetProto.Add( tplProto );
				}
				targetDecl.Add( tpl );
			}

			string keyword, bases;
			if( isNamespace ) {
				keyword = StructFormat[7];
				bases   = "";
			}
			else if( gen.hierarchical is Enumeration objEnum ) {
				keyword = StructFormat[6];
				bases = (objEnum.baseType != null)
					? Format( StructFormat[1], "", objEnum.baseType.GenType() )
					: "";
			}
			else if( gen.hierarchical is Structural objStruct ) {
				keyword = objStruct.kind switch {
					Structural.Kind.Struct => StructFormat[3],
					Structural.Kind.Class  => StructFormat[4],
					Structural.Kind.Union  => StructFormat[5],
					_                      => throw new Exception( Format( "no correct keyword determined: {0}", objStruct ) ),
				};

				string BasePrefix( BaseType b )
					=> (b.isVirtual ? "virtual " : "")
					+ b.access switch {
						Access.Private   => "private ",
						Access.Protected => "protected ",
						_                => "public ",
					};

				string BaseTypeName( BaseType b )
				{
					if( b.type is TypespecNested nested )
						return nested.GenType( false );

					return b.type.GenType();
				}

				bases = (objStruct.basetypes.Count < 1)
					? ""
					: Format( StructFormat[1], BasePrefix( objStruct.basetypes[0] ), BaseTypeName( objStruct.basetypes[0] ) )
					  + objStruct.basetypes
						.Skip( 1 )
						.Select( t => Format( StructFormat[2], BasePrefix( t ), BaseTypeName( t ) ) )
						.Join( "" );
			}
			else {
				throw new InvalidOperationException( "not an enum and not a struct" );
			}

			// "{0}{1}{2} {3}{4}{5}",
			// 0 indent, 1 keyword, 2 attributes, 3 name, 4 final, 5 bases
			if( !isGlobal ) {
				// A specialization needs no forward declaration: it is defined
				// where it stands, after the primary.
				if( !isNamespace && !isStructSpec ) {
					targetProto.Add(
						Format(
							StructFormat[0],
							indent,
							keyword,
							"",
							nameDecl,
							"",
							(isEnum ? bases : "") + ";" ) );
					MarkDeclSourceMap( targetProto, obj, protoMark );
				}
				targetDecl.Add(
					Format(
						StructFormat[0],
						indent,
						keyword,
						"",
						nameDecl,
						"",
						bases ) );
				MarkDeclSourceMap( targetDecl, obj, declMark );
				targetDecl.Add( Format( CurlyOpen, indent ) );

				if( gen.hierarchical is Structural objStruct ) {
					if( objStruct.basetypes.Count >= 1
					 && !String.IsNullOrEmpty( Dialect.BaseClassAliasName )
					 && !objStruct.children.Any( c => c.name == Dialect.BaseClassAliasName ) ) {
						targetDecl.Add(
							Format(
								AliasFormat[0],
								gen.IndentDecl,
								Dialect.BaseClassAliasName,
								objStruct.basetypes[0].type.GenType() ) );
					}

					if( !String.IsNullOrEmpty( Dialect.OwnClassAliasName )
					 && !objStruct.children.Any( c => c.name == Dialect.OwnClassAliasName ) ) {
						targetDecl.Add(
							Format(
								AliasFormat[0],
								gen.IndentDecl,
								Dialect.OwnClassAliasName,
								objStruct.name ) );
					}
				}
			}

			targetDecl.AddRange( gen.GenDecl() );

			if( !isGlobal )
				targetDecl.Add( Format( isNamespace ? CurlyClose : CurlyCloseSC, indent ) );

			// Member specializations follow the class: C++ rejects them in-class.
			foreach( SourceLines specDecl in gen.methodSpecDecls )
				targetDecl.AddRange( specDecl );

			targetImpl.AddRange( gen.GenImpl() );
		}

		/// <summary>
		/// If a derived class reintroduces a base method name with a different signature,
		/// C++ would hide the base overloads. Emit one or more C++ `using Base::name;`
		/// declarations so that overload resolution sees both the base and derived overloads.
		/// </summary>
		private static void AddHiddenBaseMethodUsings( Structural structural, HierarchicalGen gen )
		{
List<Func> derivedFuncs = structural.children
				.OfType<Func>()
				.Where( f => !IsUnhidableSpecialMember( f ) )
				.ToList();

			if( derivedFuncs.Count == 0 )
				return;

			// Unhiding works per name (the C++ `using Base::name;` unhides the whole
			// overload set), so shadow/unshadow decisions are made across the
			// group: an explicit [unshadow] on any overload unhides the name,
			// [shadow] on every overload opts out, and otherwise the
			// class-level/dialect default applies.
			foreach( IGrouping<string, Func> group in derivedFuncs.GroupBy( f => f.name ) ) {
				string name = group.Key;

				List<(BaseType Base, Func Method)> baseMethods
					= FindBaseMethods( structural, name, new HashSet<Structural>(), gen );

				if( baseMethods.Count == 0 )
					continue;

				List<Func> overloads = group.ToList();
				bool anyUnshadow = overloads.Any( f => f.IsUnshadow );
				bool anyShadow   = overloads.Any( f => f.IsShadow );
				bool allShadow   = overloads.All( f => f.IsShadow );
				bool autoUnhide  = anyUnshadow
					|| ( !allShadow && ShouldAutoUnhide( structural, gen.Dialect ) );

				// Unhiding works per name (one C++ using-declaration), so
				// mixed [shadow]/[unshadow] overloads cannot both win: the
				// name unhides. Point the counteracted [shadow] out instead
				// of silently resolving the conflict.
				if( anyUnshadow && anyShadow ) {
					Func shadowed = overloads.First( f => f.IsShadow );
					gen.Diagnostics.Add( new Diagnostic(
						shadowed.srcPos,
						DiagnosticKind.Warning,
						String.Format(
							"[shadow] on '{0}' is counteracted by an [unshadow] on another overload of the same name; unhiding works per name, so '{0}' unhides",
							name ) ) );
				}

				if( baseMethods.Select( m => m.Method ).Distinct( ReferenceEqualityComparer.Instance ).Count() > 1 ) {
					if( autoUnhide ) {
						gen.Diagnostics.Add( new Diagnostic(
							overloads[ 0 ].srcPos,
							DiagnosticKind.Warning,
							String.Format(
								"Method '{0}' is hidden by an overload in '{1}'; auto-unhiding is skipped because the name exists in multiple base classes. Consider using 'using Base::{0};' explicitly.",
								name,
								structural.name ) ) );
					}
					continue;
				}

				if( !autoUnhide )
					continue;

				Func baseMethod = baseMethods[0].Method;
				BaseType owningBase = baseMethods[0].Base;

				if( owningBase.access != Access.Public || baseMethod.access != Access.Public )
					continue;

				if( overloads.Any( d => HasSameSignature( d, baseMethod ) ) )
					continue;

				string baseTypeName = owningBase.type.GenType();
				string usingLine = Format(
					"{0}using {1}::{2};",
					gen.IndentDecl,
					baseTypeName,
					name );

				gen.methodDecl.Target( Access.Public ).Add( usingLine );
			}
		}

		// The class/dialect half of the unhide decision; the per-method half is
		// made across the overload group in AddHiddenBaseMethodUsings.
		private static bool ShouldAutoUnhide( Structural structural, Dialect dialect )
		{
			if( structural.IsUnshadow )
				return true;
			if( structural.IsShadow )
				return false;
			return dialect.AutoUnhideBaseMethods;
		}

		private static bool IsUnhidableSpecialMember( Func func )
			=> func.name == "operator=" || func.name.StartsWith( "~" );

		private static bool IsCopyOrMoveConstructor( Structor ctor )
		{
			if( ctor.kind != Structor.Kind.Constructor || ctor.paras.Count != 1 )
				return false;

			if( ctor.scope?.parent?.decl is not Structural parent )
				return false;

			Typespec type = ctor.paras[0].type;
			if( type is not TypespecNested nested )
				return false;

			bool nameMatches = nested.resolvedDecl == parent
				|| nested.idTpls.LastOrDefault()?.id == parent.name;
			if( !nameMatches )
				return false;

			if( nested.ptrs == null || nested.ptrs.Count != 1 )
				return false;

			Pointer ptr = nested.ptrs[0];
			if( ptr.kind != Pointer.Kind.LVRef && ptr.kind != Pointer.Kind.RVRef )
				return false;

			Qualifier qual = ptr.qual == Qualifier.None ? nested.qual : ptr.qual;
			bool isCopy = ptr.kind == Pointer.Kind.LVRef && qual == Qualifier.Const;
			bool isMove = ptr.kind == Pointer.Kind.RVRef && qual == Qualifier.None;
			return isCopy || isMove;
		}

		private static List<(BaseType Base, Func Method)> FindBaseMethods(
			Structural              structural,
			string                  name,
			HashSet<Structural>     visited,
			HierarchicalGen?        gen )
		{
			List<(BaseType Base, Func Method)> ret = new();

			if( !visited.Add( structural ) )
				return ret;

			foreach( BaseType bt in structural.basetypes ) {
				Structural? baseStruct = ResolveBaseStructural( bt, gen );
				if( baseStruct == null )
					continue;

				Func? direct = baseStruct.children
					.OfType<Func>()
					.FirstOrDefault( f => f.name == name && !IsUnhidableSpecialMember( f ) );

				if( direct != null ) {
					ret.Add( (bt, direct) );
				}
				else {
					ret.AddRange( FindBaseMethods( baseStruct, name, visited, gen )
						.Select( m => (bt, m.Method) ) );
				}
			}

			return ret;
		}

		private static Structural? ResolveBaseStructural( BaseType bt, HierarchicalGen? gen )
		{
			if( bt.type is not TypespecNested nested )
				return null;

			if( nested.resolvedDecl is Structural structural )
				return structural;

			Scope? moduleScope = gen?.hierarchical?.scope?.UpToGlobal;
			if( moduleScope == null )
				return null;

			string name = nested.idTpls.Last().id;
			if( !moduleScope.children.TryGetValue( name, out List<ScopeLeaf>? leaves ) )
				return null;

			foreach( ScopeLeaf leaf in leaves ) {
				if( leaf.HasDecl && leaf.decl is Structural s )
					return s;
			}

			return null;
		}

		private static bool HasSameSignature( Func a, Func b )
		{
			if( a.paras.Count != b.paras.Count )
				return false;

			for( int i = 0; i < a.paras.Count; i++ ) {
				if( !ConversionRules.IsExactMatch( a.paras[i].type, b.paras[i].type ) )
					return false;
			}

			return true;
		}

		public void AddForwardDecl( Structural structural )
		{
			string keyword = structural.kind switch {
				Structural.Kind.Struct => "struct",
				Structural.Kind.Class  => "class",
				Structural.Kind.Union  => "union",
				_                      => throw new InvalidOperationException( "unknown structural kind" ),
			};

			SourceLines target = protoEarly.Target( structural.access );
			string  indent = DeIndentDecl;

			int mark = target.Count;
			if( structural.TplParams.Count >= 1 ) {
				// C++ rejects redefining a default across declarations; the
				// definition carries it, the forward spells bare names.
				target.Add( Format(
					"{0}template <{1}>",
					indent,
					GenTemplateParameterListBare( structural.TplParams ) ) );
			}

			target.Add( Format( "{0}{1} {2};", indent, keyword, structural.name ) );
			MarkDeclSourceMap( target, structural, mark );
		}

		public void AddStructor( Structor obj )
		{
			if( obj.IsStatic )
				throw new ArgumentOutOfRangeException( nameof( obj ), true, "Con/Destructor can not be static" );

			if( obj.SpecInfo != null ) {
				EmitStructSpec( obj );
				return;
			}

			bool    isCtor     = obj.kind == Structor.Kind.Constructor;
			bool    isDtor     = obj.kind == Structor.Kind.Destructor;
			bool    isDefault  = obj.IsDefault;
			bool    isDisabled = obj.IsDisabled;
			bool    hasTpl     = obj.TplParams.Count > 0;
			bool    isInlined  = obj.IsInlined || isDefault || isDisabled || hasTpl;
			string  indentDecl = IndentDecl;
			string  indentImpl = IndentImpl;
			string  nameDecl   = obj.name;
			string  nameImpl   = obj.FullyQualifiedName;
			SourceLines targetDecl = (isCtor ? ctorDecl : dtorDecl).Target( obj.access );
			SourceLines targetImpl = (isCtor ? ctorImpl : dtorImpl).Target( obj.access );

			string paramString = obj.paras
				.Select( para => para.Gen() )
				.Join( ", " );

			string leadingAttrDecl = obj.IsNodiscard ? "[[nodiscard]] " : "";
			if( obj.paras.Count == 1 // TODO: 0, 1 or more parameterizable
					&& !obj.IsImplicit
					&& !IsCopyOrMoveConstructor( obj ) ) {
				leadingAttrDecl += "explicit ";
			}

			if( isDtor && obj.IsVirtual ) {
				leadingAttrDecl += "virtual ";
			}

			string followingDecl =
				(obj.IsNoexcept ? " noexcept" : "")
				+ (isDefault  ? " = default;" :
				   isDisabled ? " = delete;" :
				                "");

			string headlineDecl = Format(
				FuncFormat[1],
				indentDecl,
				leadingAttrDecl,
				nameDecl,
				paramString,
				followingDecl );

			if( hasTpl ) {
				int tplMark = targetDecl.Count;
				targetDecl.Add( Format( "{0}template <{1}>", indentDecl, GenTemplateParameterList( obj.TplParams ) ) );
				MarkDeclSourceMap( targetDecl, obj, tplMark );
			}

			if( isInlined ) {
				int declMark = targetDecl.Count;
				targetDecl.Add( headlineDecl );
				MarkDeclSourceMap( targetDecl, obj, declMark );
				if( !isDefault && !isDisabled ) {
					if( obj.body == null ) {
						Diagnostics.Add( new Diagnostic(
							obj.srcPos,
							DiagnosticKind.Error,
							String.Format( "Non-default/non-disabled constructor/destructor '{0}' must have a body", obj.FullyQualifiedName ) ) );
						return;
					}

					targetDecl.AddRange( obj.body.Gen( LevelDecl ) );
				}
			}
			else {
				if( obj.body == null ) {
					Diagnostics.Add( new Diagnostic(
						obj.srcPos,
						DiagnosticKind.Error,
						String.Format( "Non-default/non-disabled constructor/destructor '{0}' must have a body", obj.FullyQualifiedName ) ) );
					return;
				}

				string headlineImpl = Format(
					FuncFormat[1],
					indentImpl,
					"", //leadingAttrImpl,
					nameImpl,
					paramString,
					"" );

				int declMark = targetDecl.Count;
				targetDecl.Add( headlineDecl + ";" );
				MarkDeclSourceMap( targetDecl, obj, declMark );

				int implMark = targetImpl.Count;
				targetImpl.Add( headlineImpl + (obj.IsNoexcept ? " noexcept" : "") );
				MarkDeclSourceMap( targetImpl, obj, implMark );

				targetImpl.AddRange( obj.body.Gen( LevelImpl ) );
			}
		}
	}
}

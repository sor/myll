# Dependent-Type Use Forms — sizeof(types), Dependent Catches, Dependent NTTP Types

Status: **implemented 2026-11-15** (sizeof for types, dependent catches,
dependent NTTP types); coverage in `testing/cases/dependent_forms/`.
Deferred items listed below. Closes the reachable gaps from
`plan/typename-positions.md`.

One principle carries over from the variadic design (`plan/variadic-templates.md`):
Myll writes the marker **once, at the declaration** (`<T...>`, `catch (T e)`,
`<K, K::Size n>`); every use infers what it needs, the emission adds what
C++ requires (`typename`, `sizeof...`, the second `...`), and Myll source
never spells them again.

## 1. `sizeof` for types

- **Syntax**: `sizeof( T )` over a typespec — new grammar alternative
  `SIZEOF LPAREN typespec RPAREN` placed before the expression form, so the
  typespec wins the classic ambiguity (the same syntactic disambiguation C++
  applies; `sizeof(a * b)` caveats noted, no special handling).
- **Typing**: the result is `usize`; a `SizeofTypeExpr` carries the
  typespec, which the resolver processes like every other type position.
- **Pack form**: when the typespec names a pack parameter (declared
  `<T...>`), `sizeof( T )` is the pack *count* — the emission writes
  `sizeof...(T...)`; both C++ `...` come only from the emission. This is
  the only pack meaning with a scalar result: C++ rejects plain
  `sizeof(args)` over an unexpanded pack (clang: "expression contains
  unexpanded parameter pack"; gcc: "parameter packs not expanded with
  '...'"), while plain sizeof IS valid per element in expansion contexts —
  `sizeof(args)...`, `( sizeof(args) + ... )` folds, and expansions into
  NTTP lists (all verified on both compilers). Those per-element forms are
  the fold-expression family, deferred below; Myll never writes their `...`.
- **Emission**: concrete types plain; dependent qualified types get
  `typename` from the existing `Gen` chain (the type-id form of `sizeof`
  requires it, gcc-verified).
- **Deferred**: `sizeof...` spelling in Myll source (never, per the
  principle), per-element `sizeof(pack)` expansions and folds (the C++17
  fold family, see the pack-form note above).

## 2. Dependent catch types

- **Syntax**: unchanged — `catch ( T::Error e )` already parses (the catch
  parameter is a plain `param`), and `catch ()` remains the catch-all.
- **Probe result**: the catch parses and emits `typename T::Error e`
   correctly out of the box. What was missing is the member lookup on
   dependent receivers: unresolved members on a dependent-typed receiver
   now defer to C++ (the raw access is looked up at instantiation), with
   one exception — a bare *pack* parameter receiver (`args.size()` on a
   pack) stays an error, which the variadic rules reject anyway. A
   template-body local with a dependent type (`var K k; k.member`) rides
   the same deferral.

## 3. NTTP with a dependent declared type

- **Syntax**: `<K, K::Size n>` — a non-type parameter whose declared type
  references an earlier parameter. The kind stays NonType (a named
  parameter); today `tplParam.kind` inference assumes concrete types.
- **Resolution**: the class's template parameter list is now visited inside
  the class scope, so a declared type naming an earlier parameter
  (`<K, K::Size n>`) registers with a scope that sees `K` and resolves as
  dependent. Folding and use-site validation treat it like every other
  dependent position.
- **Emission**: `template <typename K, typename K::Size n>` — `Gen` supplies
  the `typename` (the NTTP type position is exempt-but-allowed).
- **Deferred**: NTTP packs (`N...`), dependent NTTP defaults, named
  use-site bindings.

## Tests

- `template_typename/` extension or a new `dependent_forms/` case:
  `sizeof(int)` / `sizeof(MyllClass)` constants; `sizeof(T::X)` inside a
  template, instantiated and runtime-checked; `sizeof(T...)` pack count over
  a variadic function's parameter list.
- `control_flow/` extension: dependent catch instantiated, handler body
  executing with a real throw.
- `non_type_template/` extension: dependent NTTP class template with a
  concrete instantiation, folded use site.

## Risks (realized)

- The sizeof grammar order matters in the *other* direction than planned:
  the typespec alternative must come **after** the expression form, so
  `sizeof(x)` stays an expression sizeof and only non-expression
  spellings reach the type form.
- A parenthesized operand (`sizeof((T))`) needed unwrapping during the
  reinterpretation; parens are inert there.
- The dependent-member deferral initially suppressed the variadic pack
  rules (`args.size()`); pack-parameter receivers stay errors while every
  other dependent receiver defers.
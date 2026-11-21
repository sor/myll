# Dependent-Type Use Forms — sizeof(types), Dependent Catches, Dependent NTTP Types

Status: **planned 2026-11-15**, not implemented. Closes the reachable gaps
from `plan/typename-positions.md`.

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
- **First step is a probe**: declare a template with `catch (T::Error e)`,
  instantiate, run. The emission likely already works (`Gen` puts `typename`
  there; gcc requires it, clang tolerates bare — `plan/typename-positions.md`).
- **Likely work**: resolver rules that assume concrete catch types (member
  access on `e` inside the handler stays dependent until instantiation).
- **Emission**: no new code expected — `typename T::Error` via `Gen`.

## 3. NTTP with a dependent declared type

- **Syntax**: `<K, K::Size n>` — a non-type parameter whose declared type
  references an earlier parameter. The kind stays NonType (a named
  parameter); today `TplParam.kind` inference assumes concrete types.
- **Resolution**: the declared type stays symbolic; `TemplateArgFolding`
  skips dependent positions; use-site argument validation defers to C++
  when the type is dependent (the existing dependent-call deferral policy).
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

## Execution order

1. sizeof(types) — grammar + UnOp variant + emission; self-contained.
2. catch — probe first; expected small.
3. NTTP — the resolver-heavy one; kind inference + folding interaction.

## Risks

- The sizeof type/expression ambiguity is grammar-order-sensitive; the
  alternative order decides, so keep the typespec alternative first and
  re-run the full suite.
- Dependent NTTP use-site validation must not loosen concrete NTTP checks
  (the `non_type_template_fail` markers must keep firing).
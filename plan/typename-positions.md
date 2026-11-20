# `typename` / `template` Disambiguator Positions — Verified Matrix

Status: verified 2026-11-15 against clang 20 and g++ 15.2 (the local
compilers) plus cppreference "Dependent names". Myll's rule for divergent
compiler verdicts applies: the portable spelling wins.

## Where `typename` may be written

Before any qualified name in a type context — even non-dependent names,
even outside templates (CWG 382), and in splice specifiers (C++26).
Myll exploits this: it always emits `typename` for dependent
multi-segment types in declaration positions, which is legal even where
the bare form would also be legal.

## Verified matrix

| Position | Bare | With `typename` | Verdict |
|---|---|---|---|
| Decl-specifiers: namespace-scope declarations, class members, member-function & friend params, qualified-name function params, lambdas, requires-expr params, NTTP types | legal | legal | exempt (C++20 list) |
| Type-ids: unparenthesized `new`, alias declarations, trailing returns, type template-param defaults, the four casts | legal | legal | exempt |
| Template-argument lists | **rejected** | **required** | required |
| Unqualified-name function params at namespace scope | **rejected** | required | required |
| `sizeof` / `sizeof...` type-id form | untested | legal | required (assumed) |
| Base-class lists | **required** | **rejected** ("redundant", both compilers) | bare only |
| Catch exception declarations | clang ok, **g++ rejects** | legal | portable form = `typename` |

The `template` disambiguator is only legal after `::`, `->`, `.`, and is
required for dependent member template-ids including inside template
argument lists (both compilers reject the bare spelling there).

## Myll state

- `TypespecNested.GenType(disambiguateDependent)` emits both keywords from
  the resolver's `prefixDependent` marking — one owner for the decision.
- Declaration positions emit `typename` (over-correct, always legal).
- Template-argument positions emit `typename` + `template` — covered by
  `testing/cases/template_typename/template_arg.myll`.
- Base lists emit the bare base (both compilers reject `typename` there) and
  carry the dependency through the companion `using base = typename ...`
  alias, which is an alias-declaration (a type-id position).
- Catch declarations: Myll has no dependent catch types today; when it
  gains them, emit the `typename`-prefixed form (gcc rejects bare).

The reserved `VarFormat[5]` slot predates this: no emission path needs a
hand-supplied `typename` prefix; `Gen` owns it.
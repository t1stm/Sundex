# Sundex.Style.DSL

The parser for Sundex `.snx.ss` stylesheets: rules for components, classes and ids, variables, imports, animations, gradients, states and media blocks. A value may be a space-separated sequence (`150ms ease-out 50ms`), a hex colour (`#RGB(A)` or `#RRGGBB(AA)`), or a function call with space-separated arguments and math operators (`cubic-bezier(0.4, 0, 0.2, 1)`, `clamp(1.05rem, 2.5vw, 1.45rem)`, `linear-gradient(to bottom, transparent, #000 3rem, #000 calc(100% - 3rem), transparent)`). Media blocks test the viewport size, `reduced-motion`, and `pointer-coarse` or `pointer-fine`.

- `StyleParser` parses a sheet and its imports into a `StyleSheet`.
- `StyleSheet` answers which properties apply to a tag and state.
- `Abstract/` holds the style value types.
- `Examples/` holds sample sheets.

[Sundex Style](../../../editors/sundex-style/README.md) adds highlighting and live checks in VS Code and Rider.

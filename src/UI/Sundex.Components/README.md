# Sundex.Components

The UI toolkit: elements, layout, input, focus and styling from [Sundex.Style.DSL](../Sundex.Style.DSL/README.md) sheets.

- `Abstractions/` holds `UIElement` and `UIContext`, which lays out, styles, draws and routes input for a tree.
- `Panels/` holds containers, such as flex, grid, stack, table, dropdown, tooltip and modal panels.
- `Labels/` holds labels, buttons, links and key chips.
- `Inputs/` holds text and numeric inputs, checkboxes, switches, sliders and segmented controls.
- `Scroll/`, `Bars/`, `Markdown/` and `FileSelector/` hold the scroll view, progress bar, Markdown view and file dialog.
- `Icons` lists the bundled Lucide icons.

A custom component needs `[MarkupTag("tag")]` to be used from markup, and `[NamedSetting("name")]` on each property a stylesheet sets.

Motion follows CSS. `transition` eases fill, border, glow and outline colours, opacity, translation, scale, rotation, blur and font colour. It takes a duration, a curve (CSS keywords or `cubic-bezier()`) and a delay, per property or for `all`. `scale`, `scale-x`, `scale-y`, `rotate` and `transform-origin` transform an element and its subtree at draw time, hit-testing included, without changing layout. `in` and `out` (`fade`, `slide`, `scale`, `fly`) animate `<if>` and `<each>` children entering and leaving, keeping exiting nodes drawn and inert until done. `view-transition-name` and `UIContext.StartViewTransition` capture static old snapshots and live new elements into offscreen targets to morph boxes (`Stretch`, `None`, `MatchWidth`), crossfade, clip or slide across state updates. `@animation` keyframes support pixel or percent `translate`, `scale` with `origin`, `rotate`, `fill`, `opacity`, `border-radius`, `blur`, `delay` and `cubic-bezier()` curves. `scroll-behavior = "smooth"` makes wheel notches, `CenterOn` and `ScrollIntoView` glide on Chromium's scroll curves. `UIContext.ReducedMotion` starts as the desktop's setting. While it is on, transitions, presence animations, view transitions, keyframes and glides end at once and `media[reduced-motion]` blocks apply.

`content-visibility = "auto"` on the rows of a long list leaves the contents of the ones far outside their scroller out of layout and drawing.

Paint and layout cover CSS relative units (`rem`, `vw`, `vh`, `dvh`, `cqi`, `cqh` with `container-type`) and math (`clamp()`, `min()`, `max()`, `calc()`), outer and inset `box-shadow`, `outline`/`outline-offset` focus rings (`UIContext.GetFocusableElements` lists focusable bounds for spatial navigation), `linear-gradient()`/`radial-gradient()` backgrounds, `mask-image` alpha masks, per-panel Gaussian `blur`, `FlexPanel.TruncateRun` (`truncate-run = true`) one-run truncation, `Label.TextWrap` (`balance`, `pretty`), and `Label.TextFillProgress` horizontal text fill wipes.

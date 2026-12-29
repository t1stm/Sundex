// Canopy: the 3D view fills the window, and everything else floats over it on blurred glass.
// Lato is the only typeface; Lucide draws the icons.

var ink = #eef3ef
var dim = #a9b8b0
var mute = #7f8f87
var glass = #101a17c8
var glass_edge = #ffffff1f
var surface = #ffffff14
var surface_hover = #ffffff26
var field_bg = #0000004d
var rim = #ffffff1f
var rule = #ffffff1a
var clear = #00000000

// Flagging-tape pink marks what is picked: the tool, the selection, the pressed toggle.
var accent = #ff5c8a
var accent_tint = #ff5c8a3d
var accent_tint_lit = #ff5c8a5c
var lit = #ffd27a
var lit_ink = #1a1308
var dock_ink = #101a17
var chip = #ffffff1a
var chip_ink = #c9d4ce
var danger = #c8463f
var danger_lit = #e05a52
var accent_lit = #ff7aa0
var dialog_bg = #121c19f2
var menu_bg = #101a17f7

component label {
    font = "Lato Regular";
    font-size = 13px;
    font-color = $ink;
}

component button {
    direction = "horizontal";
    align-items = "center";
    justify = "center";
    min-height = 26px;
    fill = $surface;
    border-radius = 8px;
    border-width = 1px;
    border-color = $rim;
    padding-left = 10px;
    padding-right = 10px;
    padding-top = 4px;
    padding-bottom = 4px;
    cursor = "pointer";
    state[hovered] = { fill = $surface_hover; };
}

component text-input {
    height = 24px;
    font = "Lato Regular";
    font-size = 12px;
    font-color = $ink;
    fill = $field_bg;
    border-radius = 6px;
    border-width = 1px;
    border-color = $rim;
}

component slider {
    height = 14px;
}

component scrub-field {
    height = 22px;
    font = "Lato Regular";
    font-size = 12px;
    font-color = $ink;
    fill = $field_bg;
    border-radius = 6px;
    border-width = 1px;
    border-color = $rim;
    bar-color = $accent_tint;
}

// The three fields of a position, rotation or scale, tinted by axis.
class vec3 {
    width = 0px;
    grow = 1;
    direction = "horizontal";
    gap = 3px;
}

class axis-x {
    width = 0px;
    grow = 1;
    border-color = #e5534b99;
}

class axis-y {
    width = 0px;
    grow = 1;
    border-color = #57ab5a99;
}

class axis-z {
    width = 0px;
    grow = 1;
    border-color = #539bf599;
}

class axis-w {
    width = 0px;
    grow = 1;
    border-color = #d4a72c99;
}

component numeric-input {
    height = 24px;
    font = "Lato Regular";
    font-size = 12px;
    font-color = $ink;
    fill = $field_bg;
    border-radius = 6px;
    border-width = 1px;
    border-color = $rim;
}

// The - and + buttons of a number field outside the inspector (dialogs).
component numeric-step {
    fill = $surface;
    border-radius = 4px;
    state[hovered] = { fill = $surface_hover; };
}

// The hover hints. Nearly everything with one is in a row, so they open below it.
component tooltip {
    side = "below";
}

class tooltip-bubble {
    padding-left = 8px;
    padding-right = 8px;
    padding-top = 5px;
    padding-bottom = 5px;
    fill = #101a17;
    border-width = 1px;
    border-color = $glass_edge;
    border-radius = 7px;
}

class tooltip-text {
    font-size = 12px;
    font-color = $ink;
}

// ---------------------------------------------------------------- frame

class editor-root {
    // Leaves depths for over-view below the panels.
    z-index = 10;
    width = 100%;
    height = 100%;
}

class glass {
    fill = $glass;
    border-width = 1px;
    border-color = $glass_edge;
    border-radius = 12px;
    background-blur = { method = dual_kawase; strength = 5; };
}

class top-bar {
    position = "absolute";
    left = 8px;
    right = 8px;
    top = 8px;
    height = 38px;
    direction = "horizontal";
    align-items = "center";
    gap = 4px;
    padding-left = 6px;
    padding-right = 6px;
}

// Centres the tool dock over the status line. Only the dock takes the pointer.
class tool-dock-row {
    position = "absolute";
    left = 0px;
    right = 0px;
    bottom = 42px;
    direction = "vertical";
    align-items = "center";
    pointer-events = "children";
}

// As wide as its buttons: an open name widens it both ways from its centre.
// The dock has three sizes: one that fits between the side panels of the smallest window, a larger one from 1280 px,
// and one for 1440p screens. Each class below sets its own part of them.
class tool-dock {
    direction = "horizontal";
    align-items = "start";
    gap = 4px;
    padding = 6px;
    media[min-width = 1280px] = { padding = 8px; };
    media[min-width = 2200px] = { gap = 6px; padding = 10px; };
}

// The room each side panel may fill, from the top bar to the status line. It takes no clicks of its own, so the
// viewport under a short panel stays live.
class scene-column {
    position = "absolute";
    left = 8px;
    top = 54px;
    bottom = 42px;
    width = 220px;
    direction = "vertical";
    pointer-events = "children";
}

class inspector-column {
    position = "absolute";
    right = 8px;
    top = 54px;
    bottom = 42px;
    width = 272px;
    direction = "vertical";
    pointer-events = "children";
}

// The panels are as tall as what they hold, up to their column; past that their list scrolls.
class scene-panel {
    width = 100%;
    max-height = 100%;
    direction = "vertical";
    gap = 6px;
    padding = 8px;
}

class inspector-panel {
    width = 100%;
    max-height = 100%;
    direction = "vertical";
    gap = 6px;
    padding = 8px;
}

class status-bar {
    position = "absolute";
    left = 8px;
    right = 8px;
    bottom = 8px;
    height = 26px;
    direction = "horizontal";
    align-items = "center";
    gap = 12px;
    padding-left = 10px;
    padding-right = 10px;
}

// The viewport header and the readouts under it, centred over the window. Only the buttons take the pointer.
class hud {
    position = "absolute";
    left = 0px;
    right = 0px;
    top = 54px;
    direction = "vertical";
    align-items = "center";
    gap = 4px;
}

// Above the tool dock, which a toast would reach in a narrow window.
class toasts {
    position = "absolute";
    right = 288px;
    bottom = 106px;
    media[min-width = 1280px] = { bottom = 125px; };
    media[min-width = 2200px] = { bottom = 149px; };
}

class bar-sep {
    width = 1px;
    height = 18px;
    fill = $rule;
    margin-left = 4px;
    margin-right = 4px;
}

class spacer {
    grow = 1;
}

class grow {
    grow = 1;
}

class tight {
    gap = 2px;
}

// ---------------------------------------------------------------- text

class btn-text {
    font-size = 13px;
}

class btn-small {
    font-size = 12px;
}

// File, Edit, View, Level: plain text until the pointer is on one.
class menu-bar-item {
    min-height = 28px;
    padding-left = 9px;
    padding-right = 9px;
    fill = $clear;
    border-color = $clear;
    state[hovered] = { fill = $surface_hover; border-color = $rim; };
}

class level-title {
    font = "Lato Bold";
    font-size = 13px;
}

class status-text {
    font-size = 12px;
    font-color = $dim;
}

class fps-label {
    font-size = 12px;
    font-color = $dim;
}

class hint {
    font-size = 11px;
    font-color = $dim;
    wrap = true;
}

class section-title {
    font = "Lato Bold";
    font-size = 12px;
    font-color = $ink;
    margin-top = 6px;
}

class icon {
    font = "Lucide";
    font-size = 13px;
    font-color = $dim;
}

class icon-ink {
    font = "Lucide";
    font-size = 15px;
    font-color = $ink;
}

class hud-text {
    font = "Lato Bold";
    font-size = 13px;
    font-color = $ink;
}

// ---------------------------------------------------------------- buttons

class active {
    fill = $accent_tint;
    border-color = $accent;
    state[hovered] = { fill = $accent_tint_lit; };
}

class danger-btn {
    fill = $danger;
    state[hovered] = { fill = $danger_lit; };
}

class tool-btn {
    padding-left = 12px;
    padding-right = 12px;
}

class full-btn {
    width = 100%;
}

class icon-btn {
    width = 28px;
    min-height = 28px;
    padding-left = 0px;
    padding-right = 0px;
    fill = $clear;
    border-color = $clear;
    border-radius = 8px;
}

// A side panel's toggle while the panel is hidden.
class off {
    fill = $clear;
}

// One tool: its button with its key below. The whole slot takes the hover and the click, and its hint opens above
// the dock, clear of the status line.
class dock-slot {
    side = "above";
    direction = "vertical";
    align-items = "center";
    gap = 3px;
    cursor = "pointer";
    group = true;
    media[min-width = 1280px] = { gap = 4px; };
    media[min-width = 2200px] = { gap = 6px; };
}

// The highlight: as much room above the icon as below it.
class dock-btn {
    min-width = 36px;
    min-height = 28px;
    padding-left = 8px;
    padding-right = 8px;
    padding-top = 0px;
    padding-bottom = 0px;
    fill = $clear;
    border-color = $clear;
    border-radius = 8px;
    media[min-width = 1280px] = { min-width = 48px; min-height = 38px; padding-left = 11px; padding-right = 11px; border-radius = 10px; };
    media[min-width = 2200px] = { min-width = 64px; min-height = 50px; padding-left = 15px; padding-right = 15px; border-radius = 13px; };
}

// Each family of tools has its own colour: the icon has it, and the picked tool is filled with it under a dark
// icon and name. The key's chip is a shade darker, so it doesn't run into the icon. Colours from the Grey card
// look, lifted a little to read on the green glass.

// Select, Place and Volume: the things you put in the level.
class dock-obj {
    state[group-hovered] = { fill = #dce5e01f; };
}

class dock-obj-on {
    fill = #dce5e0;
    border-color = #dce5e0;
    state[group-hovered] = { fill = #e1e9e5; };
}

class dock-icon-obj {
    font = "Lucide";
    font-size = 18px;
    font-color = #dce5e0;
    media[min-width = 1280px] = { font-size = 24px; };
    media[min-width = 2200px] = { font-size = 32px; };
}

class dock-key-obj {
    fill = #afb8b4;
}

// Sculpt and Spline: the ground.
class dock-ter {
    state[group-hovered] = { fill = #d6a46c1f; };
}

class dock-ter-on {
    fill = #d6a46c;
    border-color = #d6a46c;
    state[group-hovered] = { fill = #dcb282; };
}

class dock-icon-ter {
    font = "Lucide";
    font-size = 18px;
    font-color = #d6a46c;
    media[min-width = 1280px] = { font-size = 24px; };
    media[min-width = 2200px] = { font-size = 32px; };
}

class dock-key-ter {
    fill = #aa8659;
}

// Paint and Scatter: what grows on it.
class dock-grow {
    state[group-hovered] = { fill = #a2cb6b1f; };
}

class dock-grow-on {
    fill = #a2cb6b;
    border-color = #a2cb6b;
    state[group-hovered] = { fill = #b0d381; };
}

class dock-icon-grow {
    font = "Lucide";
    font-size = 18px;
    font-color = #a2cb6b;
    media[min-width = 1280px] = { font-size = 24px; };
    media[min-width = 2200px] = { font-size = 32px; };
}

class dock-key-grow {
    fill = #82a459;
}

// Light.
class dock-light {
    state[group-hovered] = { fill = #edc95e1f; };
}

class dock-light-on {
    fill = #edc95e;
    border-color = #edc95e;
    state[group-hovered] = { fill = #f0d176; };
}

class dock-icon-light {
    font = "Lucide";
    font-size = 18px;
    font-color = #edc95e;
    media[min-width = 1280px] = { font-size = 24px; };
    media[min-width = 2200px] = { font-size = 32px; };
}

class dock-key-light {
    fill = #bca24e;
}

// Audio.
class dock-aud {
    state[group-hovered] = { fill = #bf9ff21f; };
}

class dock-aud-on {
    fill = #bf9ff2;
    border-color = #bf9ff2;
    state[group-hovered] = { fill = #c9adf4; };
}

class dock-icon-aud {
    font = "Lucide";
    font-size = 18px;
    font-color = #bf9ff2;
    media[min-width = 1280px] = { font-size = 24px; };
    media[min-width = 2200px] = { font-size = 32px; };
}

class dock-key-aud {
    fill = #9882c2;
}

// Water.
class dock-wat {
    state[group-hovered] = { fill = #63b6e41f; };
}

class dock-wat-on {
    fill = #63b6e4;
    border-color = #63b6e4;
    state[group-hovered] = { fill = #7ac1e8; };
}

class dock-icon-wat {
    font = "Lucide";
    font-size = 18px;
    font-color = #63b6e4;
    media[min-width = 1280px] = { font-size = 24px; };
    media[min-width = 2200px] = { font-size = 32px; };
}

class dock-key-wat {
    fill = #5194b7;
}

class dock-icon-on {
    font = "Lucide";
    font-size = 18px;
    font-color = $dock_ink;
    media[min-width = 1280px] = { font-size = 24px; };
    media[min-width = 2200px] = { font-size = 32px; };
}

class dock-name {
    font = "Lato Bold";
    font-size = 12px;
    font-color = $ink;
    media[min-width = 1280px] = { font-size = 13px; };
    media[min-width = 2200px] = { font-size = 17px; };
}

class dock-name-on {
    font = "Lato Bold";
    font-size = 12px;
    font-color = $dock_ink;
    media[min-width = 1280px] = { font-size = 13px; };
    media[min-width = 2200px] = { font-size = 17px; };
}

// The tool's shortcut.
class dock-key {
    width = 16px;
    height = 14px;
    align-items = "center";
    justify = "center";
    border-radius = 5px;
    media[min-width = 1280px] = { width = 21px; height = 18px; border-radius = 6px; };
    media[min-width = 2200px] = { width = 28px; height = 24px; border-radius = 8px; };
}

class dock-key-label {
    font = "Lato Bold";
    font-size = 9px;
    font-color = $dock_ink;
    media[min-width = 1280px] = { font-size = 11px; };
    media[min-width = 2200px] = { font-size = 14px; };
}

// Centred on the icons' row, not on the whole dock.
class dock-sep {
    width = 1px;
    height = 20px;
    margin-top = 4px;
    fill = $rule;
    margin-left = 4px;
    margin-right = 4px;
    media[min-width = 1280px] = { height = 26px; margin-top = 6px; };
    media[min-width = 2200px] = { height = 34px; margin-top = 8px; };
}

// A ToolButton: the chip, the icon and the folding name in a row. Its own spacers set the gaps, so the name
// opens smoothly instead of a gap appearing at once.
class tool-button {
    direction = "horizontal";
    align-items = "center";
    justify = "start";
    gap = 0px;
}

class tool-name {
    font = "Lato Bold";
    font-size = 12px;
    font-color = $ink;
}

// A button that leads with its key, as KeyChip lays it out: the chip, then the label.
class key-button {
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    padding-left = 4px;
    padding-right = 9px;
}

class key-chip {
    height = 17px;
    padding-left = 5px;
    padding-right = 5px;
    align-items = "center";
    justify = "center";
    border-radius = 4px;
    fill = $chip;
}

// A menu item's chip. ContextMenu sizes every chip in a menu, and each keyless item's key-chip-gap, to the
// widest key, so the item labels line up.
class key-chip-on-card {
    fill = $chip;
}

class key-chip-gap {
    height = 1px;
}

// ---------------------------------------------------------------- menus

// The menu bar's menus and the right-click menus: the panels' glass, near opaque so a panel under one stays
// out of the way, inside their hairline rim.
component dropdown {
    padding = 5px;
    gap = 1px;
    fill = $menu_bg;
    border-width = 1px;
    border-color = $glass_edge;
    border-radius = 10px;
    background-blur = { method = dual_kawase; strength = 5; };
}

component dropdown-item {
    min-height = 30px;
    padding-left = 10px;
    padding-right = 16px;
    fill = $clear;
    border-color = $clear;
    border-radius = 6px;
    cursor = "pointer";
    state[hovered] = { fill = $surface_hover; };
}

// After key-button, so a row with a chip keeps the same insets as one without.
class context-menu-item {
    gap = 10px;
    padding-left = 10px;
    padding-right = 16px;
}

class menu-sep {
    height = 1px;
    fill = $rule;
    margin-top = 4px;
    margin-bottom = 4px;
}

class key-chip-label {
    font-size = 10px;
    font-color = $chip_ink;
}

class key-chip-label-on-quiet {
    font-color = $chip_ink;
}

// Save's chip while there are unsaved changes.
class key-chip-lit {
    fill = $lit;
}

class key-chip-label-lit {
    font-color = $lit_ink;
}

class button-tail {
    width = 0px;
    height = 0px;
}

// ---------------------------------------------------------------- viewport header

class hud-row {
    direction = "horizontal";
    align-items = "center";
    gap = 4px;
}

class hud-group {
    direction = "horizontal";
    align-items = "center";
    gap = 2px;
    padding = 2px;
    border-radius = 10px;
}

class hud-btn {
    min-height = 26px;
    padding-left = 4px;
    padding-right = 7px;
    padding-top = 2px;
    padding-bottom = 2px;
    fill = $clear;
    border-color = $clear;
    border-radius = 8px;
}

// The view-mode dropdown: the mode's name and a chevron, evenly inset.
class hud-select {
    gap = 5px;
    padding-left = 10px;
    padding-right = 8px;
}

class hud-chevron {
    font-size = 12px;
    margin-top = 1px;
}

class hud-col {
    direction = "vertical";
    gap = 1px;
    padding = 6px;
    border-radius = 8px;
}

class hud-mono {
    font-size = 11px;
    font-color = $ink;
}

// ---------------------------------------------------------------- panels

class panel-head {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 8px;
    min-height = 26px;
}

class panel-title {
    font = "Lato Bold";
    font-size = 14px;
    grow = 1;
}

class list-scroll {
    width = 100%;
    grow = 1;
}

class list-col {
    width = 100%;
    direction = "vertical";
    gap = 5px;
}

class group {
    width = 100%;
    gap = 1px;
}

class group-head {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    min-height = 26px;
    padding-left = 8px;
    padding-right = 2px;
    border-radius = 6px;
    state[hovered] = { fill = $surface; };
}

// A group's name. Not a section-title: its top margin would push the name below the count.
class group-title {
    font = "Lato Bold";
    font-size = 12px;
    font-color = $ink;
}

class group-count {
    font-size = 11px;
    font-color = $mute;
}

class add-btn {
    width = 22px;
    min-height = 22px;
    padding-left = 0px;
    padding-right = 0px;
    padding-top = 0px;
    padding-bottom = 0px;
    fill = $clear;
    border-color = $clear;
    border-radius = 6px;
}

class mat-row {
    width = 100%;
    min-height = 26px;
    direction = "horizontal";
    align-items = "center";
    justify = "start";
    gap = 8px;
    padding-left = 8px;
    padding-right = 8px;
    border-radius = 6px;
    fill = $clear;
    border-color = $clear;
    cursor = "pointer";
    state[hovered] = { fill = $surface; };
}

class mat-name {
    font-size = 13px;
}

class mark-name {
    width = 0px;
    grow = 1;
    direction = "horizontal";
}

class prop-row {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    min-height = 22px;
}

class prop-label {
    width = 80px;
    shrink = 0;
    font-size = 12px;
    font-color = $dim;
}

class prop-slider {
    grow = 1;
    height = 14px;
}

class prop-num {
    width = 0px;
    grow = 1;
    height = 24px;
}

class prop-text {
    width = 0px;
    grow = 1;
    height = 24px;
}

class prop-key {
    width = 80px;
    height = 24px;
}

// A Graphics panel setting: its name over its choices.
class option-col {
    width = 100%;
    margin-top = 5px;
    direction = "vertical";
    gap = 4px;
}

class option-label {
    font-size = 12px;
    font-color = $dim;
}

class mode-row {
    width = 100%;
    direction = "horizontal";
    gap = 4px;
    wrap = true;
}

class mode-btn {
    grow = 1;
    gap = 6px;
    padding-left = 6px;
    padding-right = 6px;
    min-height = 24px;
}

// Five presets in one row.
class preset-btn {
    padding-left = 3px;
    padding-right = 3px;
}

// A road's lanes from left to right, each as wide as its share of the road.
class lane-strip {
    width = 100%;
    height = 52px;
    direction = "horizontal";
    gap = 2px;
}

class lane {
    width = 0px;
    height = 100%;
    direction = "vertical";
    justify = "center";
    gap = 4px;
    padding-left = 0px;
    padding-right = 0px;
    border-radius = 4px;
}

class lane-icon {
    font-size = 13px;
}

class lane-bus {
    fill = #c8463f66;
}

class lane-bike {
    fill = #57ab5a66;
}

class lane-parking {
    fill = #539bf54d;
}

class lane-median {
    fill = #d4a72c33;
}

class lane-emergency {
    fill = #e5534b40;
}

class lane-on {
    border-width = 2px;
    border-color = $accent;
}

// A road at a junction: the way it leaves, its name, and what one may do there.
class arm-way {
    width = 22px;
    shrink = 0;
    font = "Lato Bold";
    font-size = 11px;
    font-color = $dim;
}

class arm-name {
    width = 0px;
    grow = 1;
}

class arm-name-text {
    font-size = 12px;
}

// The marks at the ends of lanes, as they look on the roads.
class mark {
    width = 18px;
    height = 20px;
    shrink = 0;
    align-items = "center";
    justify = "center";
    border-radius = 3px;
    border-width = 2px;
}

class mark-end {
    fill = #eef3ef;
    border-color = #eef3ef;
}

class mark-start {
    fill = #101a17;
    border-color = #eef3ef;
}

class mark-open {
    fill = #ffd27a;
    border-color = #ffd27a;
}

class mark-number {
    font = "Lato Bold";
    font-size = 11px;
    font-color = #eef3ef;
}

class mark-number-dark {
    font-color = #101a17;
}

class lane-end-name {
    font = "Lato Bold";
    font-size = 12px;
    font-color = $ink;
}

class turn-off {
    opacity = 0.3;
}

class search {
    width = 100%;
    height = 24px;
}

class tree-header {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    min-height = 22px;
}

class tree-row {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 2px;
    border-radius = 6px;
    border-width = 1px;
    border-color = $clear;
}

class lead {
    border-color = $accent;
}

class tree-indent {
    height = 1px;
}

class tree-name {
    width = 0px;
    grow = 1;
    min-height = 24px;
    justify = "start";
    gap = 6px;
    padding-left = 6px;
    fill = $clear;
    border-width = 0px;
}

class tree-flag {
    width = 22px;
    min-height = 22px;
    padding-left = 0px;
    padding-right = 0px;
    fill = $clear;
    border-width = 0px;
}

// ---------------------------------------------------------------- assets

class asset-grid {
    width = 100%;
    direction = "horizontal";
    wrap = true;
    gap = 6px;
}

class asset-card {
    width = 96px;
    height = 112px;
    border-radius = 8px;
    fill = $surface;
    border-width = 1px;
    border-color = $rim;
}

class asset-card-btn {
    width = 100%;
    height = 100%;
    direction = "vertical";
    align-items = "center";
    justify = "start";
    gap = 4px;
    padding = 6px;
    fill = $clear;
    border-width = 0px;
}

class asset-thumb {
    width = 72px;
    height = 72px;
    border-radius = 6px;
}

class asset-meta {
    width = 100%;
    direction = "vertical";
    align-items = "center";
    gap = 1px;
}

class asset-name {
    font-size = 12px;
    truncate = true;
}

// The dialogs and the component cards are built in code. These classes are their whole look:
// the code only sets which classes an element has and which way its children run.

class dialog {
    gap = 10px;
    padding = 18px;
    fill = $dialog_bg;
    border-width = 1px;
    border-color = $glass_edge;
    border-radius = 12px;
}

class dialog-title {
    font = "Lato Bold";
    font-size = 17px;
    font-color = $ink;
}

class dialog-text {
    font-size = 13px;
    font-color = $dim;
}

class dialog-label {
    width = 70px;
    font-size = 13px;
    font-color = $dim;
}

class dialog-btn {
    min-height = 30px;
    padding-left = 14px;
    padding-right = 14px;
}

// The button that does what the dialog is for.
class primary {
    fill = $accent;
    border-color = $accent;
    state[hovered] = { fill = $accent_lit; };
}

class component-card {
    width = 100%;
    gap = 6px;
    padding = 8px;
    fill = $surface;
    border-width = 1px;
    border-color = $rim;
    border-radius = 10px;
}

// A component whose plugin isn't loaded: shown read-only.
class component-card-unloaded {
    border-color = #c8463f80;
}

class component-head {
    width = 100%;
    align-items = "center";
    gap = 6px;
}

class component-title {
    font = "Lato Bold";
    font-size = 13px;
    font-color = $ink;
}

class component-category {
    grow = 1;
    font-size = 11px;
    font-color = $mute;
}

class component-remove {
    width = 22px;
    min-height = 22px;
    padding-left = 0px;
    padding-right = 0px;
    fill = $clear;
    border-color = $clear;
    state[hovered] = { fill = $danger; };
}

class component-group {
    font = "Lato Bold";
    font-size = 11px;
    font-color = $dim;
    margin-top = 4px;
}

class component-nested {
    width = 100%;
    gap = 4px;
    padding-left = 10px;
}

class component-raw {
    width = 100%;
    font-size = 11px;
    font-color = $mute;
    wrap = true;
}

class component-browse {
    width = 26px;
    min-height = 24px;
    padding-left = 0px;
    padding-right = 0px;
}

// An enum field's button, which opens the list of values.
class prop-choice {
    width = 0px;
    grow = 1;
    min-height = 24px;
}

// A name that may be too long is cut at its end only.
class from-start {
    justify = "start";
    padding-left = 8px;
}

class asset-graph {
    align-items = "center";
    justify = "center";
    fill = $field_bg;
}

class asset-graph-icon {
    font = "Lucide";
    font-size = 30px;
    font-color = $dim;
}

// ---------------------------------------------------------------- node graphs

// Between the side panels, or up to the window's edge where one is hidden. Its height is dragged.
class graph-panel {
    position = "absolute";
    left = 236px;
    right = 288px;
    bottom = 42px;
    direction = "vertical";
}

class graph-to-left {
    left = 8px;
}

class graph-to-right {
    right = 8px;
}

class graph-resize {
    width = 100%;
    height = 6px;
}

class graph-head {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    padding-left = 10px;
    padding-right = 6px;
    padding-bottom = 5px;
}

class graph-name {
    padding-left = 8px;
    padding-right = 8px;
    gap = 6px;
    fill = $clear;
    border-color = $clear;
}

class graph-title {
    font = "Lato Bold";
    font-size = 14px;
}

class graph-problems {
    gap = 5px;
}

class graph-warnings {
    border-color = $lit;
}

class graph-errors {
    border-color = $danger_lit;
}

class graph-problem-icon {
    font-color = $lit;
}

class graph-problem-error {
    font-color = $danger_lit;
}

class graph-running {
    font-size = 12px;
    font-color = $lit;
}

class graph-body {
    width = 100%;
    height = 0px;
    grow = 1;
    direction = "horizontal";
}

class graph-canvas {
    width = 0px;
    grow = 1;
    height = 100%;
    fill = $field_bg;
    border-radius = 11px;
}

// The text field over the value that is being typed.
class graph-field {
    fill = #0f1714;
    border-color = $accent;
    border-radius = 5px;
    padding = 3px;
}

class graph-variables {
    width = 206px;
    height = 100%;
    direction = "vertical";
    gap = 4px;
    padding-left = 8px;
    padding-right = 2px;
    padding-bottom = 6px;
}

class graph-variables-head {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    min-height = 24px;
    padding-right = 8px;
}

class graph-variable {
    width = 100%;
    direction = "vertical";
    gap = 3px;
    padding-bottom = 4px;
}

class graph-variable-row {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 3px;
}

class graph-variable-type {
    width = 88px;
    min-height = 22px;
    padding-left = 6px;
    padding-right = 6px;
}

class graph-live {
    grow = 1;
    padding-left = 6px;
    font-size = 12px;
    font-color = $lit;
}

// An object's graph that is switched off.
class graph-off {
    opacity = 0.55;
}

class graph-open {
    width = 0px;
    grow = 1;
    min-height = 24px;
    justify = "start";
    gap = 6px;
    padding-left = 4px;
    fill = $clear;
    border-color = $clear;
}

// The list that nodes, graphs and objects are picked from.
class search-menu {
    width = 270px;
    gap = 5px;
}

class search-rows {
    width = 100%;
    height = 250px;
}

class search-row {
    width = 100%;
    min-height = 24px;
    justify = "start";
    gap = 8px;
    padding-left = 8px;
    padding-right = 8px;
    border-radius = 6px;
    fill = $clear;
    border-color = $clear;
}

class search-row-on {
    fill = $accent_tint;
}

class search-group {
    font = "Lato Bold";
    font-size = 11px;
    font-color = $mute;
    margin-top = 5px;
    margin-bottom = 1px;
}

class search-swatch {
    width = 7px;
    height = 7px;
    border-radius = 4px;
}

class search-hint {
    width = 100%;
    height = 30px;
    font-size = 11px;
    font-color = $dim;
    wrap = true;
}

// ---------------------------------------------------------------- file dialogs

// FileSelection keeps its own layout; these rules recolour it (FileSelection.ThemeFromHost). They use its
// property names, so each replaces the rule it overrides. Icons name their font: component label's would win.
class file-location {
    border-radius = 8px;
    background = $field_bg;
}

class file-location-rule {
    background = $rule;
}

class file-crumb-link {
    cursor = "pointer";
    state[hovered] = { background = $surface_hover; };
}

class file-crumb-icon {
    font = "Lucide";
    font-color = $dim;
}

class file-crumb-label {
    font-color = $dim;
}

class file-crumb-label-current {
    font-color = $ink;
}

class file-crumb-chevron {
    font = "Lucide";
    font-color = $mute;
}

class file-list {
    border-radius = 8px;
    background = $field_bg;
}

class file-row {
    cursor = "pointer";
}

class file-row-idle {
    background = $clear;
    state[hovered] = { background = $surface_hover; };
}

class file-row-selected {
    background = $accent_tint;
    state[hovered] = { background = $accent_tint_lit; };
}

class file-row-folder {
    font = "Lucide";
    font-color = $ink;
}

class file-row-icon {
    font = "Lucide";
    font-color = $dim;
}

class file-row-name {
    font-color = $ink;
}

class file-row-date {
    font-color = $mute;
}

class file-list-empty-label {
    font-color = $dim;
}

class file-list-note-label {
    font-color = $mute;
}

class file-overwrite-icon {
    font = "Lucide";
    font-color = $lit;
}

class file-overwrite-label {
    font-color = $dim;
}

class file-ext-label {
    font-color = $mute;
}

// The picker's up and close buttons, and its file-type chip.
class icon-button {
    min-height = 28px;
    padding-left = 6px;
    padding-right = 6px;
    fill = $clear;
    border-color = $clear;
    state[hovered] = { fill = $surface_hover; };
}

class icon-button-icon {
    font = "Lucide";
    font-size = 15px;
    font-color = $dim;
}

class info-chip {
    height = 20px;
    padding-left = 7px;
    padding-right = 7px;
    align-items = "center";
    border-radius = 5px;
    fill = $chip;
}

class info-chip-label {
    font-size = 11px;
    font-color = $chip_ink;
}

// ---------------------------------------------------------------- agents

class agents {
    width = 100%;
    min-height = 0px;
    direction = "vertical";
    gap = 6px;
}

class agents-head {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    min-height = 26px;
    padding-left = 8px;
    padding-right = 2px;
}

class agents-title {
    font = "Lato Bold";
    font-size = 12px;
}

class agents-small {
    font-size = 11px;
}

class small-switch {
    width = 30px;
    height = 18px;
    border-radius = 9px;
    knob-size = 14px;
    on-fill = $accent;
    off-fill = #ffffff38;
    knob-color = $ink;
}

class agents-text {
    width = 100%;
    font-size = 12px;
    font-color = $dim;
    wrap = true;
}

class agents-empty {
    width = 100%;
    direction = "vertical";
    gap = 3px;
    padding-left = 8px;
    padding-right = 8px;
    padding-bottom = 6px;
}

class agents-problem {
    width = 100%;
    direction = "vertical";
    gap = 8px;
    padding = 8px;
    fill = #c8463f38;
    border-width = 1px;
    border-color = $danger_lit;
    border-radius = 8px;
}

class agents-problem-row {
    width = 100%;
    direction = "horizontal";
    align-items = "start";
    gap = 7px;
}

class agents-problem-icon {
    font-size = 14px;
    font-color = #ff8d85;
}

class agents-problem-text {
    width = 0px;
    grow = 1;
    font-size = 12px;
    wrap = true;
}

class agents-address {
    width = 100%;
    height = 24px;
    direction = "horizontal";
    align-items = "center";
    padding-left = 8px;
    fill = $field_bg;
    border-width = 1px;
    border-color = $rim;
    border-radius = 6px;
}

class agents-url {
    font-color = $chip_ink;
}

// A button that is only text until the pointer is on it.
class agents-link {
    min-height = 22px;
    gap = 4px;
    padding-left = 3px;
    padding-right = 6px;
    padding-top = 0px;
    padding-bottom = 0px;
    fill = $clear;
    border-color = $clear;
    border-radius = 6px;
}

class agents-list {
    width = 100%;
    direction = "vertical";
    gap = 3px;
}

class agent-card {
    width = 100%;
    direction = "vertical";
    gap = 6px;
    border-radius = 9px;
}

class agent-card-open {
    padding = 5px;
    fill = $surface;
}

class agent-picture {
    width = 100%;
    height = 111px;
    cursor = "pointer";
    border-radius = 6px;
}

class agent-picture-image {
    width = 100%;
    height = 100%;
    border-radius = 6px;
}

class agent-picture-tag {
    position = "absolute";
    left = 6px;
    top = 6px;
}

class agent-foot {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    padding-left = 4px;
}

class agent-follow {
    gap = 5px;
    padding-left = 7px;
    padding-right = 9px;
}

class agent-row {
    width = 100%;
    height = 36px;
    justify = "start";
    gap = 8px;
    padding-left = 3px;
    padding-right = 4px;
    padding-top = 0px;
    padding-bottom = 0px;
    fill = $clear;
    border-width = 0px;
    border-radius = 6px;
}

class agent-thumb {
    width = 50px;
    height = 30px;
    shrink = 0;
    border-radius = 4px;
}

class agent-no-picture {
    align-items = "center";
    justify = "center";
    fill = $surface;
}

class agent-lines {
    width = 0px;
    grow = 1;
    direction = "vertical";
    gap = 3px;
}

class agent-line {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
}

class agent-time {
    shrink = 0;
    font-size = 11px;
    font-color = $dim;
}

class agent-doing {
    font-color = $chip_ink;
}

// The left panel's tabs share its width.
class tab-slot {
    width = 0px;
    grow = 1;
}

class tab-btn {
    grow = 1;
    padding-left = 0px;
    padding-right = 0px;
    min-height = 24px;
}

// People tab
class people-wrap {
    width = 100%;
    wrap = true;
}

class people-buttons {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
}

class half-btn {
    width = 0px;
    grow = 1;
    padding-left = 4px;
    padding-right = 4px;
}

class people-field {
    width = 0px;
    grow = 1;
}

class people-knock {
    width = 100%;
    direction = "vertical";
    gap = 6px;
    padding = 8px;
    fill = $surface;
    border-width = 1px;
    border-color = $accent;
    border-radius = 8px;
}

class people-bar {
    width = 184px;
    height = 6px;
    fill = $field_bg;
    border-radius = 3px;
}

class people-bar-done {
    height = 6px;
    fill = $accent;
    border-radius = 3px;
}

class person-row {
    width = 100%;
    height = 36px;
    direction = "horizontal";
    align-items = "center";
    gap = 8px;
    padding-left = 4px;
}

class person-initial {
    width = 24px;
    height = 24px;
    shrink = 0;
    align-items = "center";
    justify = "center";
    border-radius = 12px;
}

class person-you {
    padding-right = 6px;
}

class person-btn {
    width = 26px;
    min-height = 26px;
    shrink = 0;
    padding-left = 0px;
    padding-right = 0px;
}

class nearby-card {
    width = 100%;
    height = 104px;
    shrink = 0;
    fill = $surface;
    border-radius = 8px;
}

class nearby-picture {
    width = 100%;
    height = 100%;
    border-radius = 8px;
}

class nearby-strip {
    z-index = 1;
    position = "absolute";
    left = 0px;
    bottom = 0px;
    width = 100%;
    height = 42px;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    padding-left = 8px;
    padding-right = 6px;
    fill = #0b1014d9;
    border-radius = 8px;
}

// An agent's name on its own colour, wherever it shows.
class agent-tag {
    height = 18px;
    direction = "horizontal";
    align-items = "center";
    gap = 4px;
    padding-left = 6px;
    padding-right = 6px;
    border-radius = 3px;
}

class agent-row-tag {
    max-width = 100%;
    height = 15px;
    padding-left = 5px;
    padding-right = 5px;
}

class agent-tag-name {
    font = "Lato Bold";
    font-size = 11px;
    font-color = $dock_ink;
}

class agent-tag-word {
    font-size = 11px;
    font-color = $dock_ink;
}

class agents-feed {
    width = 100%;
    direction = "vertical";
}

class agent-call {
    width = 100%;
    min-height = 25px;
    justify = "start";
    gap = 8px;
    padding-left = 8px;
    padding-right = 6px;
    padding-top = 0px;
    padding-bottom = 0px;
    fill = $clear;
    border-width = 0px;
    border-radius = 6px;
}

class agent-call-icon {
    width = 14px;
    font = "Lucide";
    font-size = 13px;
}

// Takes the room that is left in its row, and cuts its text off there.
class agent-cell {
    width = 0px;
    grow = 1;
    direction = "horizontal";
}

class agent-error {
    font-color = #ffb1ab;
}

// Over the whole scene, under the panels.
class over-view {
    z-index = -8;
    position = "absolute";
    left = 0px;
    right = 0px;
    top = 0px;
    bottom = 0px;
}

class follow-frame {
    border-width = 3px;
}

class follow-note {
    direction = "horizontal";
    align-items = "center";
    gap = 8px;
}

class agent-mark {
    position = "absolute";
    left = 0px;
    top = 0px;
    direction = "vertical";
    align-items = "start";
}

class agent-stem {
    width = 1.5px;
    height = 12px;
    margin-left = 8px;
}

var ink = #e6ebf0
var dim = #98a3ad
var panel_bg = #12161ee0
var bar_bg = #0e1219ec
var surface_bg = #1b2230d8
var surface_hover = #253044e8
var rim = #ffffff20
var accent = #4c6bcc
var accent_lit = #6482de
var danger = #b84242
var danger_lit = #d45454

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
    fill = $surface_bg;
    border-radius = 6px;
    border-width = 1px;
    border-color = $rim;
    padding-left = 10px;
    padding-right = 10px;
    padding-top = 4px;
    padding-bottom = 4px;
    cursor = "pointer";
    state[hovered] = { fill = $surface_hover; };
}

component slider {
    height = 14px;
}

component numeric-input {
    height = 24px;
    font = "Lato Regular";
    font-size = 12px;
    font-color = $ink;
    fill = #0c1017;
    border-radius = 4px;
    border-width = 1px;
    border-color = $rim;
}

class editor-root {
    width = 100%;
    height = 100%;
    direction = "vertical";
}

class top-bar {
    width = 100%;
    height = 40px;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    padding-left = 10px;
    padding-right = 10px;
    fill = $bar_bg;
    border-width = 1px;
    border-color = $rim;
}

class bar-sep {
    width = 1px;
    height = 20px;
    fill = $rim;
    margin-left = 4px;
    margin-right = 4px;
}

class spacer {
    grow = 1;
}

class btn-text {
    font-size = 13px;
}

class btn-small {
    font-size = 12px;
}

class tool-btn {
    padding-left = 12px;
    padding-right = 12px;
}

class active {
    fill = $accent;
    state[hovered] = { fill = $accent_lit; };
}

class danger-btn {
    fill = $danger;
    state[hovered] = { fill = $danger_lit; };
}

class middle-row {
    width = 100%;
    grow = 1;
    direction = "horizontal";
}

class side-panel {
    width = 244px;
    height = 100%;
    direction = "vertical";
    gap = 8px;
    padding = 10px;
    fill = $panel_bg;
    border-width = 1px;
    border-color = $rim;
}

class viewport-hole {
    grow = 1;
    height = 100%;
}

class section-title {
    font = "Lato Bold";
    font-size = 11px;
    font-color = $dim;
    margin-top = 6px;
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

class mat-row {
    width = 100%;
    min-height = 28px;
    direction = "horizontal";
    align-items = "center";
    justify = "start";
    gap = 8px;
    padding-left = 8px;
    padding-right = 8px;
    border-radius = 6px;
    fill = $surface_bg;
    cursor = "pointer";
    state[hovered] = { fill = $surface_hover; };
}

class mat-name {
    font-size = 13px;
}

class prop-row {
    width = 100%;
    direction = "horizontal";
    align-items = "center";
    gap = 6px;
    min-height = 22px;
}

class prop-label {
    width = 76px;
    font-size = 12px;
    font-color = $dim;
}

class prop-slider {
    grow = 1;
    height = 14px;
}

class prop-num {
    grow = 1;
    height = 24px;
}

class mode-row {
    width = 100%;
    direction = "horizontal";
    gap = 4px;
}

class mode-btn {
    grow = 1;
    padding-left = 4px;
    padding-right = 4px;
    min-height = 24px;
}

class status-bar {
    width = 100%;
    height = 28px;
    direction = "horizontal";
    align-items = "center";
    gap = 12px;
    padding-left = 10px;
    padding-right = 10px;
    fill = $bar_bg;
    border-width = 1px;
    border-color = $rim;
}

class status-text {
    font-size = 12px;
    font-color = $dim;
}

class fps-label {
    font = "Lato Bold";
    font-size = 12px;
    font-color = $dim;
}

class full-btn {
    width = 100%;
}

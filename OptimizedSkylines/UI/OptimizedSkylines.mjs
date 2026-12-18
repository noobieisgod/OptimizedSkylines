/*!
 * Cities: Skylines II UI Module
 * Id: OptimizedSkylines
 * Author: Optimized Skylines
 * Version: 0.2.0
 * Dependencies:
 */
const { createElement: h, Fragment, useState, useRef, useEffect } = window.React;
const { bindValue, useValue, trigger } = window["cs2/api"];
const { FloatingButton, Tooltip, Portal } = window["cs2/ui"];
const { useLocalization } = window["cs2/l10n"];
const group = "OptimizedSkylines";
const controls = bindValue(group, "controls", -1);

function PerformanceMenu() {
    const state = useValue(controls);
    return state < 0 ? null : h(Controls, { state });
}

function Controls({ state }) {
    const { translate } = useLocalization();
    const label = (id, fallback) => translate(group + "." + id, fallback);
    const [open, setOpen] = useState(false);
    const anchor = useRef(null);
    const panel = useRef(null);
    const close = () => {
        setOpen(false);
        anchor.current?.querySelector("button")?.focus();
    };
    useEffect(() => {
        if (!open) return;
        panel.current?.querySelector("button")?.focus();
        const outside = event => {
            if (!panel.current?.contains(event.target) && !anchor.current?.contains(event.target)) setOpen(false);
        };
        const escape = event => {
            if (event.key !== "Escape") return;
            event.preventDefault();
            event.stopPropagation();
            close();
        };
        document.addEventListener("mousedown", outside, true);
        document.addEventListener("keydown", escape, true);
        return () => {
            document.removeEventListener("mousedown", outside, true);
            document.removeEventListener("keydown", escape, true);
        };
    }, [open]);

    const title = label("title", "Optimized Skylines");
    const row = (bit, action, name, hint) => {
        const on = (state & bit) !== 0;
        return h("button", {
            type: "button", className: "os15-row", "aria-pressed": on,
            onClick: () => trigger(group, action, !on)
        },
            h("div", { style: { flex: 1, minWidth: 0, marginRight: "10rem" } },
                h("div", null, name),
                h("div", { style: { color: "#c4d8e4", fontSize: "13rem", marginTop: "4rem" } }, hint)),
            h("span", { className: on ? "os15-on" : "os15-off", "aria-hidden": true },
                on ? label("on", "On") : label("off", "Off")));
    };
    return h(Fragment, null,
        h("div", { ref: anchor, style: { pointerEvents: "auto" } },
            h(Tooltip, { tooltip: title },
                h(FloatingButton, {
                    src: "Media/Glyphs/SimulationSpeed3.svg", tinted: true,
                    "aria-label": title, "aria-expanded": open, "aria-haspopup": "dialog",
                    selected: open, onClick: () => setOpen(!open)
                }))),
        open && h(Portal, null,
            h("div", { ref: panel, className: "os15-panel", role: "dialog", "aria-label": title },
                h("style", null, styles),
                h("div", { className: "os15-title" }, h("span", null, title),
                    h("button", { type: "button", "aria-label": label("close", "Close"),
                        onClick: close }, "×")),
                state & 1 ? h(Fragment, null,
                    row(2, "setCpu", label("cpu", "CPU optimizations"),
                        label("cpuHint", "Simulation, pathfinding, audio and UI")),
                    row(4, "setGpu", label("gpu", "GPU optimizations"),
                        label("gpuHint", "Rendering, animation and FPS limits")))
                    : h("div", { style: { padding: "16rem" } },
                        label("disabled", "Enable the mod in Options to use these controls.")))));
}

const styles = `
.os15-panel {
    position: absolute; left: 18rem; top: 86rem; width: 386rem; pointer-events: auto;
    color: white; background-color: rgba(22,36,47,0.97); border-radius: 8rem;
    box-shadow: 0 5rem 16rem rgba(0,0,0,0.42); font-size: 16rem; overflow: hidden;
}
.os15-title, .os15-row {
    display: flex; flex-direction: row; align-items: center; justify-content: space-between;
    padding: 14rem 16rem; width: 100%; color: white; font-weight: 500;
}
.os15-title { background-color: #304858; font-size: 18rem; padding: 9rem 16rem; }
.os15-panel button { border: none; background-color: transparent; }
.os15-title button { width: 30rem; height: 30rem; padding: 0; color: white; font-size: 24rem; }
.os15-panel .os15-row { text-align: left; border-top: 1px solid rgba(255,255,255,0.06); }
.os15-panel button:hover, .os15-panel button:focus { background-color: #375567; }
.os15-panel button:focus { background-color: #346079; }
.os15-on, .os15-off { padding: 5rem 12rem; border-radius: 16rem; min-width: 60rem; text-align: center; }
.os15-on { background-color: #66d7e9; color: #102634; }
.os15-off { background-color: #485864; color: white; }
`;

export default function register(registry) {
    registry.append("GameTopLeft", PerformanceMenu);
}

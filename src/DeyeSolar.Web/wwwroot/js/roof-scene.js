// Fixed east/north/up world frame. Only the house bearing and optional house magnification can change.
const states = new WeakMap();
const ns = "http://www.w3.org/2000/svg";
const world = { yaw: 0, elevation: 32, zoom: 1 };
const clamp = (value, min, max) => Math.max(min, Math.min(max, value));
const finitePoint = point => Array.isArray(point) && point.length === 3 && point.every(Number.isFinite);
const radians = degrees => degrees * Math.PI / 180;

function project(point, camera) {
    const yaw = radians(camera.yaw), elevation = radians(camera.elevation);
    const horizontal = point[0] * Math.cos(yaw) - point[1] * Math.sin(yaw);
    const depth = point[0] * Math.sin(yaw) + point[1] * Math.cos(yaw);
    return { x: 180 + horizontal * camera.zoom, y: 180 + (depth * Math.sin(elevation) - point[2] * Math.cos(elevation)) * camera.zoom,
        depth: depth * Math.cos(elevation) + point[2] * Math.sin(elevation) };
}

function element(document, name, className, attributes = {}) {
    const node = document.createElementNS(ns, name);
    node.setAttribute("class", className);
    for (const [key, value] of Object.entries(attributes)) node.setAttribute(key, String(value));
    return node;
}

function draw(state) {
    const { svg, root, scene } = state;
    const camera = { ...world, zoom: state.zoom };
    if (!scene || !Array.isArray(scene.faces)) return;
    const document = svg.ownerDocument, content = document.createDocumentFragment();
    const skyPoint = point => project(point, world);
    const projected = points => points.map(point => project(point, camera));
    const coordinates = points => projected(points).map(point => `${point.x.toFixed(3)},${point.y.toFixed(3)}`).join(" ");
    const skyCoordinates = points => points.map(skyPoint).map(point => `${point.x.toFixed(3)},${point.y.toFixed(3)}`).join(" ");
    const line = (points, className, sky = false) => {
        if (Array.isArray(points) && points.length > 1 && points.every(finitePoint))
            content.appendChild(element(document, "polyline", className, { points: sky ? skyCoordinates(points) : coordinates(points), fill: "none" }));
    };
    if (Array.isArray(scene.ground) && scene.ground.length > 2 && scene.ground.every(finitePoint))
        content.appendChild(element(document, "polygon", "roof-scene-ground", { points: skyCoordinates(scene.ground) }));
    for (const axis of scene.axes ?? []) line(axis, "roof-scene-axis", true);
    // Positive camera depth is nearer the viewer. Coplanar PV tiles stay with
    // their roof so a parent polygon cannot paint over its own far-side cells.
    const validFaces = scene.faces.filter(face => ["wall", "roof", "vertical", "panel"].includes(face.kind) && Array.isArray(face.points) && face.points.length > 2 && face.points.every(finitePoint));
    const roofs = new Set(validFaces.filter(face => ["roof", "vertical"].includes(face.kind) && face.roof > 0).map(face => face.roof));
    const cameraVector = [Math.sin(radians(camera.yaw)) * Math.cos(radians(camera.elevation)), Math.cos(radians(camera.yaw)) * Math.cos(radians(camera.elevation)), Math.sin(radians(camera.elevation))];
    const visible = face => {
        if (face.kind === "panel" || face.kind === "vertical") return true; // Upright arrays can be inspected from either side.
        const a = face.points[0];
        for (let i = 1; i < face.points.length - 1; ++i) {
            const b = face.points[i].map((value, axis) => value - a[axis]), c = face.points[i + 1].map((value, axis) => value - a[axis]);
            const normal = [b[1] * c[2] - b[2] * c[1], b[2] * c[0] - b[0] * c[2], b[0] * c[1] - b[1] * c[0]];
            const length = Math.hypot(...normal);
            if (length > 0) return normal.reduce((sum, value, axis) => sum + value * cameraVector[axis], 0) / length > 1e-10;
        }
        return false;
    };
    const groups = validFaces.filter(face => !(face.kind === "panel" && roofs.has(face.roof)) && visible(face))
        .map(face => ({ ...face, depth: projected(face.points).reduce((sum, point) => sum + point.depth, 0) / face.points.length }))
        .sort((left, right) => left.depth - right.depth);
    const addFace = face => content.appendChild(element(document, "polygon", `roof-scene-face roof-scene-${face.kind}`, { points: coordinates(face.points), "data-roof": face.roof }));
    for (const face of groups) {
        addFace(face);
        if (face.kind === "roof" || face.kind === "vertical") for (const tile of validFaces.filter(item => item.kind === "panel" && item.roof === face.roof)) addFace(tile);
    }
    for (const sceneLine of scene.lines ?? []) {
        if (["ridge", "grid", "bearing"].includes(sceneLine.kind)) line(sceneLine.points, `roof-scene-line roof-scene-${sceneLine.kind}`);
    }
    for (const path of scene.sunPaths ?? []) {
        line(path, "roof-scene-sun-path", true);
        if (Array.isArray(path) && path.length > 4 && path.every(finitePoint)) for (const fraction of [1 / 3, 2 / 3]) {
            const index = Math.min(path.length - 2, Math.floor(path.length * fraction));
            const point = skyPoint(path[index]), next = skyPoint(path[index + 1]);
            const angle = Math.atan2(next.y - point.y, next.x - point.x) * 180 / Math.PI;
            content.appendChild(element(document, "path", "roof-scene-sun-direction", { d: "M-5 -4L0 0L-5 4", transform: `translate(${point.x} ${point.y}) rotate(${angle})`, fill: "none" }));
        }
    }
    for (const point of scene.crossings ?? []) {
        if (!finitePoint(point)) continue;
        const location = skyPoint(point);
        content.appendChild(element(document, "circle", "roof-scene-crossing", { cx: location.x, cy: location.y, r: 3 }));
    }
    if (finitePoint(scene.sunNow)) {
        const point = skyPoint(scene.sunNow);
        const sun = element(document, "g", "roof-scene-sun-current", { transform: `translate(${point.x} ${point.y})` });
        sun.appendChild(element(document, "circle", "", { r: 8 }));
        sun.appendChild(element(document, "path", "", { d: "M0 -14V-11M0 11V14M-14 0H-11M11 0H14M-10 -10L-8 -8M8 8L10 10M-10 10L-8 8M8 -8L10 -10", fill: "none" }));
        content.appendChild(sun);
    }
    const visibleRoofNumbers = new Set(groups.filter(face => ["roof", "vertical", "panel"].includes(face.kind)).map(face => face.roof));
    for (const label of scene.labels ?? []) {
        if (!finitePoint(label.point) || !["roof", "cardinal"].includes(label.kind)) continue;
        if (label.kind === "roof" && Number.isFinite(Number(label.text)) && !visibleRoofNumbers.has(Number(label.text))) continue;
        let point = label.kind === "cardinal" ? skyPoint(label.point) : project(label.point, camera);
        if (label.kind === "roof") {
            const face = groups.find(face => ["roof", "vertical"].includes(face.kind) && face.roof === Number(label.text));
            if (face) {
                const polygon = projected(face.points), corner = polygon.reduce((lowest, p) => p.y > lowest.y ? p : lowest);
                const centerX = polygon.reduce((sum, p) => sum + p.x, 0) / polygon.length;
                point = { x: corner.x + Math.sign(corner.x - centerX) * 6, y: corner.y + 14 };
                content.appendChild(element(document, "polyline", "roof-scene-label-line", { points: `${corner.x},${corner.y} ${point.x},${point.y - 5}`, fill: "none" }));
            }
        }
        const text = element(document, "text", `roof-scene-label ${label.kind === "roof" ? "roof-scene-number" : "roof-scene-cardinal"}`, { x: point.x, y: point.y, "text-anchor": "middle", "dominant-baseline": "middle" });
        text.textContent = String(label.text ?? "");
        content.appendChild(text);
    }
    svg.replaceChildren(content);
    svg.setAttribute("data-yaw", String(camera.yaw));
    svg.setAttribute("data-elevation", String(camera.elevation));
    svg.setAttribute("data-zoom", String(camera.zoom));

    svg.setAttribute("data-direction-editing", String(Boolean(state.orientation?.enabled && !state.orientation.disabled)));
    root.classList.add("scene-ready");
}

function schedule(state) {
    if (state.frame !== null) return;
    state.frame = state.window.requestAnimationFrame(() => { state.frame = null; if (!state.disposed) draw(state); });
}

function setZoom(state, zoom) {
    state.zoom = clamp(zoom, .7, 1.14);
    schedule(state);
}

// Keep reset and rotations in one ordered queue, including on slow connections.
function changeDirection(state, delta, reset = false) {
    if (state.disposed || !state.orientation?.enabled || state.orientation.disabled) return;
    if (reset) {
        state.directionPending = 0;
        state.directionReset = true;
    } else if (Number.isFinite(delta)) state.directionPending += delta;
    const pump = () => {
        if (state.disposed || state.directionInFlight || !state.orientation?.enabled || state.orientation.disabled) return;
        const resetting = state.directionReset;
        const amount = clamp(Math.trunc(state.directionPending), -360, 360);
        if (!resetting && !amount) return;
        if (resetting) state.directionReset = false;
        else state.directionPending -= amount;
        const epoch = state.directionEpoch, bridge = state.orientation.bridge;
        state.directionInFlight = true;
        Promise.resolve().then(() => {
            if (state.disposed || state.directionEpoch !== epoch || !state.orientation?.enabled || state.orientation.disabled) return;
            return resetting ? bridge.invokeMethodAsync("ResetHouse") : bridge.invokeMethodAsync("RotateHouse", amount);
        })
            .catch(() => { if (state.directionEpoch === epoch) { state.directionPending = 0; state.directionReset = false; } })
            .finally(() => { state.directionInFlight = false; pump(); });
    };
    pump();
}

function action(state, name) {
    switch (name) {
        case "house-left":
        case "house-right":
            if (!state.orientation?.enabled || state.orientation.disabled) return false;
            changeDirection(state, name === "house-right" ? 10 : -10);
            return true;
        case "house-reset":
            if (!state.orientation?.enabled || state.orientation.disabled) return false;
            changeDirection(state, 0, true); return true;
        case "zoom-in": setZoom(state, state.zoom * 1.14); return true;
        case "zoom-out": setZoom(state, state.zoom / 1.14); return true;
        case "reset": setZoom(state, 1); return true;
        default: return false;
    }
}

export function mount(root, scene) {
    if (states.has(root)) { update(root, scene); return; }
    const svg = root.querySelector("svg.roof-scene-interactive");
    if (!svg) return;
    const state = { root, svg, scene, window: svg.ownerDocument.defaultView, zoom: 1, frame: null,
        gesture: null, listeners: [], disposed: false, previousTouchAction: svg.style.touchAction,
        orientation: null, directionEpoch: 0, directionPending: 0, directionReset: false, directionInFlight: false };
    const listen = (target, name, handler, options) => { target.addEventListener(name, handler, options); state.listeners.push(() => target.removeEventListener(name, handler, options)); };
    const end = event => {
        if (state.gesture?.pointerId !== event.pointerId) return;
        state.gesture = null;
        if (svg.hasPointerCapture?.(event.pointerId)) svg.releasePointerCapture(event.pointerId);
    };
    listen(svg, "pointerdown", event => {
        if (event.button !== 0 || !state.orientation?.enabled || state.orientation.disabled || state.gesture) return;
        event.preventDefault();
        state.gesture = { pointerId: event.pointerId, x: event.clientX, carry: 0 };
        try { svg.setPointerCapture(event.pointerId); } catch { state.gesture = null; }
    });
    listen(svg, "pointermove", event => {
        const gesture = state.gesture;
        if (gesture?.pointerId !== event.pointerId) return;
        const width = svg.getBoundingClientRect?.().width || 360;
        const movement = gesture.carry + (event.clientX - gesture.x) * 240 / width;
        const degrees = Math.trunc(movement);
        gesture.x = event.clientX;
        gesture.carry = movement - degrees;
        if (degrees) changeDirection(state, degrees);
    });
    for (const name of ["pointerup", "pointercancel", "lostpointercapture"]) listen(svg, name, end);
    listen(svg, "keydown", event => {
        if (event.altKey || event.ctrlKey || event.metaKey) return;
        const name = { ArrowLeft: "house-left", ArrowRight: "house-right", "+": "zoom-in", "=": "zoom-in", "-": "zoom-out", "_": "zoom-out", Home: "reset" }[event.key];
        if (name && action(state, name)) { event.preventDefault(); event.stopPropagation(); }
    });
    listen(root, "click", event => {
        const button = event.target.closest?.("[data-roof-action]");
        if (button && root.contains(button) && !button.disabled && action(state, button.dataset.roofAction)) event.preventDefault();
    });
    svg.style.touchAction = "pan-y";
    states.set(root, state);
    draw(state);
}

export function update(root, scene) {
    const state = states.get(root);
    if (!state) { mount(root, scene); return; }
    state.scene = scene;
    schedule(state);
}

export function updateOrientation(root, scene, enabled, disabled, bridge, bearing) {
    const state = states.get(root);
    if (!state || state.disposed) return;
    state.scene = scene;
    configureOrientation(root, enabled, disabled, bridge, bearing);
}

export function configureOrientation(root, enabled, disabled, bridge, bearing) {
    const state = states.get(root);
    if (!state || state.disposed) return;
    const next = { enabled: Boolean(enabled), disabled: Boolean(disabled), bridge, bearing };
    if (!state.orientation || state.orientation.enabled !== next.enabled || state.orientation.disabled !== next.disabled || state.orientation.bridge !== bridge) {
        state.directionEpoch++;
        state.directionPending = 0;
        state.directionReset = false;
        if (state.gesture && state.svg.hasPointerCapture?.(state.gesture.pointerId)) state.svg.releasePointerCapture(state.gesture.pointerId);
        state.gesture = null;
    }
    state.orientation = next;
    if (!enabled || disabled) { state.directionPending = 0; state.directionReset = false; }
    schedule(state);
}

export function dispose(root) {
    const state = states.get(root);
    if (!state) return;
    state.disposed = true;
    state.directionPending = 0;
    if (state.frame !== null) state.window.cancelAnimationFrame(state.frame);
    for (const remove of state.listeners) remove();
    if (state.gesture && state.svg.hasPointerCapture?.(state.gesture.pointerId)) state.svg.releasePointerCapture(state.gesture.pointerId);
    state.gesture = null;
    state.svg.style.touchAction = state.previousTouchAction;
    state.svg.replaceChildren();
    root.classList.remove("scene-ready");
    states.delete(root);
}

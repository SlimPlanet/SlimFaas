// Observe the production renderer and real EventSource; do not replace either.
export function observeCanvas() {
  const observation = window.__traffic = { frames: [], events: [], state: null };
  const NativeEventSource = window.EventSource;
  window.EventSource = class extends NativeEventSource {
    constructor(...args) {
      super(...args);
      this.addEventListener('state', e => { observation.state = JSON.parse(e.data); });
      for (const type of ['activity', 'activity_batch']) this.addEventListener(type, e => {
        const value = JSON.parse(e.data);
        observation.events.push(...(Array.isArray(value) ? value : [value]));
        observation.events = observation.events.slice(-5000);
      });
    }
  };
  let frame, path = [];
  const proto = CanvasRenderingContext2D.prototype;
  const watched = context => context.canvas.classList.contains('traffic-canvas__surface');
  const wrap = (name, observe) => {
    const original = proto[name];
    proto[name] = function(...args) { if (watched(this)) observe.call(this, ...args); return original.apply(this, args); };
  };
  wrap('fillRect', function() {
    observation.links = [];
    frame = { time: performance.now(), markers: [], waiting: false };
    observation.frames.push(frame);
    if (observation.frames.length > 10_000) observation.frames.shift();
  });
  wrap('beginPath', function() { path = []; });
  wrap('arc', function(x, y, radius) { path.push({ arc: true, x, y, radius }); });
  wrap('roundRect', function(x, y, width, height) { if (Math.abs(width * this.getTransform().a / devicePixelRatio - 10) < 0.01) path.push({ data: true, rect: true, x, y, width, height }); });
  wrap('rect', function(x, y, width, height) { path.push({ rect: true, x, y, width, height }); });
  wrap('moveTo', function(x, y) { path.push({ x, y }); });
  wrap('lineTo', function(x, y) { path.push({ x, y }); });
  wrap('quadraticCurveTo', function(cx, cy, x, y) { path.push({ cx, cy, x, y }); });
  wrap('fillText', function(text) {
    if (frame && text === 'Waiting for a ready replica') frame.waiting = true;
    if (frame?.markers.length && /^×\d+$/.test(text)) frame.markers.at(-1).count = Number(text.slice(1));
  });
  for (const method of ['fill', 'stroke']) wrap(method, function() {
    if (!frame) return;
    if (method === 'stroke' && this.globalAlpha === 0.5 && path.length >= 2) observation.links.push(path);
    const scale = this.getTransform().a / devicePixelRatio;
    const circle = path.length === 1 && path[0].arc && Math.abs(path[0].radius * scale - 4) < 0.01;
    const data = path.length === 1 && path[0].data;
    const square = path.length === 1 && path[0].rect && Math.abs(path[0].width * scale - 8) < 0.01;
    const diamond = path.length === 4 && path.every(p => !p.arc) && Math.abs((path[1].x - path[3].x) * scale - 10) < 0.01;
    if (circle || diamond || square || data) frame.markers.push({
      x: path[0].x + ((square || data) ? path[0].width / 2 : 0), y: diamond ? path[1].y : path[0].y + ((square || data) ? path[0].height / 2 : 0),
      shape: data ? 'data' : diamond ? 'diamond' : square ? 'square' : 'circle', color: method === 'fill' ? this.fillStyle : this.strokeStyle, outlined: method === 'stroke', count: 1,
    });
  });
}

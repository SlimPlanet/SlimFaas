import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import * as d3 from 'd3';
import type { NetworkActivityEvent } from '../types.ts';
import { selectedEvent, type MapNode, type MapGroup, type Topology } from '../lib/topology.ts';

import { TrafficPlayback, displayPath, markerProgress, type Speed } from '../lib/traffic.ts';
import { capacityLabel, capacityStates, dispatchShare, occupancy, remainingSlots } from '../lib/admission';
import { lifecycleColor } from '../lib/podObservation';
import { compactLabel } from '../lib/dashboard';
import { CLEARANCE, pointAlong, TrafficRoutes, type RoutePoint } from '../lib/trafficRoutes.ts';
import { drawSymbol } from '../lib/canvasSymbols.ts';

interface Props {
  topology: Topology; events: NetworkActivityEvent[]; visibleEvents: NetworkActivityEvent[];
  dataAvailable?: boolean; wakeable: ReadonlySet<string>; onWake?: (name: string) => void; cooling?: ReadonlySet<string>;
  activitySession: number; speed: Speed; eventType: string; isolate: boolean; selected: string | null;
  onSelect: (id: string) => void; paused: boolean;
}
interface Camera { zoom: (factor: number) => void; fit: () => void; focus: (id: string) => void }

const DETAIL_ZOOM = 0.48;

function boxBounds(group: MapGroup, zoom: number) {
  const width = zoom < DETAIL_ZOOM ? Math.min(group.width, 220 / zoom) : group.width;
  const height = zoom < DETAIL_ZOOM ? Math.min(group.height, 90 / zoom) : group.height;
  return { x: group.x + (group.width - width) / 2, y: group.y + (group.height - height) / 2, width, height };
}

function drawName(context: CanvasRenderingContext2D, group: MapGroup, box: ReturnType<typeof boxBounds>,
  k: number, header: boolean, compact: boolean) {
  const width = box.width * k, height = box.height * k;
  const padding = header ? 12 : width * 0.06;
  const available = width - 2 * padding;
  const fullName = group.kind === 'external' ? 'External callers' : group.label;
  const label = compactLabel(fullName, Math.max(10, Math.floor(width / 8) - 3));
  context.font = '600 13px system-ui';
  const size = Math.min(13, height * 0.35, 13 * available / Math.max(1, context.measureText(label).width));
  context.font = `600 ${size / k}px system-ui`;
  if (!header) context.textAlign = 'center';
  context.fillText(label, box.x + (header ? padding / k : box.width / 2),
    box.y + (header ? (compact ? 30 : 38) : height / 2 + size * 0.34) / k, available / k);
  context.textAlign = 'left';
}

export default function TrafficCanvas(props: Props) {
  const [wakeButtons, setWakeButtons] = useState<{ name: string; x: number; y: number }[]>([]);
  const [hoverId, setHoverId] = useState('');
  const hovered = props.topology.byId.get(hoverId);
  const [activityStatus, setActivityStatus] = useState('Waiting for live activity');
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const camera = useRef<Camera | null>(null);
  const current = useRef(props);
  const dirty = useRef(true);
  const [playback] = useState(() => new TrafficPlayback());
  current.current = props;
  useLayoutEffect(() => {
    playback.update(props.events, props.activitySession, props.paused || document.hidden, performance.now(), props.topology,
      props.speed, props.eventType, props.selected, props.isolate, props.dataAvailable);
    dirty.current = true;
  }, [props.events, props.activitySession, props.paused, props.topology, props.speed, props.eventType, props.selected, props.isolate, props.visibleEvents, props.dataAvailable]);

  useEffect(() => {
    const canvas = canvasRef.current!;
    const context = canvas.getContext('2d');
    if (!context) return;
    const selection = d3.select(canvas);
    let transform = d3.zoomIdentity;
    let width = 0, height = 0, frame = 0;
    const routes = new TrafficRoutes();
    let previousModel: Topology | null = null;
    let index = d3.quadtree<MapNode>().x(n => n.x).y(n => n.y);
    let initialized = false;
    let fittedWorkloads = false;
    let lastStatusAt = 0;
    const motion = window.matchMedia('(prefers-reduced-motion: reduce)');
    const css = getComputedStyle(canvas);
    const colors = {
      job: css.getPropertyValue('--job').trim(), function: css.getPropertyValue('--color-primary').trim(),
      slimfaas: css.getPropertyValue('--color-primary').trim(), queue: css.getPropertyValue('--warning').trim(),
      sets: css.getPropertyValue('--data-access').trim(), files: css.getPropertyValue('--data-access').trim(),
      stream: css.getPropertyValue('--job').trim(),
      external: css.getPropertyValue('--muted').trim(), ink: css.getPropertyValue('--ink').trim(),
      success: css.getPropertyValue('--success').trim(), danger: css.getPropertyValue('--danger').trim(), soft: css.getPropertyValue('--soft').trim(),
      line: css.getPropertyValue('--line').trim(), background: css.getPropertyValue('--surface').trim(),
    };
    const instanceColors = { starting: colors.queue, ready: colors.success, finishing: colors.job,
      crash: colors.danger, succeeded: css.getPropertyValue('--completed').trim(), unknown: colors.external };
    const capacityColors = { success: colors.success, warning: colors.queue, danger: colors.danger, muted: colors.external };
    const scalingColors = { ScaleUp: colors.function, ScaleDown: colors.job, Hold: colors.queue,
      Stable: colors.success, Pending: colors.queue, Failed: colors.danger };
    const messageColor = (kind: string) => kind === 'data' ? colors.sets : kind === 'publication' ? colors.job : kind === 'queue' ? colors.queue : kind === 'reply' ? colors.external : colors.function;
    const stateColor = (state?: string) => state === 'Sleeping' ? colors.external : state === 'Starting' || state === 'Scaling' ? colors.queue : state === 'Error' ? colors.danger : colors.success;
    const zoom = d3.zoom<HTMLCanvasElement, unknown>().scaleExtent([0.001, 12])
      .on('zoom', event => { transform = event.transform; setHoverId(''); dirty.current = true; });
    selection.call(zoom).on('dblclick.zoom', null);
    const setTransform = (x: number, y: number, k: number) => selection.call(zoom.transform, d3.zoomIdentity.translate(x, y).scale(k));
    let focusedBlock: string | undefined;
    const fit = () => {
      focusedBlock = undefined;
      const model = current.current.topology;
      // Leave space for the bottom controls even when the last column fills the viewport.
      const k = Math.max(0.001, Math.min((width - 64) / model.width, (height - 112) / model.height, 1));
      setTransform((width - model.width * k) / 2, (height - model.height * k) / 2, k);
    };
    camera.current = {
      fit, zoom: factor => selection.call(zoom.scaleBy, factor),
      focus: id => {
        const n = current.current.topology.byId.get(id);
        if (!n) return;
        if (n.parent) { setTransform(width / 2 - n.x * 2, height / 2 - n.y * 2, 2); return; }
        // Cycle through occupied blocks on explicit focus. Fitting every block at
        // once can hide all the circles below the detail zoom on a phone.
        const blocks = current.current.topology.groups.filter(g =>
          (g.id === id || g.continuationOf === id) && g.children.length > 0);
        const index = blocks.findIndex(g => g.id === focusedBlock);
        const group = blocks.length ? blocks[(index + 1) % blocks.length] : n as MapGroup;
        focusedBlock = group.id;
        const margin = group.kind === 'function' && width < 500 ? 8 : 100;
        const k = Math.max(.001, Math.min((width - margin) / group.width, (height - 100) / group.height, 1.5));
        setTransform(width / 2 - (group.x + group.width / 2) * k, height / 2 - (group.y + group.height / 2) * k, k);
      },
    };
    const resize = new ResizeObserver(() => {
      width = canvas.clientWidth; height = canvas.clientHeight;
      const ratio = window.devicePixelRatio || 1;
      canvas.width = Math.round(width * ratio); canvas.height = Math.round(height * ratio);
      if (!initialized && width && height) { fit(); initialized = true; }
      dirty.current = true;
    });
    resize.observe(canvas);

    const hit = (event: MouseEvent) => {
      const bounds = canvas.getBoundingClientRect();
      const [x, y] = transform.invert([event.clientX - bounds.left, event.clientY - bounds.top]);
      const node = transform.k >= DETAIL_ZOOM ? index.find(x, y, Math.max(8, 14 / transform.k)) : undefined;
      if (node) return node;
      const card = current.current.topology.groups.find(group => {
        const box = boxBounds(group, transform.k);
        return x >= box.x && x <= box.x + box.width && y >= box.y && y <= box.y + box.height;
      });
      return card?.continuationOf ? current.current.topology.byId.get(card.continuationOf) : card;
    };
    const click = (event: MouseEvent) => {
      if (event.defaultPrevented) return;
      const node = hit(event);
      if (!node) return;
      canvas.focus({ preventScroll: true });
      current.current.onSelect(node.id);
    };
    canvas.addEventListener('click', click);
    const hoverNode = (event: MouseEvent) => setHoverId(hit(event)?.id ?? '');
    const clearHover = () => setHoverId('');
    canvas.addEventListener('mousemove', hoverNode);
    canvas.addEventListener('mouseleave', clearHover);
    const keydown = (event: KeyboardEvent) => {
      if (event.key === '+' || event.key === '=') camera.current?.zoom(1.4);
      else if (event.key === '-') camera.current?.zoom(1 / 1.4);
      else if (event.key === 'Home') fit();
      else if (['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(event.key)) {
        const dx = event.key === 'ArrowLeft' ? 60 : event.key === 'ArrowRight' ? -60 : 0;
        const dy = event.key === 'ArrowUp' ? 60 : event.key === 'ArrowDown' ? -60 : 0;
        setTransform(transform.x + dx, transform.y + dy, transform.k);
      } else return;
      event.preventDefault();
    };
    canvas.addEventListener('keydown', keydown);

    const position = (id: string) => {
      const model = current.current.topology;
      let n = model.byId.get(id);
      if (!n) return null;
      if (n.parent && transform.k < DETAIL_ZOOM) n = model.byId.get(n.tile ?? n.parent)!;
      const group = n as MapGroup;
      return { owner: n.tile ?? n.parent ?? n.id, x: n.x + (n.parent ? 0 : group.width / 2), y: n.y + (n.parent ? 0 : group.height / 2) };
    };
    let wakeLayout: { model: Topology; transform: typeof transform; names: ReadonlySet<string>; width: number; height: number } | null = null;
    const draw = (now: number) => {
      frame = requestAnimationFrame(draw);
      const { topology: model, events, visibleEvents, activitySession, speed, eventType, isolate, selected, paused, dataAvailable } = current.current;
      if (model !== previousModel) {
        routes.update(model.groups);
        index = d3.quadtree<MapNode>().x(n => n.x).y(n => n.y).addAll(model.nodes.filter(n => n.parent));
        // The canvas can mount before the first SSE state arrives. Fit that first
        // workload inventory once, then preserve the user's camera on refreshes.
        if (!fittedWorkloads && model.groups.some(g => g.kind === 'function' || g.kind === 'job')) {
          if (initialized) fit();
          fittedWorkloads = true;
        }
        previousModel = model; dirty.current = true;
      }
      if (current.current.onWake && (wakeLayout?.model !== model || wakeLayout.transform !== transform ||
          wakeLayout.names !== current.current.wakeable || wakeLayout.width !== width || wakeLayout.height !== height)) {
        wakeLayout = { model, transform, names: current.current.wakeable, width, height };
        const buttons = [];
        for (const group of model.groups) {
          if (group.kind !== 'function' || group.continuationOf || !current.current.wakeable.has(group.label) ||
              group.width * transform.k < 165 || group.height * transform.k < 82) continue;
          const [x, y] = transform.apply([group.x + group.width, group.y]);
          if (x > 65 && x <= width && y >= 0 && y < height - 32) buttons.push({ name: group.label, x: x - 68, y: y + 4 });
        }
        setWakeButtons(buttons);
      }
      const hadMarkers = playback.markers.size > 0 || playback.arrivals.size > 0;
      playback.update(events, activitySession, paused || document.hidden, now, model, speed, eventType, selected, isolate, dataAvailable);
      const animations = [...playback.markers.values()];
      if (hadMarkers && !animations.length) dirty.current = true;
      if (now - lastStatusAt > 250) {
        const count = animations.reduce((total, marker) => total + marker.count, 0);
        setActivityStatus(`${motion.matches ? 'Static activity · ' : ''}${count.toLocaleString()} events / ${animations.length} markers · grouped by route and type${playback.omitted ? ` · ${playback.omitted.toLocaleString()} not animated (visual limit)` : ''}`);
        lastStatusAt = now;
      }
      if (!dirty.current && !animations.length && !playback.arrivals.size) return;
      dirty.current = false;
      const ratio = window.devicePixelRatio || 1;
      context.setTransform(ratio, 0, 0, ratio, 0, 0);
      context.fillStyle = colors.background; context.fillRect(0, 0, width, height);
      context.translate(transform.x, transform.y); context.scale(transform.k, transform.k);
      const k = transform.k;
      const [left, top] = transform.invert([0, 0]), [right, bottom] = transform.invert([width, height]);
      const visible = (x: number, y: number, w = 0, h = 0) => x + w >= left && y + h >= top && x <= right && y <= bottom;

      const strokePath = (path: RoutePoint[]) => {
        if (path.length < 2) return;
        context.beginPath();
        context.moveTo(path[0].x, path[0].y);
        for (let i = 1; i < path.length; i++) {
          const point = path[i];
          if (point.control) {
            const end = path[++i];
            context.quadraticCurveTo(point.x, point.y, end.x, end.y);
          } else context.lineTo(point.x, point.y);
        }
        context.stroke();
      };
      context.lineJoin = 'round';
      // Keep instance destinations; collapse their screen positions only at overview zoom.
      const edges = new Map<string, { from: string; to: string; count: number; kind: string; highlighted: boolean }>();
      for (const event of visibleEvents.slice(-1500)) {
        const kind = playback.visualKind(event);
        if (kind === null) continue;
        const path = displayPath(model, event, selected);
        for (let i = 1; i < path.length; i++) {
          const key = JSON.stringify([path[i - 1], path[i], kind]);
          const edge = edges.get(key);
          if (edge) { edge.count++; edge.highlighted ||= selectedEvent(model, event, selected); }
          else edges.set(key, { from: path[i - 1], to: path[i], count: 1, kind, highlighted: selectedEvent(model, event, selected) });
        }
      }
      for (const edge of edges.values()) {
        const a = position(edge.from), b = position(edge.to);
        if (!a || !b) continue;
        context.globalAlpha = selected && !edge.highlighted ? 0.15 : 0.5;
        context.strokeStyle = messageColor(edge.kind);
        context.lineWidth = Math.min(CLEARANCE, Math.min(4, 1 + Math.log10(edge.count)) / k);
        strokePath(routes.between(a, b));
      }
      context.globalAlpha = 1;

      for (const group of model.groups) {
        if (!visible(group.x, group.y, group.width, group.height)) continue;
        const actorId = group.continuationOf ?? group.id;
        const compact = ['queue', 'stream', 'sets', 'files'].includes(group.kind);
        const box = boxBounds(group, k);
        const { x: boxX, y: boxY, width: boxWidth, height: boxHeight } = box;
        context.fillStyle = group.state === 'Sleeping' ? colors.soft : '#fff'; context.strokeStyle = selected === actorId ? colors[group.kind] : colors.line;
        context.lineWidth = Math.min(10, (selected === actorId ? 2 : 1) / k);
        context.beginPath(); context.roundRect(boxX, boxY, boxWidth, boxHeight, Math.min(16 / k, 24)); context.fill(); context.stroke();
        const admission = group.functionAdmission;
        const header = boxWidth * k > (compact ? 80 : 100) && boxHeight * k > 45;
        context.fillStyle = header ? colors.ink : colors[group.kind];
        drawName(context, group, box, k, header, compact);
        if (header) {
          const symbol = group.kind === 'function' ? 'power' : group.kind === 'queue' || group.kind === 'external' || group.kind === 'stream' || group.kind === 'sets' || group.kind === 'files' ? group.kind : null;
          context.strokeStyle = group.state ? stateColor(group.state) : colors[group.kind];
          if (symbol) drawSymbol(context, symbol, boxX + 10 / k, boxY + 4 / k, (compact ? 14 : 18) / k);
          context.fillStyle = colors[group.kind]; context.font = `600 ${11 / k}px system-ui`;
          const inset = (symbol ? 35 : 12) / k;
          const kindLabel = group.continuationOf ? 'MORE REPLICAS' : group.extraReplicas
            ? `FUNCTION · +${group.extraReplicas} ON MAP` : group.kind.toUpperCase();
          context.fillText(kindLabel, boxX + inset, boxY + (compact ? 14 : 19) / k, boxWidth - inset - 6 / k);
          // Keep the first replica row fixed. Reveal the reason only when both lines fit above it.
          const scaling = group.scaling;
          if (scaling && k >= 0.62) {
            context.font = `700 ${13 / k}px system-ui`;
            context.fillStyle = scalingColors[scaling.action];
            context.fillText(scaling.heading, boxX + 12 / k, boxY + 56 / k, boxWidth - 24 / k);
            if (k >= 0.8) {
              context.font = `${12 / k}px system-ui`;
              context.fillStyle = colors.ink;
              context.fillText(scaling.detail, boxX + 12 / k, boxY + 72 / k, boxWidth - 24 / k);
            }
          }
          const annotationY = boxY + (group.kind === 'function' ? 32 : 0) / k;
          const annotation = group.scheduleLabel ?? (k >= 1.35 && group.requestLabel ? (admission ? 'Resource requests · ' : 'Requests · ') + group.requestLabel : undefined);
          if (annotation && boxHeight * k > 95 && boxWidth * k > 155) {
            context.font = `${11 / k}px system-ui`; context.fillStyle = colors.external;
            context.fillText(annotation, boxX + 12 / k, annotationY + 55 / k, boxWidth - 24 / k);
          }
          if (admission && k >= 1.35) {
            context.font = `600 ${11 / k}px system-ui`;
            context.fillStyle = colors.ink;
            context.fillText(`HTTP · ${admission.Waiting} waiting here · ${remainingSlots(admission)}`,
              boxX + 12 / k, annotationY + 75 / k, boxWidth - 24 / k);
            context.font = `${11 / k}px system-ui`; context.fillStyle = colors.external;
            context.fillText(`Circle · lifecycle     Bar · in flight / limit     Sent · this gateway, ${admission.WindowSeconds} s`, boxX + 12 / k, annotationY + 91 / k, boxWidth - 24 / k);
          }
          if (boxHeight * k > (group.deadLetterCount !== undefined ? 65 : compact ? 53 : 68)) {
            context.font = `${11 / k}px system-ui`;
            const footerY = boxY + boxHeight - (compact ? 8 : 12) / k;
            if (group.deadLetterCount !== undefined) {
              context.fillStyle = colors.queue;
              context.fillText(`Async · ${group.queueLength === undefined ? 'unknown' : `${group.queueLength} queued`}`,
                boxX + 12 / k, footerY - (boxHeight * k < 75 ? 13 : 18) / k, boxWidth - 24 / k);
              context.fillStyle = colors.danger;
              context.fillText(`DLQ · ${group.deadLetterCount} retained`, boxX + 12 / k, footerY, boxWidth - 24 / k);
            } else if (group.state) {
              const badgeWidth = context.measureText(group.state).width + 14 / k;
              context.strokeStyle = stateColor(group.state); context.lineWidth = 1 / k;
              context.fillStyle = colors.background;
              context.beginPath(); context.roundRect(boxX + 10 / k, footerY - 13 / k, badgeWidth, 18 / k, 9 / k); context.fill(); context.stroke();
              context.fillStyle = stateColor(group.state); context.fillText(group.state, boxX + 17 / k, footerY);
              const remaining = boxWidth - badgeWidth - 30 / k;
              if (remaining * k > 45) {
                context.fillStyle = colors.external;
                context.fillText(group.status.slice(group.state.length + 3), boxX + badgeWidth + 17 / k, footerY, remaining);
              }
            } else {
              context.fillStyle = colors.external;
              context.fillText(group.status, boxX + 12 / k, footerY, boxWidth - 24 / k);
            }
          }
        }
        if (boxWidth * k > 140 && boxHeight * k > 115 && (group.kind === 'queue' || group.kind === 'external')) {
          context.strokeStyle = colors[group.kind];
          const size = Math.min(48, boxHeight * k - 70);
          drawSymbol(context, group.kind, boxX + boxWidth / 2 - size / 2 / k, boxY + (44 + (boxHeight * k - 70 - size) / 2) / k, size / k);
        }
        if (k < DETAIL_ZOOM) continue;
        for (const child of group.children) {
          if (!visible(child.x - 17, child.y - 17, 34, 34)) continue;
          context.fillStyle = instanceColors[lifecycleColor(child.lifecycle ?? 'Unknown')];
          context.beginPath();
          if (group.kind === 'job') context.roundRect(child.x - 7, child.y - 7, 14, 14, 3);
          else context.arc(child.x, child.y, 7, 0, Math.PI * 2);
          context.fill(); context.globalAlpha = 1;
          if (child.role === 'Leader') {
            context.strokeStyle = colors.success; context.lineWidth = 1.5 / k;
            context.beginPath(); context.moveTo(child.x - 6, child.y - 10); context.lineTo(child.x - 6, child.y - 17);
            context.lineTo(child.x - 2, child.y - 13); context.lineTo(child.x, child.y - 19);
            context.lineTo(child.x + 2, child.y - 13); context.lineTo(child.x + 6, child.y - 17);
            context.lineTo(child.x + 6, child.y - 10); context.closePath(); context.stroke();
            context.font = `600 ${10 / k}px system-ui`; context.textAlign = 'center';
            context.fillText('Leader', child.x, child.y + 15 / k); context.textAlign = 'left';
          }
          const arrival = playback.arrivals.get(child.id);
          if (arrival && now >= arrival - 1000) {
            context.strokeStyle = colors.success; context.lineWidth = 2 / k;
            context.beginPath(); context.arc(child.x, child.y, 10, 0, Math.PI * 2); context.stroke();
          }
          // Keep the lifecycle circle and routing geometry unchanged. The bar is
          // utilization, while its label comes from the gateway's admission decision.
          if (child.admission) {
            const pod = child.admission, state = capacityStates[pod.State];
            const resources = child.requestLabel === 'Unavailable' ? 'CPU / RAM unavailable' : child.requestLabel;
            const color = capacityColors[state.tone];
            const roomy = group.grid?.roomy;
            const labelWidth = roomy && group.grid ? group.width / group.grid.columns - 8 : 31;
            const size = roomy ? 14 : 12;
            const barWidth = roomy ? 36 : 24;
            const bar = (width: number, fill: string) => {
              context.fillStyle = fill;
              context.beginPath(); context.roundRect(child.x - barWidth / 2, child.y + 10, width, 2.5, 1.25); context.fill();
            };
            bar(barWidth, colors.line);
            const used = occupancy(pod);
            if (used > 0) bar(barWidth * used, color);
            context.textAlign = 'center';
            context.fillStyle = '#fff';
            const fontSize = Math.min(size, 10 * k);
            context.font = `600 ${fontSize / k}px system-ui`;
            // Never squeeze a ratio into the circle or move it when the limit changes.
            // A four-row overflow block can fit below 1.35× on a phone. Roomy
            // cells still fit the counter and name at 1× if we omit the sent line.
            const showCounter = k >= (roomy ? 1 : 1.35);
            const counter = showCounter ? `${pod.InFlight ?? '?'}/${pod.Limit ?? '?'}` : '';
            context.fillText(state.icon, child.x, child.y + fontSize * .35 / k, 12);
            if (showCounter || k >= 1.25) {
              context.fillStyle = color;
              context.font = `600 ${roomy ? Math.min(13 / k, 11) : 11 / k}px system-ui`;
              // Dense rows have only one line above the circle until zoomed in.
              if (!roomy && showCounter) {
                context.fillText(counter, child.x, child.y - 10, 32);
                if (k >= 3.5) context.fillText(state.label, child.x, child.y - 10 - 14 / k, labelWidth);
              } else {
                context.fillText(state.label, child.x, child.y - 10, labelWidth);
                if (showCounter) context.fillText(counter, child.x, child.y + 12.5 + 13 / k, labelWidth);
              }
            }
            if (roomy && admission && showCounter) {
              const baseline = child.y + 12.5 + 27 / k;
              context.fillStyle = colors.ink;
              context.font = `600 ${12 / k}px system-ui`;
              context.fillText(compactLabel(child.label, 20), child.x, baseline, labelWidth);
              if (k >= 1.35) {
                context.fillStyle = colors.function;
                context.font = `${12 / k}px system-ui`;
                context.fillText(`${pod.Dispatches} sent · ${dispatchShare(pod, admission)}`, child.x, baseline + 14 / k, labelWidth);
              }
              if (resources && k >= 2.8) {
                context.fillStyle = colors.external;
                context.fillText(resources, child.x, baseline + 28 / k, labelWidth);
              }
            } else if (k >= 2.8) {
              context.fillStyle = colors.ink;
              context.font = `${11 / k}px system-ui`;
              const baseline = child.y + 12.5 + 12 / k;
              context.fillText(compactLabel(child.label, 14), child.x, baseline, 31);
              if (k >= 4.5 && resources) {
                context.fillStyle = colors.external;
                context.fillText(resources, child.x, baseline + 13 / k, 31);
              }
            }
            context.textAlign = 'left';
          } else if (k >= 2.8) {
            context.fillStyle = colors.ink; context.font = `${11 / k}px system-ui`; context.textAlign = 'center';
            const baseline = child.y + 7 + 12 / k;
            if (child.role !== 'Leader') {
              context.fillText(compactLabel(child.label, 14), child.x, baseline, 32);
            }
            if (child.requestLabel) {
              context.fillStyle = colors.external;
              const [cpu, memory] = child.requestLabel.split(' · ');
              context.fillText(cpu, child.x, baseline + 13 / k, 32);
              if (memory) context.fillText(memory, child.x, baseline + 26 / k, 32);
            }
            context.textAlign = 'left';
          }
          if (selected === child.id) {
            context.strokeStyle = colors.ink; context.lineWidth = 2 / k;
            context.beginPath(); context.arc(child.x, child.y, 10, 0, Math.PI * 2); context.stroke();
          }
        }
      }
      for (const animation of animations) {
        const positions = animation.path.map(position).filter(p => p !== null);
        if (positions.length !== animation.path.length) continue;
        if (animation.waiting && positions.length) {
          const point = positions[0];
          context.strokeStyle = colors.queue; context.lineWidth = 2 / k;
          context.beginPath(); context.arc(point.x, point.y, 9 / k, 0, Math.PI * 2); context.stroke();
          context.fillStyle = colors.ink; context.font = `${11 / k}px system-ui`;
          context.fillText('Waiting for a ready replica', point.x + 14 / k, point.y - 10 / k);
          continue;
        }
        const path = routes.through(positions);
        if (path.length < 2) continue;
        context.globalAlpha = selected && !animation.highlighted ? 0.25 : 1;
        context.fillStyle = context.strokeStyle = messageColor(animation.kind);
        // Keep even the largest marker (a 10 x 8 data packet) inside the reserved clearance.
        const unit = Math.min(1 / k, CLEARANCE / Math.hypot(5, 4));
        if (motion.matches) {
          context.lineWidth = 3 * unit;
          strokePath(path);
        }
        const { x, y } = motion.matches ? path[path.length - 1] :
          pointAlong(path, markerProgress(now, animation.start, animation.duration));
        context.beginPath();
        if (animation.kind === 'data') context.roundRect(x - 5 * unit, y - 4 * unit, 10 * unit, 8 * unit, 3 * unit);
        else if (animation.kind === 'queue') context.rect(x - 4 * unit, y - 4 * unit, 8 * unit, 8 * unit);
        else if (animation.kind === 'publication') { context.moveTo(x, y - 6 * unit); context.lineTo(x + 5 * unit, y); context.lineTo(x, y + 6 * unit); context.lineTo(x - 5 * unit, y); context.closePath(); }
        else context.arc(x, y, 4 * unit, 0, Math.PI * 2);
        if (animation.kind === 'reply') { context.lineWidth = 2 * unit; context.stroke(); } else context.fill();
        if (animation.count > 1) { context.font = `600 ${11 / k}px system-ui`; context.fillText(`×${animation.count}`, x + 8 / k, y - 6 / k); }
      }
      context.globalAlpha = 1;

    };
    const visibility = () => {
      const p = current.current;
      playback.update(p.events, p.activitySession, p.paused || document.hidden, performance.now(), p.topology, p.speed, p.eventType, p.selected, p.isolate, p.dataAvailable);
      dirty.current = true;
    };
    document.addEventListener('visibilitychange', visibility);
    frame = requestAnimationFrame(draw);
    return () => {
      document.removeEventListener('visibilitychange', visibility);
      cancelAnimationFrame(frame); resize.disconnect(); selection.on('.zoom', null);
      canvas.removeEventListener('mousemove', hoverNode); canvas.removeEventListener('mouseleave', clearHover);
      canvas.removeEventListener('click', click); canvas.removeEventListener('keydown', keydown); camera.current = null;
    };
  }, []);


  const selection = props.selected ? props.topology.byId.get(props.selected) : undefined;
  const focusLabel = selection?.kind !== 'function' ? 'Locate actor'
    : !selection.parent && (selection as MapGroup).extraReplicas ? 'Cycle replicas' : 'Show replicas';
  return <div className="traffic-canvas">
    <canvas ref={canvasRef} className="traffic-canvas__surface" tabIndex={0} aria-label="Live traffic map. Use arrow keys to pan, plus and minus to zoom, Home to fit. Open Actors to select an instance." />
    {wakeButtons.filter(button => props.wakeable.has(button.name)).map(button =>
      <button key={button.name} className="button traffic-canvas__wake" type="button" aria-label={`Wake up ${button.name}`}
        disabled={props.cooling?.has(button.name)} style={{ left: button.x, top: button.y }}
        onClick={() => props.onWake?.(button.name)}>{props.cooling?.has(button.name) ? 'Waking…' : 'Wake up'}</button>)}
    <div className="traffic-canvas__controls">
      <button type="button" className="button button--quiet" aria-label="Zoom in" onClick={() => camera.current?.zoom(1.4)}>+</button>
      <button type="button" className="button button--quiet" aria-label="Zoom out" onClick={() => camera.current?.zoom(1 / 1.4)}>−</button>
      <button type="button" className="button button--quiet" onClick={() => camera.current?.fit()}>Fit map</button>
      {props.selected && <button type="button" className="button button--quiet" onClick={() => camera.current?.focus(props.selected!)}>{focusLabel}</button>}
    </div>
    <output className="traffic-canvas__activity" aria-live="off">{activityStatus}</output>
    {hovered && <output className="traffic-canvas__hover">{[
      hovered.label, hovered.status, hovered.scaling?.heading, hovered.scaling?.detail,
      hovered.admission && capacityLabel(hovered.admission),
      hovered.admission && hovered.functionAdmission && `${hovered.admission.Dispatches} sent here (${dispatchShare(hovered.admission, hovered.functionAdmission)}) in ${hovered.functionAdmission.WindowSeconds} s`,
      hovered.requestLabel && 'Resource requests · ' + hovered.requestLabel,
    ].filter(Boolean).join(' · ')}</output>}
    <p className="traffic-canvas__hint">Scroll to zoom · Drag to explore · Select an actor to inspect</p>
  </div>;
}

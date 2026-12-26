import { test, expect } from './coverage.mjs';
import { fileURLToPath } from 'node:url';
import { resolve } from 'node:path';
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { makeFixtures, makeObservationFixture, makePyramidFixture, makeSpeechFunctions } from '../src/lib/fixtures.ts';
import { buildTopology, jobQueues, observedFunctions } from '../src/lib/topology.ts';
import { observeCanvas } from './canvas-observer.mjs';

const servers = new Map();
test.afterEach(async ({ page }) => {
  const live = servers.get(page);
  if (!live) return;
  for (const response of live.clients) response.end();
  live.server.closeAllConnections();
  await new Promise((resolve, reject) => live.server.close(error => error ? reject(error) : resolve()));
  servers.delete(page);
});

async function viewer(page, frame) {
  const root = fileURLToPath(new URL('../../wwwroot/', import.meta.url));
  await page.addInitScript(observeCanvas);
  await page.addInitScript(() => {
    window.__queueCounters = [];
    window.__mapLabels = new Set();
    const fillText = CanvasRenderingContext2D.prototype.fillText;
    CanvasRenderingContext2D.prototype.fillText = function(text, ...args) {
      if (this.canvas.classList.contains('traffic-canvas__surface')) window.__mapLabels.add(text);
      if (this.canvas.classList.contains('traffic-canvas__surface') && /^(Async|DLQ) · /.test(text)) {
        window.__queueCounters.push({ text, x: args[0], y: args[1], scale: this.getTransform().a / devicePixelRatio });
        window.__queueCounters = window.__queueCounters.slice(-20);
      }
      return fillText.call(this, text, ...args);
    };
  });
  const clients = new Set();
  const server = createServer(async (request, response) => {
    const path = new URL(request.url, 'http://localhost').pathname;
    if (path === '/status-functions-stream') {
      response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache' });
      response.write('event: state\ndata: ' + JSON.stringify(frame) + '\n\n');
      clients.add(response); response.on('close', () => clients.delete(response));
    } else if (path === '/' || path === '/slimfaas.svg' || /^\/assets\/[^/]+$/.test(path)) {
      const body = await readFile(resolve(root, path === '/' ? 'index.html' : path.slice(1)));
      response.writeHead(200, { 'Content-Type': path.endsWith('.css') ? 'text/css' : path.endsWith('.js') ? 'text/javascript' : path.endsWith('.svg') ? 'image/svg+xml' : 'text/html' });
      response.end(body);
    } else { response.writeHead(404); response.end(); }
  });
  servers.set(page, { server, clients });
  await new Promise((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve); });
  await page.goto(`http://127.0.0.1:${server.address().port}/`);
  await expect(page.getByRole('button', { name: 'Event journal (0)', exact: true })).toBeVisible();
}

function frame() {
  const fixture = makeFixtures(1, 0);
  return { Functions: fixture.functions, Jobs: [], Queues: [], SlimFaasNodes: fixture.slimFaasNodes,
    RecentActivity: [], FrontEnabled: true, DeadLetters: [], DeadLettersFrontEnabled: true, DeadLettersAccessible: true,
    Streams: [], StreamSubscriptions: [], StreamsAvailable: true, StreamsFrontEnabled: true, StreamsAccessible: true };
}
function send(page, type, data) {
  for (const response of servers.get(page).clients) response.write(`event: ${type}\ndata: ${JSON.stringify(data)}\n\n`);
}
async function state(page, frame) {
  send(page, 'state', frame);
}

test('one live queue box renders independent async and DLQ counters, including zero and removed access', async ({ page }) => {
  const data = frame();
  const name = data.Functions[0].Name;
  data.Queues = [{ Name: name, Length: 0 }];
  data.DeadLetters = [{ Function: name, CaptureEnabled: true, FunctionExists: true, Count: 3,
    OldestFailedAt: null, NewestFailedAt: null, MaxAgeSeconds: 604800, MaxLength: 10000, CapturedAt: '', Revision: 8 }];
  await viewer(page, data);
  await page.getByRole('button', { name: 'Actors', exact: true }).click();
  const queue = page.getByRole('row').filter({ has: page.getByRole('cell', { name: 'queue', exact: true }) });
  await expect(queue).toHaveCount(1);
  await expect(queue).toContainText('0 queued · DLQ 3 retained');
  await expect(page.getByRole('button', { name: `dlq:${name}`, exact: true })).toHaveCount(0);
  await expect.poll(() => page.evaluate(() => window.__queueCounters.slice(-2).map(item => item.text))).toEqual(['Async · 0 queued', 'DLQ · 3 retained']);
  const counters = await page.evaluate(() => window.__queueCounters.slice(-2));
  expect(counters[0].x).toBe(counters[1].x);
  expect((counters[1].y - counters[0].y) * counters[0].scale).toBeCloseTo(18);
  await queue.getByRole('button', { name, exact: true }).click();
  await expect(page.getByRole('link', { name: 'Open dead letters', exact: true })).toHaveAttribute('href', `#/dead-letters/${name}`);
  await page.keyboard.press('Escape');
  data.Queues[0].Length = 7; data.DeadLetters[0].Count = 0;
  await state(page, data);
  await expect(queue).toContainText('7 queued · DLQ 0 retained');
  data.DeadLetters = []; data.DeadLettersAccessible = false;
  await state(page, data);
  await expect(queue).toContainText('7 queued');
  await expect(queue).not.toContainText('DLQ');
});

test('a live WebSocket Stream delivery still moves to its connection when metadata arrives after a Fast trip', async ({ page }) => {
  const data = frame();
  data.Functions = [{ ...data.Functions[0], Name: 'ws-render', PodType: 'WebSocket',
    Pods: [{ Name: 'ws-connection', Identity: 'connection', Ready: true, Status: 'Running' }] }];
  await viewer(page, data);
  await page.getByRole('button', { name: 'Filters', exact: true }).click();
  await page.getByRole('combobox', { name: /^Animation speed/ }).selectOption('Fast');
  await page.getByRole('button', { name: 'Filters', exact: true }).click();
  const delivery = { Id: 'delivery', Type: 'stream_delivery', Source: 'stream:fresh', Target: 'ws-render',
    SourcePod: null, TargetPod: 'connection', QueueName: null, NodeId: 'slimfaas-0', TimestampMs: Date.now(),
    StreamName: 'fresh', StreamFunction: 'ws-render', CorrelationId: 'attempt', ElementId: 'attempt' };
  const ack = { ...delivery, Id: 'ack', Type: 'stream_ack', Source: 'ws-render', Target: 'stream:fresh',
    SourcePod: 'connection', TargetPod: null };
  await page.evaluate(() => { window.__receiptAt = performance.now(); });
  send(page, 'activity_batch', [delivery, ack]);
  await expect(page.getByRole('button', { name: 'Event journal (2)', exact: true })).toBeVisible();
  await expect.poll(() => page.evaluate(() => performance.now() - window.__receiptAt > 600)).toBe(true);
  expect(await page.evaluate(() => window.__traffic.frames.some(frame => frame.markers.some(marker => marker.shape === 'square')))).toBe(false);
  data.Streams = [{ Name: 'fresh', Visibility: 'Public', RetainedMessageCount: 1, VisibleFunctionCount: 1,
    OldestAppendedAt: null, NewestAppendedAt: null, MaxAgeSeconds: 86400, MaxLength: 100000,
    EarliestMessageId: null, LatestMessageId: null, Generation: 'generation', CapturedAt: '', Revision: 1 }];
  await state(page, data);
  const topology = buildTopology(data.Functions, [], [], data.SlimFaasNodes, [], [], [], data.Streams);
  const stream = topology.byId.get('stream:fresh');
  const from = { x: stream.x + stream.width / 2, y: stream.y + stream.height / 2 };
  const to = topology.byId.get('pod:ws-render/ws-connection');
  await expect.poll(() => page.evaluate(() => window.__traffic.frames.some(frame => frame.markers.some(marker => marker.outlined)))).toBe(true);
  await expect(page.locator('.traffic-canvas__activity')).toContainText('0 events / 0 markers');
  const { frames, links } = await page.evaluate(() => window.__traffic);
  for (const [start, end, predicate] of [
    [from, to, marker => marker.shape === 'square'],
    [to, from, marker => marker.shape === 'circle' && marker.outlined],
  ]) {
    const link = links.find(path => path[0].x === start.x && path[0].y === start.y &&
      path.at(-1).x === end.x && path.at(-1).y === end.y);
    expect(link.some(point => point.cx !== undefined)).toBe(true); // The direct line would cross Files.
    const samples = frames.flatMap(frame => frame.markers.filter(predicate));
    expect(samples.length).toBeGreaterThan(5);
    const length = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
    expect(length(samples[0], start)).toBeLessThan(length(start, end) / 4);
    expect(length(samples.at(-1), end)).toBeLessThan(length(start, end) / 4);
    // Check actual marker centers against the browser's own curved stroke.
    const onRoute = await page.evaluate(({ link, samples }) => {
      const ctx = document.createElement('canvas').getContext('2d');
      ctx.moveTo(link[0].x, link[0].y);
      for (const { cx, cy, x, y } of link.slice(1)) {
        if (cx === undefined) ctx.lineTo(x, y);
        else ctx.quadraticCurveTo(cx, cy, x, y);
      }
      return samples.every(p => ctx.isPointInStroke(p.x, p.y));
    }, { link, samples });
    expect(onRoute).toBe(true);
  }
});


test('Data sources precede inventory and revoking metadata discards active, queued and buffered Data traffic', async ({ page }) => {
  const data = frame();
  data.Functions = [];
  data.DataSummary = { Sets: 1, Files: 0, SetBytes: 4, FileBytes: 0, UnknownFileSizes: 0 };
  await viewer(page, data);
  await page.getByRole('button', { name: 'Filters', exact: true }).click();
  await page.getByRole('combobox', { name: /^Animation speed/ }).selectOption('Slow');
  await page.getByRole('button', { name: 'Filters', exact: true }).click();
  await page.getByRole('button', { name: 'Actors', exact: true }).click();
  const ingress = { Id: 'peer-source', Type: 'data_request', Source: 'new-source', SourcePod: 'replica-before-snapshot',
    Target: 'slimfaas', TargetPod: null, QueueName: null, NodeId: data.SlimFaasNodes[0].Name, TimestampMs: Date.now(), DataKind: 'sets', DataOperation: 'write' };
  const access = { ...ingress, Id: 'peer-store', Type: 'data_access', CorrelationId: ingress.Id, DataStatusCode: 200 };
  send(page, 'activity_batch', [ingress, access]);
  const sourceRow = page.getByRole('row').filter({ has: page.getByRole('button', { name: 'new-source', exact: true }) });
  await expect(sourceRow).toContainText('Observed traffic · inventory unknown');
  await expect.poll(() => page.evaluate(() => window.__traffic.frames.some(frame => frame.markers.some(marker => marker.shape === 'data')))).toBe(true);
  const topology = buildTopology([], [], [], data.SlimFaasNodes, observedFunctions([], [ingress]));
  const source = topology.byId.get('observed:new-source/replica-before-snapshot');
  const first = await page.evaluate(() => window.__traffic.frames.flatMap(frame => frame.markers).find(marker => marker.shape === 'data'));
  expect(Math.hypot(first.x - source.x, first.y - source.y)).toBeLessThan(30);

  // Publish a receipt and revocation in one SSE delivery, before the client's flush timer.
  data.DataSummary = null;
  send(page, 'activity_batch', [{ ...ingress, Id: 'buffered-before-revoke' }]);
  await state(page, data);
  const sets = page.getByRole('row').filter({ has: page.getByRole('button', { name: 'Set', exact: true }) });
  await expect(sets).toContainText('Metadata unavailable');
  await expect(page.getByRole('button', { name: 'Event journal (0)', exact: true })).toBeVisible();
  await page.evaluate(() => { window.__dataRevokedAt = performance.now(); });
  send(page, 'activity_batch', [{ ...ingress, Id: 'late-private' }]);
  await expect.poll(() => page.evaluate(() => performance.now() - window.__dataRevokedAt > 1700)).toBe(true);
  expect(await page.evaluate(() => window.__traffic.frames.filter(frame => frame.time >= window.__dataRevokedAt)
    .some(frame => frame.markers.some(marker => marker.shape === 'data')))).toBe(false);

  data.DataSummary = { Sets: 1, Files: 0, SetBytes: 4, FileBytes: 0, UnknownFileSizes: 0 };
  await state(page, data);
  await expect(sets).toContainText('1 items · 4 B');
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
  await expect(page.getByRole('button', { name: 'Event journal (0)', exact: true })).toBeVisible();
  expect(await page.evaluate(() => window.__traffic.frames.at(-1).markers.some(marker => marker.shape === 'data'))).toBe(false);
  send(page, 'activity_batch', [{ ...ingress, Id: 'fresh-authorized' }]);
  await expect(page.getByRole('button', { name: 'Event journal (1)', exact: true })).toBeVisible();
  await expect.poll(() => page.evaluate(() => window.__traffic.frames.at(-1).markers.some(marker => marker.shape === 'data'))).toBe(true);
});

test('home and Overview keep all three speech deployments and their own replicas distinct', async ({ page }, info) => {
  const data = frame();
  data.Functions = makeSpeechFunctions();
  await viewer(page, data);
  const surface = page.locator('canvas');
  const viewport = await surface.boundingBox();
  expect(viewport.width).toBe(1920);
  expect(viewport.height).toBeGreaterThan(900);
  await expect.poll(() => page.evaluate(() => ['speech', 'gemini25flash', 'piper'].every(
    suffix => [...window.__mapLabels].some(label => label.endsWith(suffix))))).toBe(true);
  await page.screenshot({ path: info.outputPath('speech-deployments.png') });
  await page.getByRole('button', { name: 'Actors', exact: true }).click();
  const camera = () => surface.evaluate(canvas => ({ ...canvas.__zoom }));
  const before = await camera();
  async function assertWorkloads() {
    for (const fn of data.Functions) {
      const trigger = page.getByRole('button', { name: fn.Name, exact: true });
      await trigger.click();
      const dialog = page.getByRole('dialog');
      await expect(dialog.getByRole('heading', { level: 2 })).toHaveText(fn.Name);
      await expect(dialog.locator('tbody tr')).toHaveCount(fn.NumberReady);
      await expect(dialog.locator('tbody tr td:first-child')).toHaveText(fn.Pods.map(p => p.Name));
      if (page.url().includes('actor=')) await page.goBack();
      else await page.keyboard.press('Escape');
      await expect(dialog).toHaveCount(0);
      await expect(trigger).toBeFocused();
    }
  }
  await assertWorkloads();
  expect(await camera()).toEqual(before);
  expect(servers.get(page).clients.size).toBe(1);
  await page.getByRole('button', { name: 'Close list' }).click();
  await page.getByRole('button', { name: 'Clear selection', exact: true }).click();
  await page.getByRole('button', { name: 'Views' }).click();
  await page.getByRole('link', { name: 'Overview' }).click();
  await assertWorkloads();
});

test('wake controls share cooldown and show HTTP errors, then follow live state while paused', async ({ page }) => {
  const data = frame();
  const fn = { ...data.Functions[0], Name: 'sleeping', PodType: 'StatefulSet', NumberReady: 0, NumberRequested: 0, Pods: [] };
  data.Functions = [fn];
  const calls = [];
  await page.route(/\/wake-functions?$|\/wake-function\/sleeping$/, route => {
    calls.push([route.request().method(), new URL(route.request().url()).pathname]);
    return route.fulfill({ status: route.request().url().endsWith('/wake-functions') ? 204 : 503 });
  });
  await viewer(page, data);
  const action = page.getByRole('button', { name: 'Wake up sleeping' });
  await action.dblclick();
  await expect(page.getByRole('alert')).toContainText('HTTP 503');
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await page.getByRole('button', { name: 'Wake all functions' }).dblclick();
  expect(calls).toEqual([['POST', '/wake-function/sleeping'], ['POST', '/wake-functions']]);
  await page.getByRole('button', { name: 'Pause', exact: true }).click();
  await page.getByRole('button', { name: 'Actors', exact: true }).click();
  await page.getByRole('button', { name: 'sleeping', exact: true }).click();
  await expect(page.getByRole('dialog').getByRole('button', { name: 'Waking…' })).toBeDisabled();
  fn.NumberRequested = 1;
  await state(page, data);
  await expect(page.getByRole('dialog').getByRole('button', { name: /wak/i })).toHaveCount(0);
  await page.keyboard.press('Escape');
  await expect(action).toHaveCount(0);
});

test('the map shows pod requests at detail zoom, local job schedules and a filter-independent total', async ({ page }, info) => {
  const f = makeObservationFixture();
  const state = { Functions: f.functions, Jobs: f.jobs, Queues: f.queues, SlimFaasNodes: f.slimFaasNodes,
    Requests: f.requests, FrontEnabled: true };
  await viewer(page, state);
  const total = page.getByText('Requests · 2.8 CPU · 1.4 GiB RAM', { exact: true });
  await expect(total).toBeVisible();
  await expect(page.getByRole('link', { name: 'SlimFaas on GitHub' })).toHaveAttribute('href', 'https://github.com/SlimPlanet/SlimFaas');
  await page.getByRole('button', { name: 'Actors', exact: true }).click();
  await page.getByRole('button', { name: 'daily-report', exact: true }).first().click();
  const dialog = page.getByRole('dialog');
  const scheduled = await page.evaluate(seconds => new Intl.DateTimeFormat(undefined, { year: 'numeric', month: 'short', day: 'numeric',
    hour: 'numeric', minute: '2-digit', second: '2-digit', timeZoneName: 'short' }).format(seconds * 1000),
    f.jobs[0].Schedules[1].NextExecutionTimestamp);
  await expect(dialog.getByText('Next run · ' + scheduled)).toBeVisible();
  await dialog.getByRole('button', { name: 'Close details' }).click();
  await page.getByRole('row').filter({ has: page.getByRole('cell', { name: 'function', exact: true }) })
    .getByRole('button', { name: 'fibonacci1', exact: true }).click();
  await expect(dialog.getByText('Requests · 1 CPU · 512 MiB RAM')).toBeVisible();
  await dialog.getByRole('checkbox', { name: 'Isolate selection' }).check();
  await dialog.getByRole('button', { name: 'Close details' }).click();
  await page.getByRole('button', { name: 'Close list' }).click();
  await page.getByRole('button', { name: 'Show replicas' }).click();
  for (let i = 0; i < 2; i++) await page.getByRole('button', { name: 'Zoom in' }).click();
  await expect.poll(() => page.evaluate(() => [...window.__mapLabels])).toEqual(expect.arrayContaining([
    'Requests · 1 CPU · 512 MiB RAM', '250m CPU', '128 MiB RAM',
  ]));
  await expect(total).toBeVisible();
  await page.screenshot({ path: info.outputPath('replica-requests.png') });
  await page.setViewportSize({ width: 320, height: 700 });
  await expect(total).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(320);
});

test('pyramids keep names at overview zoom and expose full names by pointer and keyboard', async ({ page }, info) => {
  const fixture = makePyramidFixture();
  const longName = 'worker-15-very-long-deployment-name-suffix';
  fixture.functions[14].Name = fixture.queues[14].Name = longName;
  const data = { ...frame(), Functions: fixture.functions, Jobs: fixture.jobs, Queues: fixture.queues };
  await page.addInitScript(() => {
    const proto = CanvasRenderingContext2D.prototype;
    const { fillRect, fillText } = proto;
    proto.fillRect = function(...args) {
      if (this.canvas.classList.contains('traffic-canvas__surface')) window.__labels = [];
      return fillRect.apply(this, args);
    };
    proto.fillText = function(text, ...args) {
      if (this.canvas.classList.contains('traffic-canvas__surface')) {
        const size = parseFloat(this.font.match(/([\d.]+)px/)[1]) * this.getTransform().a / devicePixelRatio;
        window.__labels.push({ text, size });
      }
      return fillText.call(this, text, ...args);
    };
  });
  await viewer(page, data);
  const surface = page.locator('canvas');
  await surface.focus();
  const size = () => page.evaluate(() => window.__labels?.find(label => label.text === 'worker-01')?.size ?? 0);
  await expect.poll(size).toBeGreaterThan(0);
  const initial = await size();
  await page.keyboard.press('-');
  await page.keyboard.press('-');
  await page.keyboard.press('-');
  await expect.poll(async () => (await size()) || Infinity).toBeLessThan(initial);
  expect(await size()).toBeGreaterThan(0);
  const names = await page.evaluate(() => window.__labels.map(label => label.text));
  for (const job of fixture.jobs) expect(names).toContain(job.Name);
  for (const fn of fixture.functions.slice(0, -1)) expect(names).toContain(fn.Name);
  expect(names).toContain('wor…suffix');
  const model = buildTopology(data.Functions, data.Jobs, [...data.Queues, ...jobQueues(data.Jobs)], data.SlimFaasNodes);
  const group = model.byId.get('function:' + longName);
  const target = () => surface.evaluate(({ __zoom: { x, y, k } }, g) =>
    ({ x: x + k * (g.x + g.width / 2), y: y + k * (g.y + g.height / 2) }), group);
  await surface.hover({ position: await target() });
  await expect(page.locator('.traffic-canvas__hover')).toContainText(longName);
  await surface.click({ position: await target() });
  await expect(page.getByRole('dialog').getByRole('heading', { level: 2 })).toHaveText(longName);
  await page.keyboard.press('Escape');
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await expect(surface).toBeFocused();
  await page.keyboard.press('Home');
  await expect.poll(size).toBeCloseTo(initial);
  await page.getByRole('button', { name: 'Clear selection' }).click();
  await page.setViewportSize({ width: 390, height: 844 });
  await page.getByRole('button', { name: 'Fit map' }).click();
  await expect.poll(async () => (await size()) || Infinity).toBeLessThan(initial / 2);
  expect(await size()).toBeGreaterThan(0);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  await page.screenshot({ path: info.outputPath('pyramids-mobile.png') });
});

test('live scaling explains the target separately from readiness on the canvas and by keyboard', async ({ page }) => {
  const data = frame();
  const fn = data.Functions[0];
  fn.NumberRequested = 3;
  fn.Scaling = { Action: 'ScaleUp', Current: 1, Target: 3, Reason: 'HttpDemand', HttpDemand: 18, PerPod: 8 };
  await viewer(page, data);
  const button = name => page.getByRole('button', { name, exact: true });
  await button('Actors').click();
  const actor = button(fn.Name);
  await expect(page.getByRole('row').filter({ has: actor })).toContainText('↑ Scale up · 1 → 3 · 18 requests · 8 per pod');
  await actor.press('Enter');
  const details = page.getByRole('dialog').getByRole('region', { name: 'Details', exact: true });
  await expect(details).toContainText('↑ Scale up · 1 → 3 · 18 requests · 8 per pod');
  await page.keyboard.press('Escape');
  await button('Close list').click();
  await page.setViewportSize({ width: 432, height: 840 });
  await page.evaluate(() => window.__mapLabels.clear());
  await button('Show replicas').click();
  const labels = () => page.evaluate(() => [...window.__mapLabels]);
  await expect.poll(labels).toEqual(expect.arrayContaining(['↑ Scale up · 1 → 3', '18 requests · 8 per pod', '1 / 3 ready']));
  fn.NumberReady = 3;
  fn.Pods = makeFixtures(3, 0).functions[0].Pods;
  fn.Scaling = { Action: 'Hold', Current: 3, Target: 3, Reason: 'Stabilization', WindowSeconds: 5, HttpDemand: 0 };
  await state(page, data);
  await expect.poll(labels).toEqual(expect.arrayContaining(['Hold · 3 pods', '5 s stabilization window', '3 / 3 ready']));
  fn.NumberRequested = 2;
  fn.Scaling = { ...fn.Scaling, Action: 'ScaleDown', Target: 2 };
  await state(page, data);
  await expect.poll(labels).toEqual(expect.arrayContaining(['↓ Scale down · 3 → 2', '0 requests · 5 s stabilization window', '3 / 2 ready']));
  delete fn.Scaling;
  fn.NumberReady = 2;
  fn.Pods.pop();
  await state(page, data);
  await button(fn.Name + ' · Open details').click();
  await expect(details).toContainText('2 / 2 ready');
  await expect(details).not.toContainText('Scale down');
});

test('HTTP admission follows a pause, redistribution and recovery independently of node batching', async ({ page }, info) => {
  const data = frame();
  const fn = makeFixtures(3, 0).functions[0];
  data.Functions = [fn];
  data.LiveActivitySamplingRatio = 0.1;
  fn.Name = 'inference';
  fn.NumberParallelRequest = 24;
  fn.Admission = { Mode: 'Strict', Waiting: 0, Remaining: 18, Dispatches: 60, WindowSeconds: 30 };
  const requests = { CpuMillis: 250, MemoryBytes: 134217728, KnownPods: 1, UnknownPods: 0 };
  fn.Pods.forEach((pod, i) => Object.assign(pod, { Name: 'inference-' + 'abc'[i], Lifecycle: 'Ready', Requests: requests,
    Admission: { State: 'Available', InFlight: 2, Limit: 8, Configured: 10, Reported: 8, Usable: 6, Dispatches: 20,
      Scrape: { Mode: 'Active', Reason: 'Executing', IntervalMs: 1000, AgeMs: 125 } } }));
  const [a, b, c] = fn.Pods.map(p => p.Admission);
  Object.assign(data.SlimFaasNodes[0], { IsLocal: true, Requests: requests, Batching: {
    Mode: 'PartitionedByKey', PartitionCount: 4, RequestsPerSecond: 412.6, FastPathEnabled: true, FastPathActive: false,
    DelayMs: 100, CoalesceMs: 3, QueueItems: 7, QueueBytes: 14336 } });
  data.SlimFaasNodes[1].IsLocal = false;
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  await viewer(page, data);
  const dialog = page.getByRole('dialog');
  const button = name => page.getByRole('button', { name, exact: true });
  const capture = async (name, bottom) => {
    const box = await dialog.boundingBox(), last = await bottom.boundingBox();
    await page.screenshot({ path: info.outputPath(name + '.png'), clip: { ...box, height: last.y + last.height + 16 } });
  };
  await button('Actors').click();
  await button('inference').click();
  const table = dialog.locator('.replica-table');
  const counts = table.locator('.dispatch-count strong');
  await expect(counts).toHaveText(['20', '20', '20']);
  await expect(table.locator('.dispatch-count span')).toHaveText(['33.3%', '33.3%', '33.3%']);
  await capture('balanced', table);
  Object.assign(b, { State: 'Paused', InFlight: 1, Usable: 0, Dispatches: 0, Rule: { Index: 1, Value: 5, StopAt: 5, ResumeAt: 1 } });
  for (const pod of [a, b, c]) pod.Scrape = { Mode: 'Pressure', Reason: 'Waiting', IntervalMs: 250, AgeMs: 85 };
  a.Dispatches = c.Dispatches = 30;
  Object.assign(fn.Admission, { Waiting: 1, Remaining: 12 });
  await state(page, data);
  await expect(counts).toHaveText(['30', '0', '30']);
  await expect(table.locator('.dispatch-count span')).toHaveText(['50%', '0%', '50%']);
  await expect(table.getByRole('row').filter({ hasText: 'inference-b' })).toContainText('Paused');
  await capture('redistributed', table);
  await dialog.getByRole('link', { name: 'inference-b' }).press('Enter');
  const admission = dialog.getByRole('region', { name: 'HTTP admission' });
  await expect(admission).toContainText('StopAt ≥ 5 · ResumeAt ≤ 1');
  await expect(admission).toContainText('Waiting requests speed up scraping for every ready pod');
  await expect(admission).toContainText('12 shared slots left');
  await capture('paused', admission);
  await page.setViewportSize({ width: 390, height: 844 });
  expect(await admission.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
  await page.setViewportSize({ width: 1920, height: 1080 });
  await page.keyboard.press('Escape');
  await expect(dialog).toHaveCount(0);
  await button('inference').click();
  Object.assign(b, { State: 'Available', Rule: null, InFlight: 2, Usable: 6 });
  for (const pod of [a, b, c]) {
    pod.Dispatches = 24;
    pod.Scrape = { Mode: 'Active', Reason: 'Executing', IntervalMs: 1000, AgeMs: 110 };
  }
  Object.assign(fn.Admission, { Dispatches: 72, Waiting: 0, Remaining: 18 });
  await state(page, data);
  await expect(counts).toHaveText(['24', '24', '24']);
  await expect(table.getByText('Available')).toHaveCount(3);
  await capture('recovered', table);
  Object.assign(a, { State: 'NearCapacity', InFlight: 7, Usable: 1 });
  Object.assign(b, { State: 'Full', InFlight: 8, Usable: 0 });
  Object.assign(c, { State: 'Stale', Reported: null, Limit: null, Usable: 0, Scrape: { ...c.Scrape, AgeMs: 3000 } });
  fn.Admission.Remaining = 1;
  await state(page, data);
  await expect(table.locator('.capacity strong')).toHaveText(['Near capacity', 'Full', 'Stale sample']);
  await page.keyboard.press('Escape');
  await button('Close list').click();
  await button('Show replicas').click();
  for (let i = 0; i < 2; i++) await button('Zoom in').click();
  await expect.poll(() => page.evaluate(() => [...window.__mapLabels])).toEqual(expect.arrayContaining([
    'Near capacity', '7/8', 'Full', '8/8', 'Stale sample', '2/?',
  ]));
  const group = buildTopology([fn], [], [], data.SlimFaasNodes).byId.get('function:inference');
  const clip = await page.locator('canvas').evaluate((canvas, { x, y, width, height }) => {
    const view = canvas.getBoundingClientRect(), { k, x: left, y: top } = canvas.__zoom;
    return { x: view.left + left + x * k - 8, y: view.top + top + y * k - 8, width: width * k + 16, height: height * k + 16 };
  }, group);
  await page.screenshot({ path: info.outputPath('capacity-map.png'), clip });
  await button('Actors').click();
  await button('slimfaas-0').click();
  const batching = dialog.getByRole('region', { name: 'SlimData batching' });
  await expect(batching).toContainText('412.6');
  await expect(batching).toContainText('7 · 14.0 KiB');
  await expect(admission).toHaveCount(0);
  await capture('batching', batching);
  await page.keyboard.press('Escape');
  await button('slimfaas-1').click();
  await expect(batching).toContainText('Only the node serving this dashboard');
  await expect(batching).not.toContainText('412.6');
  await page.keyboard.press('Escape');
  await button('Close list').click();
  await page.getByRole('button', { name: 'Views' }).click();
  await page.getByRole('link', { name: 'Overview' }).click();
  await expect(page.getByRole('row').filter({ hasText: 'inference' })).toContainText('1 shared slot left');
  await button('inference').click();
  await expect(table.locator('.capacity strong')).toHaveText(['Near capacity', 'Full', 'Stale sample']);
  Object.assign(a, { State: 'NotReady', Usable: 0 });
  Object.assign(b, { State: 'Draining' });
  Object.assign(c, { State: 'Missing', Scrape: null });
  fn.Admission.Remaining = 0;
  await state(page, data);
  await expect(table.locator('.capacity strong')).toHaveText(['Not ready', 'Draining', 'No sample']);
  await dialog.getByRole('searchbox').fill('draining');
  await expect(counts).toHaveText(['24']);
  await expect(table.locator('.dispatch-count span')).toHaveText(['33.3%']);
  expect(errors).toEqual([]);
});

for (const width of [360, 390, 1280]) {
  test(`live scaling keeps surviving circles and readable 100-slot counters at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 844 });
    // Record actual screen coordinates (including the toolbar and camera) per paint.
    await page.addInitScript(() => {
      const proto = CanvasRenderingContext2D.prototype;
      const { fillRect, arc, fillText } = proto;
      let circle, counter;
      const point = (ctx, x, y) => {
        const pos = ctx.getTransform().transformPoint({ x, y });
        const rect = ctx.canvas.getBoundingClientRect();
        return [rect.left + pos.x / devicePixelRatio, rect.top + pos.y / devicePixelRatio];
      };
      proto.fillRect = function(...args) {
        if (this.canvas.classList.contains('traffic-canvas__surface')) window.__paintedPods = {};
        return fillRect.apply(this, args);
      };
      proto.arc = function(x, y, radius, ...args) {
        if (radius === 7) { circle = point(this, x, y); counter = undefined; }
        return arc.call(this, x, y, radius, ...args);
      };
      proto.fillText = function(text, x, y, maxWidth) {
        if (this.canvas.classList.contains('traffic-canvas__surface')) {
          if (/^\d+\/\d+$/.test(text)) counter = { text, fits: this.measureText(text).width <= maxWidth };
          if (/^worker-/.test(text)) window.__paintedPods[text] = { circle, counter, name: point(this, x, y) };
        }
        return fillText.apply(this, arguments);
      };
    });
    const data = frame();
    const fn = data.Functions[0];
    const sample = makeFixtures(10, 0).functions[0].Pods;
    fn.Name = 'worker';
    const load = (letters, count, limit = 100) => {
      fn.NumberReady = fn.NumberRequested = letters.length;
      fn.Admission = { Mode: 'Strict', Waiting: 0, Remaining: (limit - count) * letters.length,
        Dispatches: count * letters.length, WindowSeconds: 30 };
      fn.Pods = [...letters].map((letter, i) => ({ ...sample[i], Name: 'worker-' + letter,
        Admission: { State: count === limit ? 'Full' : count >= 0.8 * limit ? 'NearCapacity' : 'Available',
          InFlight: count, Limit: limit, Configured: limit, Usable: limit - count, Dispatches: count } }));
    };
    load('b', 0);
    await viewer(page, data);
    const button = name => page.getByRole('button', { name, exact: true });
    await button('Actors').click();
    await button('worker').click();
    await page.keyboard.press('Escape');
    await button('Close list').click();
    await button('Show replicas').click();
    const read = () => page.evaluate(() => window.__paintedPods);
    const check = async (letters, count, limit = 100) => {
      load(letters, count, limit);
      await state(page, data);
      await expect.poll(async () => Object.entries(await read()).map(([key, { counter }]) =>
        [key, counter?.text, counter?.fits]).sort()).toEqual([...letters].sort().map(l => ['worker-' + l, count + '/' + limit, true]));
      return read();
    };
    const position = pod => [pod.circle, pod.name];
    const first = await check('b', 0);
    const three = await check('dbc', 79);
    expect(position(three['worker-b'])).toEqual(position(first['worker-b']));
    for (const [letters, count] of [['bd', 80], ['adb', 99], ['dbafe', 100]]) {
      const pods = await check(letters, count);
      for (const name of ['worker-b', 'worker-d']) expect(position(pods[name])).toEqual(position(three[name]));
      if (letters === 'adb') expect(pods['worker-a'].circle).toEqual(three['worker-c'].circle);
    }
    const last = await check('d', 8, 8);
    expect(position(last['worker-d'])).toEqual(position(three['worker-d']));
    await page.mouse.click(...three['worker-d'].circle);
    await expect(page.getByRole('dialog').getByRole('heading', { level: 2 })).toHaveText('worker-d');
  });
}

test('live scaling keeps overflow replicas reachable without refitting on each snapshot', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  const data = frame();
  const fn = data.Functions[0];
  const pods = makeFixtures(12, 0).functions[0].Pods.map((pod, i) => ({ ...pod, Name: 'part-' + String(i).padStart(2, '0'),
    Admission: { State: 'Full', InFlight: 100, Limit: 100, Configured: 100, Usable: 0, Dispatches: 100 } }));
  fn.Admission = { Mode: 'Strict', Waiting: 0, Remaining: 0, Dispatches: 100, WindowSeconds: 30 };
  fn.Pods = pods.slice(0, 1);
  await viewer(page, data);
  // Reproduce the space left when the mobile toolbars wrap, regardless of
  // the browser's system fonts. The overflow block fits at about 1.21×.
  await page.addStyleTag({ content: '.traffic-canvas { max-height: 572px }' });
  const button = name => page.getByRole('button', { name, exact: true });
  await button('Actors').click();
  await button(fn.Name).click();
  await page.keyboard.press('Escape');
  await button('Close list').click();
  await button('Show replicas').click();
  const camera = () => page.locator('canvas').evaluate(canvas => ({ ...canvas.__zoom }));
  const before = await camera();
  fn.Pods = pods;
  fn.NumberReady = fn.NumberRequested = 12;
  fn.Admission.Dispatches = 1200;
  await state(page, data);
  await expect(button('Cycle replicas')).toBeVisible();
  expect(await camera()).toEqual(before);
  await page.evaluate(() => window.__mapLabels.clear());
  await button('Cycle replicas').click();
  const labels = () => page.evaluate(() => [...window.__mapLabels]);
  await expect.poll(labels).toEqual(expect.arrayContaining(['MORE REPLICAS', 'part-08', 'part-09', 'part-10', 'part-11', '100/100']));
  const block = await camera();
  fn.Pods = pods.slice(-1);
  fn.NumberReady = fn.NumberRequested = 1;
  fn.Admission.Dispatches = 100;
  await page.evaluate(() => window.__mapLabels.clear());
  await state(page, data);
  await expect.poll(labels).toContain('1 / 1 ready');
  expect(await camera()).toEqual(block);
  await button('Fit map').click();
  await page.evaluate(() => window.__mapLabels.clear());
  await button('Cycle replicas').click();
  await expect.poll(labels).toContain('part-11');
  await button('Actors').click();
  await expect(button(fn.Name)).toHaveCount(1);
  await expect(button('part-00')).toHaveCount(0);
  await button('part-11').click();
  await expect(page.getByRole('dialog').getByRole('heading', { level: 2 })).toHaveText('part-11');
});

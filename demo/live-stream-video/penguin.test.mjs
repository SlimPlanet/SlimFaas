import test from 'node:test';
import assert from 'node:assert/strict';
import { cues, stateAt, drawFrame } from '../../src/SlimFaasSite/public/films/penguin.mjs';

test('the first synchronous call waits at the proxy while A and B wake', () => {
    assert.equal(stateAt(5).running, 0);
    assert.match(drawFrame(5), /HTTP PROXY/);
    assert.equal(stateAt(8).waiting, 1);
    assert.equal(stateAt(8).replies, 0);
    assert.equal(stateAt(11).running, 2);
    assert.deepEqual(stateAt(11).pods.map(p => p.used), [1, 0, 0, 0]);
});

test('one busy pod gets four scrapes per second while its neighbor gets one', () => {
    const { pods: [a, b], passes } = stateAt(22.8);
    assert.deepEqual([a.used, a.slots, a.interval], [1, 1, 250]);
    assert.deepEqual([b.used, b.slots, b.interval], [1, 2, 1000]);
    assert.equal(passes, 0);
    assert.match(drawFrame(22.8), /4×.*1×/s);
});

test('the new slot on A is used before adding a pod', () => {
    const { pods: [a, b] } = stateAt(25.1);
    assert.deepEqual([a.used, a.slots, a.interval], [1, 2, 1000]);
    assert.equal(b.used, 1);
    assert.deepEqual(stateAt(27).pods.map(p => p.used), [2, 1, 0, 0]);
    assert.equal(stateAt(29).free, 0);
    assert.equal(stateAt(29).running, 2);
});

test('sustained unmet demand adds just C and both waiting calls use it', () => {
    for (const [t, checks] of [[31.8, 0], [32, 1], [34, 2]]) {
        const { running, free, waiting, passes } = stateAt(t);
        assert.deepEqual([running, free, waiting, passes], [2, 0, 2, checks]);
    }
    const { waiting, running, pods } = stateAt(35.8);
    assert.deepEqual([running, waiting], [3, 0]);
    assert.deepEqual(pods.map(p => p.used), [2, 2, 2, 0]);
});

test('all six replies reach the caller before idle scale-down', () => {
    const { replies, running, pods } = stateAt(39);
    assert.deepEqual([replies, running], [6, 3]);
    assert.deepEqual(pods.map(p => p.interval), [5000, 5000, 5000, 0]);
    assert.equal(stateAt(41).running, 0);
    assert.ok(stateAt(41).pods.every(p => p.interval === 0));
});

test('all 45 seconds are captioned and seeking reproduces the same frame', () => {
    let end = 0;
    for (const [from, to, title, caption] of cues) {
        assert.equal(from, end);
        assert.ok(to > from && title && caption);
        end = to;
    }
    assert.equal(end, 45);
    const middle = drawFrame(20);
    drawFrame(45);
    drawFrame(0);
    assert.equal(drawFrame(20), middle);
    for (let frame = 0; frame < end * 24; ++frame) {
        const t = frame / 24;
        const { pods, replies, passes, free } = stateAt(t);
        assert.ok(pods.every(p => p.used >= 0 && p.used <= p.slots));
        assert.ok(!pods[3].on);
        if (passes) assert.equal(free, 0);
        if (pods[2].on && replies < 6) assert.ok(pods[0].on && pods[1].on);
        assert.doesNotMatch(drawFrame(t), /NaN|Infinity|undefined/);
    }
});

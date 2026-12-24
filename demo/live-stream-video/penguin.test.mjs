import test from 'node:test';
import assert from 'node:assert/strict';
import { cues, stateAt, drawFrame } from '../../src/SlimFaasSite/public/films/penguin.mjs';

const active = t => stateAt(t).filter(p => p.on).length;

test('a cold HTTP call wakes A, then pressure brings up B, C and D', () => {
    assert.deepEqual([0, 5, 8, 12, 16, 36, 41, 45].map(active), [0, 0, 1, 1, 4, 4, 0, 0]);
    const [a, ...other] = stateAt(23.125);
    assert.equal(a.blocks, 90);
    assert.equal(a.paused, true);
    assert.deepEqual(other.map(p => p.blocks), [12, 18, 10]);
    assert.ok(other.every(p => p.on && !p.paused));
});

test('three short calls return before A replies, recovers and serves call five', () => {
    assert.match(drawFrame(27), /Replies  3\/5/);
    assert.ok(stateAt(27)[0].paused);
    assert.match(drawFrame(29), /Replies  4\/5/);
    assert.equal(stateAt(29)[0].paused, false);
    assert.deepEqual(stateAt(32.5).map(p => p.blocks), [15, 0, 0, 0]);
    assert.match(drawFrame(35), /Replies  5\/5/);
    assert.ok(stateAt(41).every(p => !p.blocks && !p.on));
});

test('the 45-second story can be played silently and sought in either direction', () => {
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
        const pods = stateAt(frame / 24);
        assert.ok(pods.every(pod => pod.on || pod.blocks === 0));
        assert.ok(!pods[0].paused || pods[0].blocks === 90);
    }
});

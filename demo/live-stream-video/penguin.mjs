// Rasterize the same clock-driven SVG that plays on slimfaas.dev.
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdir, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { pipeline } from 'node:stream/promises';
import { fileURLToPath } from 'node:url';
import { cues, drawFrame } from '../../src/SlimFaasSite/public/films/penguin.mjs';

// Keep Sharp in the offline tools directory, outside the site's dependency graph.
const tools = createRequire(new URL('../../artifacts/live-stream-video/tools/package.json', import.meta.url));
const sharp = tools('sharp');
const output = new URL('../../artifacts/live-stream-video/shorts/', import.meta.url);
const fps = 24;
const seconds = 45;
const soundtrack = process.argv[2] ?? fileURLToPath(
  new URL('../../src/SlimFaasSite/public/films/penguin.mp3', import.meta.url)
);

function webVtt(cues) {
  const time = t => new Date(Math.round(t * 1000)).toISOString().slice(11, 23);
  const escape = s => s.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
  if (cues[0][0] !== 0 || cues.at(-1)[1] !== seconds) throw new Error('Expected 45 seconds of cues');
  return 'WEBVTT\n\n' + cues.map(([start, end, , caption], i) => {
    if (start >= end || (i && start !== cues[i - 1][1])) throw new Error('Invalid cue ' + i);
    return `${time(start)} --> ${time(end)}\n${escape(caption)}\n`;
  }).join('\n');
}

async function rasterize(frame) {
  const svg = Buffer.from(drawFrame(frame / fps));
  const { data, info } = await sharp(svg).removeAlpha().raw().toBuffer({ resolveWithObject: true });
  if (info.width !== 1080 || info.height !== 1350 || info.channels !== 3) {
    throw new Error('Expected a 1080 × 1350 RGB image at frame ' + frame);
  }
  return data;
}

// Keep at most four frames per batch. FFmpeg reads raw pixels in presentation order.
async function* frames() {
  const count = seconds * fps;
  for (let frame = 0; frame < count; frame += 4) {
    const length = Math.min(4, count - frame);
    yield* await Promise.all(Array.from({ length }, (_, i) => rasterize(frame + i)));
    if (frame % (5 * fps) === 0) console.log(`Rendered ${frame / fps}s / ${seconds}s`);
  }
}

const captions = webVtt(cues);
const audio = [
  '-i', soundtrack, '-map', '0:v:0', '-map', '1:a:0', '-c:a', 'aac', '-b:a', '192k',
  '-af', `apad,afade=t=out:st=${seconds - 0.6}:d=0.6`,
];
await mkdir(output, { recursive: true });
const encoder = spawn(process.env.FFMPEG || 'ffmpeg', [
  '-y', '-hide_banner', '-loglevel', 'error', '-f', 'rawvideo', '-pix_fmt', 'rgb24',
  '-s', '1080x1350', '-framerate', String(fps), '-i', 'pipe:0', ...audio,
  '-t', String(seconds), '-c:v', 'libx264', '-crf', '16', '-pix_fmt', 'yuv420p',
  '-movflags', '+faststart', fileURLToPath(new URL('SlimFaas-penguin-en.mp4', output)),
], { stdio: ['pipe', 'ignore', 'inherit'] });
const [[code]] = await Promise.all([once(encoder, 'close'), pipeline(frames(), encoder.stdin)]);
if (code !== 0) throw new Error('FFmpeg failed with exit code ' + code);
await writeFile(new URL('SlimFaas-penguin-en.vtt', output), captions);
console.log('Saved MP4 and WebVTT to', fileURLToPath(output));

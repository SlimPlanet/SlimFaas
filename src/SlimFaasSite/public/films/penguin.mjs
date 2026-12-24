// A 45-second illustration, shared by the website and the offline encoder.
// Times describe the edit, not an observed cluster. The penguin artwork is
// adapted from marketing/house/penguin.html in SlimPlanet/SlimFaas#553.
export const cues = [
    [0, 4.5, 'Who takes the\nnext request?', 'Each lit window is a Kubernetes pod.\nRight now, they’re all off.'],
    [4.5, 9.5, 'One HTTP request.\nOne light.', 'SlimFaas keeps the HTTP connection\nopen while pod A starts.'],
    [9.5, 14, 'One big prompt.\n90 cache blocks.', 'Pod A reports its KV cache usage\nas a Prometheus metric.'],
    [14, 18.5, 'One pod\nbecomes four.', 'With a target of 25 blocks per pod,\nSlimFaas requests four pods.'],
    [18.5, 23.5, 'Where do the next\nrequests go?', 'At 80 blocks, A stops taking new calls.\nB, C and D handle the next three.'],
    [23.5, 28.5, 'Adaptive scraping', 'SlimFaas checks busy pod A every\n250 ms while B, C and D reply.'],
    [28.5, 34.8, 'A is ready\nagain.', 'At 30 blocks or fewer, A can take\nnew calls. It handles the fifth.'],
    [34.8, 37.9, 'Five calls.\nFive replies.', 'One metric guides both scaling\nand routing.'],
    [37.9, 41, 'Back to zero.', 'Traffic stops. Cache usage drops to zero.\nThe idle timeout passes.'],
    [41, 45, 'One metric.\nTwo decisions.', 'Zero idle pods.\nTry SlimFaas on your own machine.'],
];

const starts = [6.9, 14.45, 15.05, 15.65];
const centers = [247, 442, 638, 833];
// [send, pod, service begins, reply begins, cache blocks]
const calls = [
    [4.25, 0, 8.5, 27.1, 90],
    [17.6, 1, 19.8, 23.15, 12],
    [19.25, 2, 21.45, 24.15, 18],
    [20.9, 3, 23.1, 25.15, 10],
    [29.8, 0, 32, 32.9, 15],
];
const stopAt = 80;
const resumeAt = 30;
const clamp = x => Math.max(0, Math.min(1, x));
const ease = x => (1 - Math.cos(Math.PI * clamp(x))) / 2;
const mix = (a, b, p) => a + (b - a) * p;
const pulse = (t, start, end, fade) => ease((t - start) / fade) * ease((end - t) / fade);
const repeat = (n, fn) => Array.from({length: n}, (_, i) => fn(i)).join('');
const tint = '#98f4de';
const cream = '#fff7dd';
const night = '#101d3c';


export function stateAt(t) {
    return starts.map((start, pod) => {
        const end = 39.9 - pod * .31;
        let blocks = 0, paused = false;
        for (const [, target, begin, reply, cost] of calls) {
            if (target !== pod || t < begin) continue;
            blocks = t < reply ? cost : 0;
            if (blocks >= stopAt) paused = true;
            if (blocks <= resumeAt) paused = false;
        }
        return {on: t >= start && t < end, light: pulse(t, start, end + .25, .25), blocks, paused};
    });
}

function label(x, y, text, size, color = 'white', spacing = 0, weight = 700) {
    return `<text x="${x}" y="${y}" fill="${color}" font-size="${size}" letter-spacing="${spacing}"
        font-weight="${weight}" text-anchor="middle">${text}</text>`;
}

function palette() {
    return `<defs>
    <linearGradient id="sky" x2="0" y2="1">
        <stop stop-color="#08172f"/><stop offset=".30" stop-color="#203a68"/>
        <stop offset=".55" stop-color="#5599b0"/><stop offset=".75" stop-color="#eeb79f"/>
    </linearGradient>
    <linearGradient id="drift" x2=".15" y2="1">
        <stop stop-color="#e4f6ff"/><stop offset=".67" stop-color="#a1c9e6"/><stop offset="1" stop-color="#69a2c9"/>
    </linearGradient>
    <linearGradient id="frost" x2="0" y2="1">
        <stop stop-color="#fbfffc"/><stop offset=".7" stop-color="#cee8f8"/><stop offset="1" stop-color="#8ab6db"/>
    </linearGradient>
    <linearGradient id="timber" x2="0" y2="1">
        <stop stop-color="#542d48"/><stop offset=".16" stop-color="#9d5148"/><stop offset=".67" stop-color="#7e3e42"/><stop offset="1" stop-color="#48263b"/>
    </linearGradient>
    <linearGradient id="glass" x2=".1" y2="1">
        <stop stop-color="#0e1a3b"/><stop offset="1" stop-color="#305985"/>
    </linearGradient>
    <linearGradient id="lamp" x2="0" y2="1">
        <stop stop-color="#fffdd5"/><stop offset=".5" stop-color="#ffdc81"/><stop offset="1" stop-color="#ff933f"/>
    </linearGradient>
    <radialGradient id="aura"><stop stop-color="#ffbd57" stop-opacity=".85"/><stop offset="1" stop-color="#ffb751" stop-opacity="0"/></radialGradient>
    <radialGradient id="halo"><stop stop-color="#a3e6ff" stop-opacity=".55"/><stop offset="1" stop-color="#a3e6ff" stop-opacity="0"/></radialGradient>
    <pattern id="boards" width="370" height="27" patternUnits="userSpaceOnUse">
        <path d="M0 25H370" stroke="#351c36" stroke-width="4" opacity=".42"/>
        <path d="M0 2H370M58 10h100m35 5h40" stroke="#f79766" stroke-width="2" opacity=".23"/>
    </pattern>
    <g id="fir">
        <path d="M0 0v-170" stroke="#182d50" stroke-width="18"/>
        ${repeat(4, i => `<g transform="translate(0 ${-25-i*44}) scale(${1-i*.15})">
            <path d="M0-139Q-34-48-90-12Q-52 3-24-9L0 6 22-9Q59 5 90-12Q35-64 0-139" fill="#163456"/>
            <path d="M0-139Q-32-66-77-28Q-62-17-31-32Q-27-15 0-17Q19-12 30-30Q51-16 73-25Q42-58 0-139" fill="url(#frost)"/>
        </g>`)}
    </g>
    <path id="pane" d="M-71 74V-12a71 71 0 1 1 142 0V74Z"/>
    <path id="spark" d="M0-11Q1-1 9 0Q1 1 0 11Q-1 1-9 0Q-1-1 0-11" fill="#fffde1"/>
    <radialGradient id="chickDown" cx=".34" cy=".27" r=".82"><stop stop-color="#d6e0e5"/><stop offset=".54" stop-color="#afbdcb"/><stop offset="1" stop-color="#76899d"/></radialGradient>
      <radialGradient id="chickHood" cx=".34" cy=".20" r=".94"><stop stop-color="#42536a"/><stop offset=".58" stop-color="#26364c"/><stop offset="1" stop-color="#17263a"/></radialGradient>
      <linearGradient id="chickFace" x2=".2" y2="1"><stop stop-color="#fffdf4"/><stop offset="1" stop-color="#f0e8de"/></linearGradient>
    </defs>`;
}

function background(t) {
    return `<rect width="1080" height="1350" fill="url(#sky)"/>
    ${repeat(68, i => `<circle cx="${(i*137+59)%1080}" cy="${270+(i*211+129)%340}" r="${1+i%3*.55}"
        fill="white" opacity="${.43+.32*Math.sin(i+t)}"/>`)}
    <circle cx="927" cy="320" r="152" fill="url(#halo)"/>
    <circle cx="927" cy="320" r="57" fill="#fff1cc"/>
    <path d="M893 315q1-19 18-21m31 55q11-3 15-15m-61-4q7 13 14 12" opacity=".48" stroke="#ebcc9d" stroke-width="9"/>
    ${repeat(9, i => `<use xlink:href="#spark" transform="translate(${(i*311+94)%1060} ${282+(i*69+34)%216}) scale(${.7+.3*Math.cos(t*2+i)})"/>`)}
    <path d="M0 510L74 426 223 593 432 493 808 617 1005 439 1080 529V865H0" fill="#486895"/>
    <path d="M0 510L74 426 179 543 88 488 104 514 51 480ZM915 520L1005 439 1080 529 1017 492 1018 516 984 484Z" fill="#b9ddf1"/>
    <path d="M0 662Q166 539 369 671T1080 625V890H0" fill="#2b4a75"/>
    ${repeat(28, i => `<use xlink:href="#fir" transform="translate(${i*41} 851) scale(${.64+.32*Math.sin(i*10)})" opacity=".55"/>`)}
    <path d="M0 783Q336 890 655 818Q962 762 1080 800V1076H0" fill="url(#drift)"/>
    <use xlink:href="#fir" transform="translate(85 905) scale(1.48)"/>
    <use xlink:href="#fir" transform="translate(1004 901) scale(1.36)"/>
    <use xlink:href="#fir" transform="translate(37 939) scale(.93)"/>
    <use xlink:href="#fir" transform="translate(1071 966) scale(1.06)"/>
    <path d="M0 900Q124 863 293 914T741 925Q1005 885 1080 908V1130H0" fill="url(#drift)"/>
    <ellipse cx="535" cy="950" rx="475" ry="38" fill="#4a7db2" opacity=".65"/>`;
}


function cabin(t, count) {
    // The front door stays available even when all four windows are dark.
    return `<g stroke-linejoin="round">
    ${repeat(6, i => {
        const p = (t / 4 + i / 6) % 1;
        return `<circle cx="${211+70*p+11*Math.sin(p*8)}" cy="${344-83*p}" r="${12+p*18}"
            fill="#d2edff" opacity="${count ? (1-p)*.33 : 0}"/>`;
    })}
    <g transform="translate(-86 -43)"><path d="M259 526V402H336V501" fill="url(#timber)" stroke="#35273e" stroke-width="8"/>
    <rect x="248" y="382" width="99" height="33" rx="8" fill="#573047" stroke="#382437" stroke-width="6"/>
    <path d="M241 395q-6-28 15-26q52-11 84 1q14 2 14 29q-20-10-28 5q-11 12-15-6q-29-8-70-3" fill="url(#frost)"/></g>
    <path d="M126 494L540 342L954 494V945H126Z" fill="url(#timber)" stroke="#31233a" stroke-width="11"/>
    <path d="M126 494L540 342L954 494V945H126Z" fill="url(#boards)"/>
    <path d="M126 518L540 378L954 518" fill="none" stroke="#482638" stroke-width="36"/>
    <path d="M87 516L540 338L993 516" fill="none" stroke="#2b2138" stroke-width="58"/>
    <path d="M87 508L540 332L993 508" fill="none" stroke="#bb5e46" stroke-width="30"/>
    <path d="M58 495Q53 470 88 457L509 299Q540 284 572 299L994 459Q1022 469 1022 495
        Q999 516 966 499L851 455Q839 451 835 476Q828 492 820 470Q811 435 780 431L540 340L327 424
        Q277 436 272 457Q262 478 254 462Q249 451 235 459L108 500Q83 516 58 495Z" fill="url(#frost)"/>
    <path d="M81 473L517 310Q540 298 569 311L994 474" fill="none" stroke="#fff" stroke-width="7"/>
    ${repeat(2, i => `<g transform="translate(${i?944:136} 0)">
        <path d="M0 538V946" stroke="#4f2b3c" stroke-width="33"/>
        <path d="M-5 537V934" stroke="#ca7152" stroke-width="7"/>
        ${repeat(5, j => `<circle cy="${557+84*j}" r="5" fill="#281933"/>`)}
    </g>`)}
    <rect x="445" y="797" width="190" height="154" rx="34" fill="#37223a"/>
    <path d="M467 949V844Q467 813 501 813H579Q613 813 613 844V949Z" fill="#193659" stroke="#d28156" stroke-width="9"/>
    <path d="M488 943v-93M509 943v-115M531 943v-115M553 943v-115M575 943v-115M597 943v-93" stroke="#102740" stroke-width="4"/>
    <rect x="502" y="848" width="76" height="53" rx="9" fill="#112344" stroke="#8eabc0" stroke-width="5"/>
    <path d="M516 875h48" stroke="#95fbe6" stroke-width="8"/>
    <circle cx="595" cy="905" r="8" fill="#ffca60"/>
    <path d="M427 943H653L704 990H376Z" fill="#647da1"/>
    <path d="M417 951H663M393 973H687M370 993H710" fill="none" stroke="#e5f6ff" stroke-width="11"/>
    ${[391,689].map(x => `<g transform="translate(${x} 860)">
        <circle r="77" fill="url(#aura)" opacity=".67"/>
        <path d="M0-29V-44M-25-24L0-44L25-24Z" fill="#23253f" stroke="#23253f" stroke-width="6"/>
        <path d="M-20-24H20L14 21H-14Z" fill="url(#lamp)" stroke="#2b2138" stroke-width="6"/>
    </g>`).join('')}
    <path d="M119 932Q223 900 354 943Q399 936 428 968L118 975ZM680 967Q694 938 772 944Q871 886 1080 924V975Z" fill="url(#drift)"/>
    <path d="M0 1018Q214 957 402 1006Q514 1047 712 995Q911 950 1080 991V1135H0Z" fill="url(#drift)"/>
    </g>`;
}

function room(t, pod, {on, light, blocks, paused}) {
    const color = paused ? '#ff8264' : tint;
    const letter = 'ABCD'[pod];
    return `<g transform="translate(${centers[pod]} 613)">
        <circle r="144" fill="url(#aura)" opacity="${light}"/>
        <use xlink:href="#pane" fill="#40223b" stroke="#321e36" stroke-width="28"/>
        <use xlink:href="#pane" fill="url(#glass)" stroke="#db9670" stroke-width="10"/>
        <use xlink:href="#pane" fill="url(#lamp)" opacity="${light}"/>
        <path d="M0-83V74M-70-11H70" fill="none" stroke="#513348" stroke-width="9"/>
        <path d="M-55-39Q-45-62-23-67M-56 11V40" stroke="white" opacity=".34" stroke-width="7"/>
        <path d="M-83 82H83" stroke="#341f39" stroke-width="20"/>
        <path d="M-81 76Q-68 70-41 74L22 76Q50 68 82 75" stroke="#dfedf9" fill="none" stroke-width="10" stroke-linecap="round"/>
        <circle r="35" cy="-12" fill="${paused?'#812e27':night}" stroke="${on ? color : '#7395c0'}" stroke-width="5"/>
        ${label(0, 1, letter, 37, on ? 'white' : '#b5cce4')}
        <g transform="translate(0 134)">
            <rect x="-85" y="-35" width="170" height="69" rx="14" fill="#111f39" stroke="#422237" stroke-width="5"/>
            ${label(0, 1, on ? blocks : '–', 34, on ? color : '#6a81a6')}
            <rect x="-66" y="12" width="132" height="10" rx="5" fill="#35486a"/>
            <rect x="-66" y="12" width="${1.32*blocks}" height="10" rx="5" fill="${color}"/>
            ${paused ? `<g transform="translate(48 -11)">
                <circle r="${13+5*((t*4)%1)}" fill="none" stroke="${color}" opacity="${1-(t*4)%1}" stroke-width="3"/>
                <path d="M-4-9V9M4-9V9" stroke="${color}" stroke-width="5"/></g>` : ''}
        </g>
    </g>`;
}


function penguin(t) {
    const hop = Math.max(...[1, 4.25, 16, 29.5, 35, 41.5, 42].map(at => pulse(t, at, at+.48, .24)));
    const sway = 2*Math.sin(t*3) + hop*4;
    const wave = -(t < 4.5 || t > 40 ? 14*Math.sin(t*9) : 33+8*Math.sin(t*4));
    const tilt = 6*Math.sin(t*1.6) + 6*pulse(t, 6, 27, 1);
    const gaze = 4*pulse(t, 4, 36, 1);
    const blink = 1 - .92*pulse(t%3.7, 2.4, 2.6, .1);
    return `<ellipse cx="187" cy="1069" rx="${121-hop*30}" ry="18" fill="#386594" opacity=".54"/>
    <g transform="translate(187 ${1063-hop*28}) scale(-.84 .84)">
      <g fill="#e7ac76" stroke="#906a5b" stroke-width="2.7"><path d="M-25-17q-7 6-21 7-20-2-26 8 3 5 12 3 7 5 15 0 11 3 25-3l8-10z"/><path d="M23-16q9 7 25 7 16 0 22 9-6 4-14 1-7 4-15 1-12 1-23-5l-6-9z"/></g>
        <g transform="rotate(${sway} 0 -18)">
          <path transform="rotate(${wave} -60 -145)" d="M-59-163q-17-2-31-20-10-11-16-40-3-12-10-4-12 17-7 49 4 33 27 51 21 15 39 7z" fill="#7b8da1" stroke="#596b80" stroke-width="3.4"/>
          <path d="M57-164q28 9 43 41 11 23 9 42-9 5-24-13-13-15-30-20z" fill="#8192a4" stroke="#607185" stroke-width="3.4"/>
          <path d="M-47-200q33-24 75-7 39 15 48 63l6 29-5-3q10 40 4 70l-5-5q-5 33-31 42l-5-3q-22 13-58 2l-7 3q-23-8-34-25l-6 4q-13-21-12-52l-5 3q-3-31 4-57 6-42 31-64z" fill="url(#chickDown)" stroke="#63768a" stroke-width="3.4"/>
          <path d="M-24-148q24-18 45 0 27 23 32 75 4 52-28 60-37 10-62-10-21-16-13-59 6-43 26-66z" fill="#dbe2e4" opacity=".83"/>
          <g stroke="#f0f3f1" stroke-width="3.2" stroke-linecap="round" fill="none" opacity=".65"><path d="m-43-82 5 4 5-6m37 43 5 4 5-6m-12-71 5 4 4-5"/></g>
          <g transform="rotate(${6*Math.sin(t*5)} -58 -157)">
            <path d="M-51-164Q-99-158-112-135T-163-117L-156-85Q-107-76-88-107L-32-137Z" fill="#c82940" stroke="#741e32" stroke-width="4"/>
            <path d="M-147-116L-140-85M-130-120L-123-89" stroke="#ffe0a2" stroke-width="7"/>
          </g>
          <path d="M-65-179Q-24-146 68-173Q85-149 63-142Q-4-122-63-151Q-81-162-65-179" fill="#ed493e" stroke="#9e2931" stroke-width="4"/>
          <path d="M39-165L45-139M24-163L29-137" stroke="#ffdfa1" stroke-width="7"/>
          <g transform="rotate(${tilt} 0 -190)">
            <path d="M-73-194q-20-31-4-72 12-32 53-42-3-8-8-14 14 0 24 12 2-14 10-21 2 12 1 20 12-10 22-11-3 7-9 13 45 5 63 41 20 38 1 74-13 26-49 38-48 15-81-5-13-6-23-15z" fill="url(#chickHood)" stroke="#26384b" stroke-width="4"/>
            <path d="M-64-231q0-37 29-44 26-4 39 18 15-21 38-16 31 9 28 41-1 36-28 52-38 24-73 5-34-17-33-56z" fill="url(#chickFace)"/>
            <g fill="#e6a79c" opacity=".51"><ellipse cx="-44" cy="-210" rx="15" ry="7"/><ellipse cx="49" cy="-210" rx="15" ry="7"/></g>
            <g transform="translate(${gaze} -237) scale(1 ${blink}) translate(0 237)">
              <ellipse cx="-28" cy="-237" rx="12" ry="16" fill="#172438" stroke="#344256" stroke-width="2.5"/>
              <g fill="#fff"><circle cx="-32" cy="-243" r="4.4"/><circle cx="-24" cy="-231" r="2"/></g>
              <g>
                <ellipse cx="32" cy="-237" rx="12" ry="16" fill="#172438" stroke="#344256" stroke-width="2.5"/>
                <g fill="#fff"><circle cx="28" cy="-243" r="4.4"/><circle cx="36" cy="-231" r="2"/></g>
              </g>
            </g>
            <path d="M-43-258q9-10 18-6m49 1q10-5 19 6" fill="none" stroke="#596475" stroke-width="3.8" stroke-linecap="round"/>
            <path  d="M-12-217q14 0 29 0-6 15-13 16-9-1-16-16z" fill="#bc7157" stroke="#825447" stroke-width="2"/>
            <path d="M-15-219q16-14 34 0-1 6-15 7-13-1-19-7z" fill="#efaf68" stroke="#93694f" stroke-width="2.3"/>
          </g>
        </g>
    </g>`;
}


// Outbound mail waits at the door until a worker is available.
// Each check mark follows its own request's path back to the client.
function mail(t, [send, pod, begin, reply]) {
    const returning = t >= reply;
    const time = returning ? 1.8 - (t-reply) : t-send;
    if (time < 0 || (!returning && t > begin)) return '';
    const p = ease(time / .85);
    const q = returning ? ease((time-.85)/.95) : ease(t-begin+1);
    const x = mix(mix(291,540,p), centers[pod], q);
    const y = mix(mix(955,874,p), 611,q) - Math.sin(Math.PI*p)*65 - Math.sin(Math.PI*q)*45;
    const scale = .9 + .2*Math.sin(Math.PI*p) + .18*Math.sin(Math.PI*q);
    return `<g opacity="${ease(time/.16)}">
        <path d="M291 955Q415 785 540 874Q${(540+centers[pod])/2} 658 ${centers[pod]} 611"
            fill="none" stroke="${returning?tint:'#ffebbf'}" opacity="${returning||q>0 ? .9 : 0}"
            stroke-dasharray="6 14" stroke-dashoffset="${(returning?1:-1)*t*54}" stroke-width="6" stroke-linecap="round"/>
        <g transform="translate(${x} ${y}) scale(${scale}) rotate(${(q-p)*-9})">
            ${returning ? `<circle r="39" fill="${tint}" stroke="${night}" stroke-width="7"/>
                <path d="M-17 1L-5 14 19-13" stroke="${night}" stroke-width="9" stroke-linejoin="round" fill="none"/>`
            : `<rect x="-45" y="-33" width="90" height="66" rx="8" fill="#ffffec" stroke="${night}" stroke-width="7"/>
                <path d="M-43-28L0 5 43-28M-42 28L-14-6M42 28L14-6" fill="none" stroke="${night}" stroke-width="5"/>
                <circle r="11" fill="#f35a42" stroke="#942b2a" stroke-width="3"/>`}
        </g>
    </g>`;
}

function lettering(t, count) {
    const [begin, end, title, caption] = cues.find(([, stop]) => t < stop) ?? cues.at(-1);
    const inOut = pulse(t, begin === 0 ? -1 : begin, end === 45 ? 46 : end, .22);
    const lines = title.split('\n');
    return `<g transform="translate(143 63)">
        <path d="M-87-16C-67-61 66-61 87-16M-87 13C-66 59 66 59 87 13" fill="none" stroke="${tint}" stroke-width="4"/>
        ${label(0, 12, 'SlimFaas', 36, 'white', -1)}
    </g>
    ${label(917, 78, count+' pod'+(count===1?'':'s'), 41, count ? '#ffdb91' : cream, -1)}
    <g opacity="${inOut}" transform="translate(0 ${10*(1-inOut)})">
        ${lines.map((s, i) => label(540,(lines.length===1 ? 217 : 170)+i*82,s,78,i===0 ? 'white' : tint,-3)).join('')}
        ${caption.split('\n').map((s, i) => label(540,1170+i*55,s,43,'#f3f6ff',-1)).join('')}
    </g>
    <path d="M65 1267H1015" stroke="#395070" stroke-width="2"/>
    ${label(224, 1314, 'HTTP  /  SIMULATION', 26, '#b8cce4', 2)}
    ${label(907, 1316, 'slimfaas.dev', 32, tint, -.5)}`;
}

export function drawFrame(t) {
    const pods = stateAt(t);
    const count = pods.filter(pod => pod.on).length;
    const replies = calls.filter(([, , , reply]) => t >= reply+1.8).length;
    const sign = t < 9.5 ? 'HTTP' : t < 37.9 ? 'KV CACHE' : t < 40.3 ? 'TIME LAPSE' : 'IDLE';
    const status = t < 4.25 ? 'IDLE' : t < starts[0] ? 'WAKING' : pods[0].paused ? 'A  •  BUSY' :
        t < 34.8 ? 'A  •  READY' : t < 37.9 ? 'DONE' : t < 40.3 ? 'IDLE' : 'Z Z Z';
    return `<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink"
        viewBox="0 0 1080 1350" width="1080" height="1350" font-family="Inter, Arial, sans-serif">
        ${palette()}${background(t)}${cabin(t,count)}
        <g transform="translate(540 448)">
            <rect x="-131" y="-33" width="262" height="66" rx="12" fill="#452737" stroke="#dc8957" stroke-width="5"/>
            ${label(0, 11, sign, 33, cream, 1)}
        </g>
        ${pods.map((p,i) => room(t,i,p)).join('')}
        <g transform="translate(852 930) rotate(3)">
            <path d="M0 10V108" stroke="#5d3943" stroke-width="24"/>
            <rect x="-122" y="-50" width="244" height="114" rx="16" fill="#142b4c" stroke="#754047" stroke-width="9"/>
            <path d="M-123-46Q-112-63-48-55Q111-77 122-45Q85-52 62-39Q40-35 29-46Q-52-43-123-46" fill="url(#frost)"/>
            ${label(0, -1, status, 34, pods[0].paused ? '#ffae8b' : tint)}
            ${label(0, 40, `Replies  ${replies}/5`, 29, '#ffefbe', 2)}
        </g>
        ${penguin(t)}
        ${calls.map(call => mail(t,call)).join('')}
        ${repeat(62, i => `<circle cx="${(i*179+44+25*Math.sin(i+1.9*t))%1080}" cy="${317+(i*137+(19+i%6*5)*t)%785}"
            r="${1.5+i%4*.62}" fill="#f4fcff" opacity="${.28+i%5*.1}"/>`)}
        <path d="M0 1095Q121 1080 255 1097T553 1096T850 1098T1080 1096V1350H0Z" fill="${night}"/>
        ${lettering(t,count)}
    </svg>`;
}

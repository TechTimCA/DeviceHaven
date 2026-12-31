// The console's side of a remote screen session on a real Mac, without a browser. Used by mac-install-test.sh.
//   node mac-screen-test.mjs <wss url> <folder> <refused|session>
// Saves what it saw (the picture put together from the exact pixels, and the video), and fails when something's missing.
import { execFileSync, execFile } from 'node:child_process';
import { readFileSync, writeFileSync, existsSync, rmSync } from 'node:fs';
import { deflateSync, inflateRawSync, crc32 } from 'node:zlib';
import { homedir } from 'node:os';

const [url, folder, mode] = process.argv.slice(2);
const ws = new WebSocket(url, { headers: { Authorization: `Bearer ${process.env.KEY}` } });
ws.binaryType = 'arraybuffer';
const seen = { texts: [], batches: 0, exact: 0, video: 0, keys: 0, sizes: new Set() };
const video = [];
let picture, width = 0, height = 0, covered = 0, closed;
const send = (m) => ws.send(JSON.stringify(m));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const last = (t) => seen.texts.filter((m) => m.t === t).at(-1);
async function until(what, test, seconds = 20) {
  for (let i = 0; i < seconds * 10; i++) { if (test()) return; if (closed !== undefined) break; await sleep(100); }
  throw new Error(`Didn't happen: ${what}. ${closed !== undefined ? `Closed: ${closed}` : ''} ${JSON.stringify(seen.texts.slice(-8))}`);
}

ws.onmessage = (e) => {
  if (typeof e.data === 'string') {
    const m = JSON.parse(e.data);
    seen.texts.push(m);
    if (m.t !== 'cur') console.log('<', e.data.slice(0, 300));
    if (m.t === 'hello' || m.t === 'size') { width = m.w; height = m.h; picture = Buffer.alloc(width * height * 4); covered = new Set(); send({ t: 'caps', v: 3 }); }
    return;
  }
  const b = Buffer.from(e.data);
  const frame = b.readUInt32LE(1);
  if (b[0] === 2) {
    seen.batches++;
    let p = 7;
    for (let i = b.readUInt16LE(5); i > 0; i--) {
      const [x, y, w, h] = [0, 2, 4, 6].map((o) => b.readUInt16LE(p + o)), enc = b[p + 8], len = b.readUInt32LE(p + 9);
      if (enc === 0) {
        const px = inflateRawSync(b.subarray(p + 13, p + 13 + len));
        if (px.length !== w * h * 4) throw new Error('wrong size of exact pixels');
        for (let r = 0; r < h; r++) px.copy(picture, ((y + r) * width + x) * 4, r * w * 4, (r + 1) * w * 4);
        for (let ty = y; ty < y + h; ty += 64) for (let tx = x; tx < x + w; tx += 64) covered.add(`${tx},${ty}`);
        seen.exact++;
      }
      p += 13 + len;
    }
    if (p !== b.length) throw new Error('odd batch');
  } else if (b[0] === 3) {
    seen.video++;
    seen.keys += b[5] & 1;
    seen.sizes.add(`${b.readUInt16LE(6)}x${b.readUInt16LE(8)}`);
    video.push(b.subarray(12 + b.readUInt16LE(10) * 8));
  }
  send({ t: 'ack', f: frame });
};
ws.onclose = (e) => { closed = e.reason; console.log('Closed:', e.reason); };
ws.onerror = (e) => { console.log('Error:', e.message ?? e.error); };

function savePng(name) {
  const rows = Buffer.alloc((width * 4 + 1) * height);
  for (let y = 0; y < height; y++) picture.copy(rows, y * (width * 4 + 1) + 1, y * width * 4, (y + 1) * width * 4);
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type), data]), out = Buffer.alloc(body.length + 8);
    out.writeUInt32BE(data.length, 0); body.copy(out, 4); out.writeUInt32BE(crc32(body), body.length + 4);
    return out;
  };
  const head = Buffer.alloc(13);
  head.writeUInt32BE(width, 0); head.writeUInt32BE(height, 4); head[8] = 8; head[9] = 6;
  writeFileSync(`${folder}/${name}`, Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', head), chunk('IDAT', deflateSync(rows)), chunk('IEND', Buffer.alloc(0))]));
}
const shot = (name) => { try { execFileSync('screencapture', ['-x', `${folder}/${name}`]); } catch (e) { console.log('no screenshot', e.message); } };
const key = async (code, ...held) => {
  for (const c of [...held, code]) send({ t: 'k', c, d: true });
  await sleep(40);
  for (const c of [code, ...held.reverse()]) send({ t: 'k', c, d: false });
  await sleep(40);
};

try {
  if (mode === 'refused') {
    for (let i = 0; i < 600 && closed === undefined; i++) await sleep(100);
    if (!/doesn't allow it yet/.test(closed ?? '')) throw new Error(`Expected to hear it isn't allowed yet, got: ${closed}`);
    await sleep(4000);
    shot('1-what-to-allow.png');
    process.exit(0);
  }

  // The person at the Mac clicks Allow. Nothing of the screen may come before that.
  let clicked = false;
  for (let i = 0; i < 30 && !clicked && closed === undefined; i++) {
    await sleep(1000);
    if (last('hello')) throw new Error('The picture came before anyone allowed it');
    clicked = await new Promise((r) => {
      if (i === 3) shot('2-may-they-connect.png');
      if (i < 4) return r(false);
      execFile('osascript', ['-e', 'tell application "System Events" to tell process "DeviceHaven Remote Screen" to click button "Allow" of window 1'], { timeout: 20000 }, (e, out, err) => { if (e) console.log(err || e.message); r(!e); });
    });
  }
  if (!clicked) throw new Error('No window to click Allow in');
  await until('hello', () => last('hello'), 40);
  await until('the whole screen in exact pixels', () => covered.size >= Math.ceil(width / 64) * Math.ceil(height / 64), 40);
  shot('3-connected.png');

  // Mouse: it goes there, and the Mac says so
  send({ t: 'm', x: Math.round(width / 3), y: Math.round(height / 2) });
  await until('the pointer moving', () => { const c = last('cur'); return c && Math.abs(c.x - width / 3) < 4 && Math.abs(c.y - height / 2) < 4; });

  // Keyboard: type into a document and save it with Command+S
  const text = '/tmp/dh-typed.txt';
  writeFileSync(text, '');
  execFileSync('open', ['-a', 'TextEdit', text]);
  await sleep(6000);
  for (const c of ['KeyD', 'KeyH', 'Space', 'Digit4', 'Digit2']) await key(c);
  await key('KeyA', 'ShiftLeft');
  await key('KeyS', 'MetaLeft');
  for (let i = 0; i < 30 && !readFileSync(text, 'utf8'); i++) await sleep(200);
  console.log('Typed:', JSON.stringify(readFileSync(text, 'utf8')));
  if (readFileSync(text, 'utf8').trim().toLowerCase() !== 'dh 42a')   // TextEdit writes a capital by itself
    { shot('typing-failed.png'); throw new Error('Typing went wrong'); }

  // macOS's own monthly question, if it's there: can it be answered from the console? (Good to know; not required.)
  shot('4-before-clicking-allow.png');
  send({ t: 'b', b: 0, d: true, x: Math.round(width / 2), y: 398 });
  await sleep(80);
  send({ t: 'b', b: 0, d: false, x: Math.round(width / 2), y: 398 });
  await sleep(2500);
  shot('5-after-clicking-allow.png');

  // A drag, which also makes the picture move
  send({ t: 'b', b: 0, d: true, x: Math.round(width / 2), y: 60 });
  for (let i = 0; i < 40; i++) { send({ t: 'm', x: Math.round(width / 2) + i * 4, y: 60 + i * 5 }); await sleep(33); }
  send({ t: 'b', b: 0, d: false, x: Math.round(width / 2) + 160, y: 260 });
  send({ t: 'w', d: 120 });

  send({ t: 'clip', s: 'From the console: é' });
  await sleep(500);
  const clip = execFileSync('pbpaste', { env: { ...process.env, LANG: 'en_US.UTF-8' } }).toString();
  if (clip !== 'From the console: é') throw new Error(`Clipboard: ${clip}`);
  send({ t: 'clipget' });
  await until('the clipboard coming back', () => last('clip')?.s === 'From the console: é');

  const saved = `${homedir()}/DeviceHaven/passwd`;
  rmSync(saved, { force: true });
  send({ t: 'file', id: 'f1', name: '../../etc/passwd', size: 5 });
  send({ t: 'chunk', id: 'f1', d: Buffer.from('hello').toString('base64') });
  send({ t: 'fileend', id: 'f1' });
  await until('the file arriving', () => last('filedone') || last('fileerror'));
  if (!existsSync(saved) || readFileSync(saved, 'utf8') !== 'hello') throw new Error('The file went missing');

  send({ t: 'chat', s: 'Hello from the build. I moved a window around.' });
  await sleep(3000);
  shot('6-chat.png');
  savePng('7-as-the-console-sees-it.png');
  writeFileSync(`${folder}/video.h264`, Buffer.concat(video));
  console.log(`Picture ${width}x${height}; ${seen.batches} batches, ${seen.exact} exact areas, ${seen.video} video pictures (${seen.keys} key) of ${[...seen.sizes]}, ${Buffer.concat(video).length} bytes`);
  if (!seen.video || !seen.keys) throw new Error('No video');
  ws.close();
  await sleep(4000);
  let left = '';
  try { left = execFileSync('pgrep', ['-f', 'MacOS/DeviceHaven Remote Screen']).toString(); } catch { /* none: good */ }
  if (left) throw new Error('The app is still running after the session');
  process.exit(0);
} catch (e) {
  console.log('FAILED:', e.message);
  shot('failed.png');
  if (picture) savePng('failed-as-the-console-sees-it.png');
  process.exit(1);
}

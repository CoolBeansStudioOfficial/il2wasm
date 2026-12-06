// node tools/net-test-server.mjs [port]
// A local HTTP and WebSocket server for the network test programs (tests/Il2Wasm.IL.Tests/FrameworkPrograms f2xx_http_*,
// f2xx_websocket_*) and the browser host's check (tools/web-net-check.mjs). It prints "listening <port>" when ready;
// the test runner starts it once and gives programs its address as IL2WASM_TEST_SERVER (http://127.0.0.1:<port>).
// Every response allows any origin (a page served from elsewhere may fetch it).
//
//   GET  /text                 "hello from the test server", text/plain, X-Test: 1
//   POST /echo                 the request's body back, 201, with its Content-Type, and X-Method / X-Header (the request's X-Probe)
//   GET  /status/<n>           an empty response with status n
//   GET  /stream               three chunks 50 ms apart ("one;", "two;", "three;")
//   GET  /slow                 answers after 10 s (for cancellation)
//   GET  /json                 {"name":"il2wasm","n":42}
//   WS   /ws/echo              echoes each message, text as text and binary as binary; a text "close" closes with 1000 "bye";
//                              "close4001" closes with 4001 "custom"; "big" sends a 100000-byte binary message
//   WS   /ws/refuse            answers the upgrade with 403 (the connection fails)
//   (a WebSocket request that asks for protocols gets the first one)
import { createServer } from 'node:http';
import { createHash } from 'node:crypto';

const cors = { 'Access-Control-Allow-Origin': '*', 'Access-Control-Allow-Headers': '*', 'Access-Control-Allow-Methods': '*', 'Access-Control-Expose-Headers': '*' };

const server = createServer((req, res) => {
  const url = new URL(req.url, 'http://x');
  if (req.method === 'OPTIONS') { res.writeHead(204, cors); res.end(); return; }
  const body = [];
  req.on('data', (d) => body.push(d));
  req.on('end', () => {
    const p = url.pathname;
    if (p === '/text') { res.writeHead(200, { ...cors, 'Content-Type': 'text/plain; charset=utf-8', 'X-Test': '1' }); res.end('hello from the test server'); }
    else if (p === '/echo') {
      res.writeHead(201, { ...cors, 'Content-Type': req.headers['content-type'] ?? 'application/octet-stream', 'X-Method': req.method, 'X-Header': req.headers['x-probe'] ?? '' });
      res.end(Buffer.concat(body));
    }
    else if (p.startsWith('/status/')) { res.writeHead(+p.slice(8), cors); res.end(); }
    else if (p === '/stream') {
      res.writeHead(200, { ...cors, 'Content-Type': 'text/plain' });
      const parts = ['one;', 'two;', 'three;'];
      const next = () => { const s = parts.shift(); if (s === undefined) { res.end(); return; } res.write(s); setTimeout(next, 50); };
      next();
    }
    else if (p === '/slow') { const t = setTimeout(() => { res.writeHead(200, cors); res.end('late'); }, 10000); res.on('close', () => clearTimeout(t)); }
    else if (p === '/json') { res.writeHead(200, { ...cors, 'Content-Type': 'application/json' }); res.end('{"name":"il2wasm","n":42}'); }
    else { res.writeHead(404, cors); res.end('not found'); }
  });
});

// WebSocket (RFC 6455), the server's side: unmasked frames out, masked frames in
const frame = (op, payload) => {
  const n = payload.length;
  const head = n < 126 ? Buffer.from([0x80 | op, n]) : n < 65536 ? Buffer.from([0x80 | op, 126, n >> 8, n & 255]) : Buffer.concat([Buffer.from([0x80 | op, 127, 0, 0, 0, 0]), Buffer.from([n >>> 24, (n >> 16) & 255, (n >> 8) & 255, n & 255])]);
  return Buffer.concat([head, payload]);
};
const closeFrame = (code, reason) => { const r = Buffer.from(reason); const b = Buffer.alloc(2 + r.length); b.writeUInt16BE(code, 0); r.copy(b, 2); return frame(8, b); };

server.on('upgrade', (req, socket) => {
  const url = new URL(req.url, 'http://x');
  if (url.pathname !== '/ws/echo') { socket.end('HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n'); return; }
  const accept = createHash('sha1').update(req.headers['sec-websocket-key'] + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
  const protocols = (req.headers['sec-websocket-protocol'] ?? '').split(',').map((s) => s.trim()).filter(Boolean);
  socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n` + (protocols.length ? `Sec-WebSocket-Protocol: ${protocols[0]}\r\n` : '') + '\r\n');
  let buf = Buffer.alloc(0), parts = [], partOp = 0, closed = false;
  socket.on('error', () => {});
  socket.on('data', (d) => {
    buf = Buffer.concat([buf, d]);
    for (;;) {
      if (buf.length < 2) return;
      const fin = buf[0] & 0x80, op = buf[0] & 15;
      let n = buf[1] & 127, at = 2;
      if (n === 126) { if (buf.length < 4) return; n = buf.readUInt16BE(2); at = 4; }
      else if (n === 127) { if (buf.length < 10) return; n = buf.readUInt32BE(6); at = 10; }
      if (buf.length < at + 4 + n) return;
      const mask = buf.subarray(at, at + 4), payload = Buffer.from(buf.subarray(at + 4, at + 4 + n));
      for (let i = 0; i < n; i++) payload[i] ^= mask[i & 3];
      buf = buf.subarray(at + 4 + n);
      if (op === 8) {
        if (!closed) { closed = true; socket.write(frame(8, payload)); }
        socket.end();
        return;
      }
      if (op === 9) { socket.write(frame(10, payload)); continue; }
      if (op === 10) continue;
      if (op !== 0) partOp = op;
      parts.push(payload);
      if (!fin) continue;
      const msg = Buffer.concat(parts); parts = [];
      const text = partOp === 1 ? msg.toString('utf8') : null;
      if (text === 'close') { closed = true; socket.write(closeFrame(1000, 'bye')); }
      else if (text === 'close4001') { closed = true; socket.write(closeFrame(4001, 'custom')); }
      else if (text === 'big') { const b = Buffer.alloc(100000); for (let i = 0; i < b.length; i++) b[i] = i & 255; socket.write(frame(2, b)); }
      else socket.write(frame(partOp, msg));
    }
  });
});

server.listen(+(process.argv[2] ?? 0), '127.0.0.1', () => {
  process.stdout.write(`listening ${server.address().port}\n`);
});
// (ends with its parent: the test runner closes stdin)
process.stdin.on('end', () => process.exit(0));
process.stdin.on('error', () => process.exit(0));
process.stdin.resume();

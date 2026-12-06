// Runs a module with one thread (il2wasm --no-threads) on the page's own main thread, as .NET's single-threaded browser build
// runs: the page's event loop drives it (Boundary/EventLoop.cs; host/README.md, "A page's main thread"). Main (or an async Main,
// to its first await) runs at once; the program then lives on, called from the page: its timers (setTimeout), its thread pool's
// work (setTimeout 0), its host operations' completions, and its exports, which the page and the packages' JavaScript
// (`<module>.imports.mjs`, loaded from beside the module) call when they like. HttpClient and ClientWebSocket use the page's
// fetch and WebSocket (il2wasm-web.mjs's pageNet: their completions through il2wasm_host_complete). There is no file
// system and no threads. The page must be
// cross-origin isolated (the module's memory is shared): host/web/server.mjs sends the headers.
import { webImports, memoryLimits } from './il2wasm-web.mjs';
import { nativeLibraries, linkNatives, bindNatives, loadHostImports } from '../natives.mjs';

/**
 * options: { module: URL, args: [string] (after the program's name), env: { name: value }, onOutput(text, isError) }.
 * Resolves, once Main has returned, with { instance, exports, main (what main returned: the exit code of a synchronous Main),
 * mainDone: a promise of Main's exit code (an async Main's once its task has ended, a synchronous Main's at once; 3 after an
 * unhandled exception, which ends the program), ended() (whether it has), end() (the page is done with the program: no more
 * calls into it) }. The program lives on after Main until it ends or the page ends it.
 */
export async function runOnPage(options) {
  const moduleUrl = new URL(options.module, location.href);
  const bytes = new Uint8Array(await (await fetch(moduleUrl)).arrayBuffer());
  const module = await WebAssembly.compile(bytes);
  const memory = new WebAssembly.Memory(memoryLimits(bytes)); // (shared or not, as the module declares)
  let instance = null, ended = false, asyncMain = false, settle;
  const mainDone = new Promise((r) => { settle = r; });
  const fail = (code) => { ended = true; settle(code); };
  const out = {
    mainCanBlock: false,
    write: (text) => options.onOutput?.(text, false),
    error: (type, message, stack) => { options.onOutput?.(`Unhandled exception. ${type}: ${message}${stack ? '\n' + stack : ''}\n`, true); fail(3); },
  };
  const imports = {
    env: { memory },
    il2wasm: webImports(module, () => memory, out, {
      args: [moduleUrl.pathname.split('/').at(-1), ...(options.args ?? [])], env: options.env ?? {},
      exports: () => instance.exports, ended: () => ended,
      onMainAsync: () => { asyncMain = true; }, onMainFinished: (code) => settle(code),
    }),
  };
  const read = async (f) => new Uint8Array(await (await fetch(new URL(f, moduleUrl))).arrayBuffer());
  const natives = {};
  for (const l of nativeLibraries(module)) natives[l.file] = await read(l.file);
  Object.assign(imports, linkNatives(module, memory, (f) => natives[f]));
  Object.assign(imports, await loadHostImports(module, memory, (f) => new URL(f, moduleUrl).href));
  instance = await WebAssembly.instantiate(module, imports);
  // (a package's JavaScript calls the exports through these: once the program has ended they do nothing)
  const exports = Object.fromEntries(Object.entries(instance.exports).map(([k, v]) => [k, typeof v === 'function' ? (...a) => (ended ? undefined : v(...a)) : v]));
  bindNatives(exports);
  instance.exports.init();
  const main = instance.exports.main ? instance.exports.main() : undefined;
  if (!asyncMain && !ended) settle(main ?? 0);
  return { instance, exports, main, mainDone, ended: () => ended, end: () => { ended = true; } };
}

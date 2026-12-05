// Runs NativeAOT-LLVM's build of the boundary micro-benchmark (node run.cjs <dir with boundary-naot.js>): the
// Emscripten instance gets the import module "boundary" from the same JavaScript as il2wasm's module
// (../BoundaryLib/boundary.imports.mjs), given the instance's memory and exports.
const { join, resolve } = require('node:path');
const { pathToFileURL } = require('node:url');
const dir = resolve(process.argv[2] ?? '.');
(async () => {
  const glue = (await import(pathToFileURL(join(__dirname, '..', 'BoundaryLib', 'boundary.imports.mjs')).href)).default;
  let instance = null;
  const memory = { get buffer() { return instance.exports.memory.buffer; } };
  const host = glue({ memory, exports: () => instance.exports });
  const inst = WebAssembly.instantiate;
  WebAssembly.instantiate = (m, imports) => {
    imports = { ...imports, boundary: host };
    return inst.call(WebAssembly, m, imports).then((r) => { instance = r.instance ?? r; return r; });
  };
  process.chdir(dir);
  require(join(dir, 'boundary-naot.js'));
})();

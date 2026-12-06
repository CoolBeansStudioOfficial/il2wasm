// The host side of HostImportLib's "page" imports (src/Il2Wasm/IL/Lower/NativeLibraries.cs, host/natives.mjs).
export default function ({ memory, exports }) {
  return {
    set_title(p) {
      const bytes = new Uint8Array(memory.buffer);
      let end = p;
      while (bytes[end]) end++;
      console.log('title: ' + new TextDecoder().decode(bytes.slice(p, end)));
    },
    add: (a, b) => a + b,
    fire: (id) => exports().page_event(id),
    // (an event from the host's own loop: the export is called after the call into the module has returned)
    after: (id, ms) => { setTimeout(() => exports().page_later(id), ms); },
  };
}

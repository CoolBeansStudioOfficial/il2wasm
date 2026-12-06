// il2wasm: the boundary of .NET's browser HTTP handler (upstream BrowserHttpHandler, unchanged, calls this), over the
// host's fetch (SPEC section 8) instead of the browser runtime's JavaScript interop: each JSImport is an import of
// module il2wasm (http_*); a promise is a host operation (Il2Wasm.Runtime.HostOps) the host completes when its fetch
// does, and a rejected one faults with the stock JSException (System.Runtime.InteropServices.JavaScript), whose message
// is the JavaScript error's toString() as the browser runtime marshals it. The controller is a handle of the host's.
// String arrays go as one block: a count, then each string's length and its UTF-16 characters.
using System.Buffers;
using System.Net.Http.Headers;
using System.Runtime.InteropServices.JavaScript;
using System.Threading;
using System.Threading.Tasks;
using Il2Wasm.Runtime;

namespace System.Runtime.InteropServices.JavaScript
{
    /// <summary>A host object (the fetch controller): its handle. (The stock JSObject proxies the browser runtime's
    /// objects; this one is the library's own, as no other code sees it.)</summary>
    internal sealed class JSObject : IDisposable
    {
        internal readonly int Handle;
        internal JSObject(int handle) => Handle = handle;
        public bool IsDisposed { get; private set; }
        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            System.Net.Http.BrowserHttpInterop.Dispose(Handle);
        }
    }

    internal static class CancelablePromise
    {
        /// <summary>As the browser runtime's: a pending promise is rejected with "Error: OperationCanceledException"; a
        /// completed one is left as it is; a task that is no promise is an error.</summary>
        public static void CancelPromise(Task promise)
        {
            if (promise.IsCompleted) return;
            if (!HostOps.Cancel(promise, "Error: OperationCanceledException") && !promise.IsCompleted)
                throw new InvalidOperationException("Expected Task converted from JS Promise");
        }
    }
}

namespace System.Net.Http
{
    internal static unsafe partial class BrowserHttpInterop
    {
        static class Host
        {
            [Import("il2wasm", "http_create_controller")] public static extern int CreateController();
            [Import("il2wasm", "http_abort")] public static extern void Abort(int controller);
            [Import("il2wasm", "http_dispose")] public static extern void Dispose(int controller);
            /// <summary>Starts the fetch (operation op): the uri, the headers' and the options' names and values (string
            /// blocks; an option value is its JavaScript type's letter and its text), and the body (bodyLength -1: none;
            /// -2: streamed, through StreamWrite and StreamClose). 0, or minus 1 + the length of what it threw (in err).</summary>
            [Import("il2wasm", "http_fetch")] public static extern int Fetch(int controller, int op, char* uri, int uriLength, char* block, int blockLength, byte* body, int bodyLength, char* err, int errSize);
            /// <summary>Writes the part of a streamed body (operation op; the bytes are copied at once).</summary>
            [Import("il2wasm", "http_stream_write")] public static extern void StreamWrite(int controller, int op, byte* buffer, int length);
            /// <summary>Ends a streamed body (operation op).</summary>
            [Import("il2wasm", "http_stream_close")] public static extern void StreamClose(int controller, int op);
            /// <summary>Whether the host's fetch takes a streamed body (the browser runtime's test).</summary>
            [Import("il2wasm", "http_supports_streaming_request")] public static extern int SupportsStreamingRequest();
            [Import("il2wasm", "http_supports_streaming_response")] public static extern int SupportsStreamingResponse();
            [Import("il2wasm", "http_status")] public static extern int Status(int controller);
            /// <summary>The response's type (basic, cors, opaque...) into the buffer: its length in characters (-1: none).</summary>
            [Import("il2wasm", "http_type")] public static extern int Type(int controller, char* buffer, int size);
            /// <summary>The response's headers as a string block (names then values) into the buffer: its length in characters.</summary>
            [Import("il2wasm", "http_headers")] public static extern int Headers(int controller, char* buffer, int size);
            /// <summary>Reads the whole body (operation op, whose result is its length).</summary>
            [Import("il2wasm", "http_body_length")] public static extern void BodyLength(int controller, int op);
            /// <summary>The body read, into the buffer: the bytes copied.</summary>
            [Import("il2wasm", "http_body")] public static extern int Body(int controller, byte* buffer, int size);
            /// <summary>Reads the next part of a streamed body into the buffer (operation op, whose result is the bytes
            /// read: 0 at the end; the buffer is pinned until it completes).</summary>
            [Import("il2wasm", "http_stream_read")] public static extern void StreamRead(int controller, int op, byte* buffer, int size);
        }

        internal static void Dispose(int handle) => Host.Dispose(handle);

        public static bool SupportsStreamingRequest() => Host.SupportsStreamingRequest() != 0;
        public static bool SupportsStreamingResponse() => Host.SupportsStreamingResponse() != 0;

        public static JSObject CreateController() => new JSObject(Host.CreateController());

        public static void Abort(JSObject httpController) => Host.Abort(httpController.Handle);

        public static Task TransformStreamWriteUnsafe(JSObject httpController, ReadOnlyMemory<byte> buffer, MemoryHandle handle)
        {
            int op = Promise(out var task);
            Host.StreamWrite(httpController.Handle, op, (byte*)handle.Pointer, buffer.Length);
            return task;
        }

        public static Task TransformStreamClose(JSObject httpController)
        {
            int op = Promise(out var task);
            Host.StreamClose(httpController.Handle, op);
            return task;
        }

        public static int GetResponseStatus(JSObject httpController) => Host.Status(httpController.Handle);

        public static string? GetResponseType(JSObject httpController)
        {
            char* b = stackalloc char[64];
            int n = Host.Type(httpController.Handle, b, 64);
            if (n < 0) return null;
            if (n > 64)
            {
                var s = new string('\0', n);
                fixed (char* p = s) Host.Type(httpController.Handle, p, n);
                return s;
            }
            return new string(b, 0, n);
        }

        public static void GetResponseHeaders(JSObject httpController, HttpHeaders resposeHeaders, HttpHeaders contentHeaders)
        {
            int n = Host.Headers(httpController.Handle, null, 0);
            char[] block = new char[n];
            fixed (char* p = block) Host.Headers(httpController.Handle, p, n);
            var all = ReadBlock(block);
            int half = all.Length / 2;
            // Some of the headers may not even be valid header types in .NET thus we use TryAddWithoutValidation
            // CORS will only allow access to certain headers on browser.
            for (int i = 0; i < half; i++)
            {
                if (!resposeHeaders.TryAddWithoutValidation(all[i], all[half + i]))
                {
                    contentHeaders.TryAddWithoutValidation(all[i], all[half + i]);
                }
            }
        }

        public static Task Fetch(JSObject httpController, string uri, string[] headerNames, string[] headerValues, string[] optionNames, object?[] optionValues)
            => Start(httpController, uri, headerNames, headerValues, optionNames, optionValues, null, -1);

        public static Task FetchStream(JSObject httpController, string uri, string[] headerNames, string[] headerValues, string[] optionNames, object?[] optionValues)
            => Start(httpController, uri, headerNames, headerValues, optionNames, optionValues, null, -2);

        public static Task FetchBytes(JSObject httpController, string uri, string[] headerNames, string[] headerValues, string[] optionNames, object?[] optionValues, MemoryHandle pinBuffer, int bodyLength)
            => Start(httpController, uri, headerNames, headerValues, optionNames, optionValues, (byte*)pinBuffer.Pointer, bodyLength);

        static Task Start(JSObject c, string uri, string[] headerNames, string[] headerValues, string[] optionNames, object?[] optionValues, byte* body, int bodyLength)
        {
            var strings = new string[headerNames.Length * 2 + optionNames.Length * 2 + 2];
            int k = 0;
            strings[k++] = headerNames.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var h in headerNames) strings[k++] = h;
            foreach (var h in headerValues) strings[k++] = h;
            strings[k++] = optionNames.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var o in optionNames) strings[k++] = o;
            // (each value tagged with its JavaScript type: s string, b boolean, d number, n null)
            foreach (var o in optionValues) strings[k++] = o switch
            {
                null => "n",
                bool b => b ? "btrue" : "bfalse",
                string str => "s" + str,
                IConvertible conv when o is not char && Type.GetTypeCode(o.GetType()) is >= TypeCode.SByte and <= TypeCode.Decimal => "d" + conv.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => "s" + (o.ToString() ?? ""),
            };
            char[] block = WriteBlock(strings);
            int op = Promise(out var task);
            const int ErrSize = 1024;
            char* err = stackalloc char[ErrSize];
            int r;
            fixed (char* u = uri) fixed (char* bl = block) r = Host.Fetch(c.Handle, op, u, uri.Length, bl, block.Length, body, bodyLength, err, ErrSize);
            if (r < 0)
            {
                HostOps.Forget(op);
                throw new JSException(new string(err, 0, Math.Min(-r - 1, ErrSize)));
            }
            return task;
        }

        /// <summary>A host operation as the browser runtime's promise: a host error is a JSException.</summary>
        static int Promise(out Task<int> task) => HostOps.Begin(out task, static m => new JSException(m));

        public static Task<int> GetStreamedResponseBytesUnsafe(JSObject jsController, Memory<byte> buffer, MemoryHandle handle)
        {
            int op = Promise(out var task);
            Host.StreamRead(jsController.Handle, op, (byte*)handle.Pointer, buffer.Length);
            return task;
        }

        public static Task<int> GetResponseLength(JSObject fetchResponse)
        {
            int op = Promise(out var task);
            Host.BodyLength(fetchResponse.Handle, op);
            return task;
        }

        public static int GetResponseBytes(JSObject fetchResponse, Span<byte> buffer)
        {
            fixed (byte* p = buffer) return Host.Body(fetchResponse.Handle, p, buffer.Length);
        }

        static char[] WriteBlock(string[] strings)
        {
            int n = 1;
            foreach (var s in strings) n += 1 + s.Length;
            var b = new char[n];
            int k = 0;
            b[k++] = (char)strings.Length;
            foreach (var s in strings) { b[k++] = (char)s.Length; s.CopyTo(0, b, k, s.Length); k += s.Length; }
            return b;
        }

        static string[] ReadBlock(char[] b)
        {
            if (b.Length == 0) return [];
            var r = new string[b[0]];
            int k = 1;
            for (int i = 0; i < r.Length; i++) { int len = b[k++]; r[i] = new string(b, k, len); k += len; }
            return r;
        }

        public static async Task CancellationHelper(Task promise, CancellationToken cancellationToken, JSObject jsController)
        {
            Http.CancellationHelper.ThrowIfCancellationRequested(cancellationToken);

            if (promise.IsCompletedSuccessfully)
            {
                return;
            }
            try
            {
                using (var operationRegistration = cancellationToken.Register(static s =>
                {
                    (Task _promise, JSObject _jsController) = ((Task, JSObject))s!;
                    CancelablePromise.CancelPromise(_promise);
                    if (!_jsController.IsDisposed)
                    {
                        Abort(_jsController);
                    }
                }, (promise, jsController)))
                {
                    await promise.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException oce) when (cancellationToken.IsCancellationRequested)
            {
                Http.CancellationHelper.ThrowIfCancellationRequested(oce, cancellationToken);
            }
            catch (JSException jse)
            {
                if (jse.Message.StartsWith("AbortError", StringComparison.Ordinal))
                {
                    throw Http.CancellationHelper.CreateOperationCanceledException(jse, CancellationToken.None);
                }
                if (jse.Message.Contains("BrowserHttpWriteStream.Rejected", StringComparison.Ordinal))
                {
                    throw; // do not translate
                }
                Http.CancellationHelper.ThrowIfCancellationRequested(jse, cancellationToken);
                throw new HttpRequestException(jse.Message, jse);
            }
        }

        public static async Task<T> CancellationHelper<T>(Task<T> promise, CancellationToken cancellationToken, JSObject jsController)
        {
            Http.CancellationHelper.ThrowIfCancellationRequested(cancellationToken);
            if (promise.IsCompletedSuccessfully)
            {
                return promise.Result;
            }
            await CancellationHelper((Task)promise, cancellationToken, jsController).ConfigureAwait(false);
            return promise.Result;
        }
    }
}

// il2wasm: Interop.Brotli's calls into libSystem.IO.Compression.Native (the LibraryImport generator's work, by hand):
// libbrotli's own entry points, served by the framework directory's libSystem.IO.Compression.Native.wasm (a side
// module built by tools/native.mjs from dotnet/runtime's src/native/external/brotli over native/libc). A safe handle
// goes as its handle's value; a returned one is made here, as the generated code makes it.
using System;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static partial class Interop
{
    internal static unsafe partial class Brotli
    {
        private const string Lib = "libSystem.IO.Compression.Native";

        [DllImport(Lib, EntryPoint = "BrotliDecoderCreateInstance")] private static extern IntPtr DecoderCreate(IntPtr allocFunc, IntPtr freeFunc, IntPtr opaque);
        [DllImport(Lib, EntryPoint = "BrotliDecoderDecompressStream")] private static extern int DecoderDecompressStream(IntPtr state, nuint* availableIn, byte** nextIn, nuint* availableOut, byte** nextOut, nuint* totalOut);
        [DllImport(Lib, EntryPoint = "BrotliDecoderDecompress")] private static extern int DecoderDecompress(nuint availableInput, byte* inBytes, nuint* availableOutput, byte* outBytes);
        [DllImport(Lib, EntryPoint = "BrotliDecoderDestroyInstance")] private static extern void DecoderDestroy(IntPtr state);
        [DllImport(Lib, EntryPoint = "BrotliDecoderIsFinished")] private static extern int DecoderIsFinished(IntPtr state);
        [DllImport(Lib, EntryPoint = "BrotliEncoderCreateInstance")] private static extern IntPtr EncoderCreate(IntPtr allocFunc, IntPtr freeFunc, IntPtr opaque);
        [DllImport(Lib, EntryPoint = "BrotliEncoderSetParameter")] private static extern int EncoderSetParameter(IntPtr state, int parameter, uint value);
        [DllImport(Lib, EntryPoint = "BrotliEncoderCompressStream")] private static extern int EncoderCompressStream(IntPtr state, int op, nuint* availableIn, byte** nextIn, nuint* availableOut, byte** nextOut, nuint* totalOut);
        [DllImport(Lib, EntryPoint = "BrotliEncoderHasMoreOutput")] private static extern int EncoderHasMoreOutput(IntPtr state);
        [DllImport(Lib, EntryPoint = "BrotliEncoderMaxCompressedSize")] private static extern nuint EncoderMaxCompressedSize(nuint inputSize);
        [DllImport(Lib, EntryPoint = "BrotliEncoderDestroyInstance")] private static extern void EncoderDestroy(IntPtr state);
        [DllImport(Lib, EntryPoint = "BrotliEncoderCompress")] private static extern int EncoderCompress(int quality, int window, int v, nuint availableInput, byte* inBytes, nuint* availableOutput, byte* outBytes);

        private static SafeBrotliDecoderHandle Decoder(IntPtr h) { var s = new SafeBrotliDecoderHandle(); Marshal.InitHandle(s, h); return s; }
        private static SafeBrotliEncoderHandle Encoder(IntPtr h) { var s = new SafeBrotliEncoderHandle(); Marshal.InitHandle(s, h); return s; }

        internal static partial SafeBrotliDecoderHandle BrotliDecoderCreateInstance(IntPtr allocFunc, IntPtr freeFunc, IntPtr opaque) => Decoder(DecoderCreate(allocFunc, freeFunc, opaque));

        internal static unsafe partial int BrotliDecoderDecompressStream(SafeBrotliDecoderHandle state, ref nuint availableIn, byte** nextIn, ref nuint availableOut, byte** nextOut, out nuint totalOut)
        {
            // (a byref is the address of its target: the caller's locals do not move during the call)
            nuint total = 0;
            fixed (nuint* ai = &availableIn) fixed (nuint* ao = &availableOut)
            {
                int r = DecoderDecompressStream(state.DangerousGetHandle(), ai, nextIn, ao, nextOut, &total);
                totalOut = total;
                return r;
            }
        }

        internal static unsafe partial BOOL BrotliDecoderDecompress(nuint availableInput, byte* inBytes, nuint* availableOutput, byte* outBytes) => (BOOL)DecoderDecompress(availableInput, inBytes, availableOutput, outBytes);

        internal static partial void BrotliDecoderDestroyInstance(IntPtr state) => DecoderDestroy(state);

        internal static partial BOOL BrotliDecoderIsFinished(SafeBrotliDecoderHandle state) => (BOOL)DecoderIsFinished(state.DangerousGetHandle());

        internal static partial SafeBrotliEncoderHandle BrotliEncoderCreateInstance(IntPtr allocFunc, IntPtr freeFunc, IntPtr opaque) => Encoder(EncoderCreate(allocFunc, freeFunc, opaque));

        internal static partial BOOL BrotliEncoderSetParameter(SafeBrotliEncoderHandle state, BrotliEncoderParameter parameter, uint value) => (BOOL)EncoderSetParameter(state.DangerousGetHandle(), (int)parameter, value);

        internal static unsafe partial BOOL BrotliEncoderCompressStream(SafeBrotliEncoderHandle state, BrotliEncoderOperation op, ref nuint availableIn, byte** nextIn, ref nuint availableOut, byte** nextOut, out nuint totalOut)
        {
            nuint total = 0;
            fixed (nuint* ai = &availableIn) fixed (nuint* ao = &availableOut)
            {
                int r = EncoderCompressStream(state.DangerousGetHandle(), (int)op, ai, nextIn, ao, nextOut, &total);
                totalOut = total;
                return (BOOL)r;
            }
        }

        internal static partial BOOL BrotliEncoderHasMoreOutput(SafeBrotliEncoderHandle state) => (BOOL)EncoderHasMoreOutput(state.DangerousGetHandle());

        internal static partial nuint BrotliEncoderMaxCompressedSize(nuint inputSize) => EncoderMaxCompressedSize(inputSize);

        internal static partial void BrotliEncoderDestroyInstance(IntPtr state) => EncoderDestroy(state);

        internal static unsafe partial BOOL BrotliEncoderCompress(int quality, int window, int v, nuint availableInput, byte* inBytes, nuint* availableOutput, byte* outBytes) => (BOOL)EncoderCompress(quality, window, v, availableInput, inBytes, availableOutput, outBytes);
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Threading;

namespace System.Collections.Generic
{
    public partial class Comparer<T>
    {
        // il2wasm: a static readonly field set by the type's initializer, as NativeAOT's Default is: the initializer runs at
        // compile time (preinit, which knows the Generics tests below), so Default is a constant of its exact class, and a
        // call on it is a direct call the inliner can take, where the lazy Interlocked form kept a dispatch and an
        // allocation path in every loop that compares.
        private static readonly Comparer<T> s_default = CreateComparer();

        public static Comparer<T> Default
        {
            [MethodImplAttribute(MethodImplOptions.AggressiveInlining)]
            get => s_default;
        }

        // il2wasm: the comparer type is chosen when T is known (each instantiation is compiled on its own)
        private static Comparer<T> CreateComparer()
        {
            if (Il2Wasm.Runtime.Generics.Implements<T>("System.IComparable`1"))
                return (Comparer<T>)Il2Wasm.Runtime.Generics.New<T>("System.Collections.Generic.GenericComparer`1");
            if (Il2Wasm.Runtime.Generics.IsNullable<T>())
                return (Comparer<T>)Il2Wasm.Runtime.Generics.NewOfNullableArg<T>("System.Collections.Generic.NullableComparer`1");
            if (Il2Wasm.Runtime.Generics.IsEnum<T>())
                return (Comparer<T>)Il2Wasm.Runtime.Generics.New<T>("System.Collections.Generic.EnumComparer`1");
            return new ObjectComparer<T>();
        }
    }

    internal partial class EnumComparer<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Compare(T x, T y) => JitHelpers.EnumCompareTo(x, y);
    }
}

/* il2wasm's small C library: the math functions the native libraries need (libbrotli's log2). Deterministic: only
 * IEEE operations, no table or host call, so every host gives the same bits. */
#include <math.h>

/* ln(m) for m in [sqrt(1/2), sqrt(2)] by the atanh series: 2 * (f + f^3/3 + f^5/5 + ...), f = (m-1)/(m+1) */
static double ln_reduced(double m)
{
    double f = (m - 1.0) / (m + 1.0), f2 = f * f;
    double s = 1.0 / 25.0;
    s = s * f2 + 1.0 / 23.0; s = s * f2 + 1.0 / 21.0; s = s * f2 + 1.0 / 19.0; s = s * f2 + 1.0 / 17.0;
    s = s * f2 + 1.0 / 15.0; s = s * f2 + 1.0 / 13.0; s = s * f2 + 1.0 / 11.0; s = s * f2 + 1.0 / 9.0;
    s = s * f2 + 1.0 / 7.0; s = s * f2 + 1.0 / 5.0; s = s * f2 + 1.0 / 3.0; s = s * f2 + 1.0;
    return 2.0 * f * s;
}

/* x = m * 2^e with m in [sqrt(1/2), sqrt(2)]; false for what has no logarithm (the result is in *special) */
static int split(double x, double *m, int *e, double *special)
{
    union { double d; unsigned long long u; } v;
    v.d = x;
    if ((v.u >> 63) && (v.u << 1)) { *special = NAN; return 0; }           /* negative */
    if ((v.u << 1) == 0) { *special = -INFINITY; return 0; }               /* +-0 */
    if (((v.u >> 52) & 0x7FF) == 0x7FF) { *special = x; return 0; }        /* infinity, NaN */
    int k = 0;
    if (((v.u >> 52) & 0x7FF) == 0) { v.d = x * 18014398509481984.0; k = -54; } /* subnormal: scaled by 2^54 */
    *e = (int)((v.u >> 52) & 0x7FF) - 1023 + k;
    v.u = (v.u & 0xFFFFFFFFFFFFFULL) | 0x3FF0000000000000ULL;
    *m = v.d;
    if (*m > 1.4142135623730951) { *m *= 0.5; (*e)++; }
    return 1;
}

double log2(double x)
{
    double m, sp; int e;
    if (!split(x, &m, &e, &sp)) return sp;
    return (double)e + ln_reduced(m) * 1.4426950408889634;
}

double log(double x)
{
    double m, sp; int e;
    if (!split(x, &m, &e, &sp)) return sp;
    return (double)e * 0.6931471805599453 + ln_reduced(m);
}

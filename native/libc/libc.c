/* il2wasm's small C library for native libraries shipped as WebAssembly side modules (docs/PACKAGES.md section 2).
 * Freestanding: what a library such as libbrotli or libzstd needs of a C library, and nothing more. The allocator is
 * the module's own heap, reached through the host (il2wasm.alloc and il2wasm.free, host/natives.mjs): one heap, since
 * the module owns the memory's growth. Memory operations are the wasm bulk-memory instructions (-mbulk-memory). */
#include <stddef.h>
#include <stdlib.h>
#include <string.h>

#define IMPORT(name) __attribute__((import_module("il2wasm"), import_name(name)))
IMPORT("alloc") extern void *il2wasm_alloc(size_t size);
IMPORT("free") extern void il2wasm_free(void *p);

/* ---- memory */

void *memcpy(void *restrict d, const void *restrict s, size_t n) { return __builtin_memcpy(d, s, n); }
void *memmove(void *d, const void *s, size_t n) { return __builtin_memmove(d, s, n); }
void *memset(void *d, int c, size_t n) { return __builtin_memset(d, c, n); }

int memcmp(const void *a, const void *b, size_t n)
{
    const unsigned char *x = a, *y = b;
    for (; n; n--, x++, y++) if (*x != *y) return *x - *y;
    return 0;
}

void *memchr(const void *s, int c, size_t n)
{
    const unsigned char *p = s;
    for (; n; n--, p++) if (*p == (unsigned char)c) return (void *)p;
    return 0;
}

/* ---- strings */

size_t strlen(const char *s) { const char *p = s; while (*p) p++; return (size_t)(p - s); }

int strcmp(const char *a, const char *b)
{
    for (; *a && *a == *b; a++, b++) {}
    return *(const unsigned char *)a - *(const unsigned char *)b;
}

int strncmp(const char *a, const char *b, size_t n)
{
    for (; n && *a && *a == *b; n--, a++, b++) {}
    return n ? *(const unsigned char *)a - *(const unsigned char *)b : 0;
}

char *strcpy(char *d, const char *s) { char *r = d; while ((*d++ = *s++)) {} return r; }

char *strncpy(char *d, const char *s, size_t n)
{
    size_t i = 0;
    for (; i < n && s[i]; i++) d[i] = s[i];
    for (; i < n; i++) d[i] = 0;
    return d;
}

char *strchr(const char *s, int c)
{
    for (;; s++) { if (*s == (char)c) return (char *)s; if (!*s) return 0; }
}

char *strdup(const char *s)
{
    size_t n = strlen(s) + 1;
    char *p = malloc(n);
    if (p) memcpy(p, s, n);
    return p;
}

/* ---- the heap: a block has a 16-byte header with its size (so realloc can copy), keeping the 16-byte alignment */

void *malloc(size_t n)
{
    if (n > 0x7FFFFFF0u) return 0;
    char *p = il2wasm_alloc(n + 16);
    if (!p) return 0;
    *(size_t *)p = n;
    return p + 16;
}

void *calloc(size_t count, size_t size)
{
    unsigned long long n = (unsigned long long)count * size;
    if (n > 0x7FFFFFF0u) return 0;
    void *p = malloc((size_t)n);
    if (p) memset(p, 0, (size_t)n);
    return p;
}

void free(void *p) { if (p) il2wasm_free((char *)p - 16); }

void *realloc(void *p, size_t n)
{
    if (!p) return malloc(n);
    if (!n) { free(p); return 0; }
    size_t old = *(size_t *)((char *)p - 16);
    if (n <= old) return p;
    void *q = malloc(n);
    if (!q) return 0;
    memcpy(q, p, old);
    free(p);
    return q;
}

/* ---- what ends the program: there is none to end, a library's impossible case traps (the host reports it) */

_Noreturn void abort(void) { __builtin_trap(); }
_Noreturn void exit(int code) { (void)code; __builtin_trap(); }

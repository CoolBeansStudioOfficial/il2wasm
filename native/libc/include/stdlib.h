#ifndef IL2WASM_STDLIB_H
#define IL2WASM_STDLIB_H
#include <stddef.h>
void *malloc(size_t n);
void *calloc(size_t count, size_t size);
void *realloc(void *p, size_t n);
void free(void *p);
#define EXIT_SUCCESS 0
#define EXIT_FAILURE 1
_Noreturn void exit(int code);
_Noreturn void abort(void);
#endif

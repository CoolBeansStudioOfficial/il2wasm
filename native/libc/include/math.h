#ifndef IL2WASM_MATH_H
#define IL2WASM_MATH_H
#define NAN (__builtin_nanf(""))
#define INFINITY (__builtin_inff())
#define HUGE_VAL (__builtin_huge_val())
double log2(double x);
double log(double x);
#endif

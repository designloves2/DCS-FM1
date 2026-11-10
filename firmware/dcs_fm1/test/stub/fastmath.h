/* host-test stand-in for fm1-base include/fastmath.h (only what app.c uses) */
#pragma once
#include <math.h>
static inline float fm_sinf(float x) { return sinf(x); }
static inline float fm_cosf(float x) { return cosf(x); }

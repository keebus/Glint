#pragma once

#if defined(__AVX512F__)
constexpr int tile=16;
#elif defined(__AVX__) || defined(__aarch64__) || defined(__wasm_simd128__)
constexpr int tile=8;
#else
constexpr int tile=4;
#endif

static inline float round_small(float x) {
#if defined(__ARM_ARCH_7EM__) && __ARM_FP == 4 && __GNUC__ >= 12
    return __builtin_assoc_barrier(__builtin_assoc_barrier(x)+0x1.8p23f)-0x1.8p23f;
#else
    return __builtin_nearbyintf(x);
#endif
}

static inline float exponential(float x) {
    x=x<-48?-48:x>48?48:x;
    float q=round_small(x*1.44269504f);
    float u=(x-q*.69314575f)-q*.00000142860677f;
    float p=1+u*(1+u*(.5f+u*(.16666667f+u*(.04166667f+u*(.00833333f+u*.00138889f)))));
    unsigned bits=unsigned(int(q)+127)<<23;
    float pow2;
    __builtin_memcpy(&pow2,&bits,4);
    return pow2*p;
}

// StutterFix: prepares one DOTween screen shake (ShakeFast.cs) - the running time of each point and every random number it draws.
// Bit-identical to DOTween.Shake running on Unity's Mono: single float operations round the same way in C, and the one
// expression with two operations (angle) is evaluated in double and rounded once, as Mono does.
// The random numbers follow UnityEngine.Random (xorshift128); the state is advanced exactly as far as the original advances it.
#include <stdint.h>

static __forceinline float Range(uint32_t* s, float min, float max)
{
    uint32_t t = s[0] ^ (s[0] << 11);
    s[0] = s[1]; s[1] = s[2]; s[2] = s[3];
    s[3] = s[3] ^ (s[3] >> 19) ^ t ^ (t >> 8);
    {
        float v = (float)(int)(s[3] & 0x7FFFFF) * 1.192093E-07f;
        float left = (1.0f - v) * max, right = v * min;
        return right + left;
    }
}

static __forceinline float Step(float duration, int i, int n, int fade)
{
    if (!fade) return duration / (float)n;
    { float part = (float)(i + 1) / (float)n; return duration * part; }
}

int __cdecl sf_shake(float duration, float strength, int n, float randomness, int fade, uint32_t* state,
                     float* until, float* angle, float* turn, float* size, float* scale_out)
{
    int i;
    float sum = 0, passed = 0, scale, deg, low = 0.0f - randomness;
    uint32_t s[4];
    if (n < 2 || !state || !until || !angle || !turn || !scale_out || (fade && !size)) return 1;
    for (i = 0; i < n; i++) sum += Step(duration, i, n, fade);
    scale = duration / sum; *scale_out = scale;
    for (i = 0; i < n; i++) { float d = Step(duration, i, n, fade) * scale; passed += d; until[i] = passed; }
    if (fade)
    {
        float left = strength, less = strength / (float)n;
        for (i = 0; i < n; i++) { size[i] = left; left -= less; }
    }
    s[0] = state[0]; s[1] = state[1]; s[2] = state[2]; s[3] = state[3];
    deg = Range(s, 0.0f, 360.0f);
    for (i = 0; i < n - 1; i++)
    {
        if (i > 0) { float r = Range(s, low, randomness); deg = (float)(((double)deg - 180.0) + (double)r); }
        angle[i] = deg; turn[i] = Range(s, low, randomness);
    }
    angle[n - 1] = turn[n - 1] = 0;
    state[0] = s[0]; state[1] = s[1]; state[2] = s[2]; state[3] = s[3];
    return 0;
}

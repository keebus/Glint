#pragma once

#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>

#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#endif

inline void SetBinaryStreams() {
#ifdef _WIN32
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
#endif
}

inline bool WriteWave(const float* audio, int count, int sampleRate) {
    unsigned char header[] = "RIFF    WAVEfmt \020\0\0\0\001\0\001\0        \002\0\020\0data    ";
    uint32_t bytes = count * 2, chunk = bytes + 36;
    uint32_t rate = sampleRate, bytesPerSecond = rate * 2;
    memcpy(header + 4, &chunk, 4);
    memcpy(header + 24, &rate, 4);
    memcpy(header + 28, &bytesPerSecond, 4);
    memcpy(header + 40, &bytes, 4);
    if (fwrite(header, 1, 44, stdout) != 44) return false;

    int16_t block[512];
    for (int i = 0; i < count;) {
        int length = count - i;
        if (length > 512) length = 512;
        for (int j = 0; j < length; j++)
            block[j] = int16_t(lrintf(32767 * fmaxf(-1.f, fminf(1.f, audio[i + j]))));
        if (fwrite(block, sizeof *block, length, stdout) != size_t(length)) return false;
        i += length;
    }
    return fflush(stdout) == 0;
}

#include "../VoiceWave.h"
#include "upstream/speech.h"

// stdin is the pinned model's packed tensors, inflated dictionary, then UTF-8
// text. The process owns the model only for this synthesis. stdout is a WAV.
int main(int argc, char** argv) {
    if (argc != 2) return 2;
    double speed = strtod(argv[1], nullptr);
    if (speed < .5 || speed > 2) return 2;
    SetBinaryStreams();
    static unsigned char lexicon[DictionaryBytes];
    if (fread(packed, 1, sizeof packed - 1, stdin) != sizeof packed - 1 ||
        fread(lexicon, 1, sizeof lexicon, stdin) != sizeof lexicon ||
        !loadDictionary(lexicon, sizeof lexicon)) return 3;
    char text[8192] = {};
    if (fread(text, 1, sizeof text - 1, stdin) == sizeof text - 1 || ferror(stdin)) return 4;

    setup();
    static float audio[24000 * 120];
    int count = render(text, audio, countof(audio), speed);
    if (count == 0) return 4;

    return WriteWave(audio, count, 24000) ? 0 : 5;
}
